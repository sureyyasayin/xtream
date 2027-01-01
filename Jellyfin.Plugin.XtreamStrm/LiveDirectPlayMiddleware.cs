using System.Collections.Concurrent;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.XtreamStrm.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Canli kanallari (Jellyfin Canli TV ve "Xtream Canli TV" kutusu) istemcinin dogrudan saglayicidan
/// acmasini saglar; sunucu yayina hic dokunmaz (tamponlama, ffmpeg, donusturme yok).
///
/// Neden gerekli: Jellyfin M3U tuner'i her kanal icin zorunlu "User-Agent" basligi ekler
/// (RequiredHttpHeaders); web istemcisi (tarayici ve LG webOS uygulamasi) basligi olan kaynagi
/// asla dogrudan oynatmaz ve yayini sunucu uzerinden aktarir. Kutudaki kanallarda ise Jellyfin
/// kodek bilgisini bilmedigi icin yayini yazilimla yeniden kodlar (4K'da 0,02x hiz). Bu ara katman
/// PlaybackInfo ve LiveStreams/Open yanitlarindaki Xtream canli kaynaklarini su sekilde degistirir:
/// <list type="bullet">
/// <item>TV (LG webOS / Tizen): MPEG-TS (.ts). TV bunu kendisi oynatir; kanal degisince baglanti hemen
/// kapanir (tek baglantili hesapta hizli kanal degistirme).</item>
/// <item>Tarayici, telefon ve digerleri: HLS (.m3u8). Chrome .ts oynatamaz; saglayici HLS'yi CORS
/// izniyle verir.</item>
/// <item>Jellyfin Android uygulamasinin kendi oynaticisi (ExoPlayer): adresinde Jellyfin oge kimligi
/// olmayan her yayini hata sayar (SystemUtils.extractId), yani saglayicinin adresini hic acamaz ve
/// yayini sunucuya donusturturdu. Ona "dogrudan akis" denir; istedigi /Videos/{id}/stream.xtreamts
/// adresi saglayicinin .ts adresine yonlendirilir (yayin yine sunucudan gecmez).</item>
/// </list>
/// Istemci dogrudan oynatmayi kendisi kapatarak isterse (EnableDirectPlay=false) yanit degistirilmez.
///
/// Xtream canli kanalinin PlaybackInfo isteginde sunucunun yayini "acmasi" da atlanir
/// (AutoOpenLiveStream=false): Jellyfin acarken 3 sn bekleyip yayini kendisi yokluyordu (ffprobe,
/// ~4,6 sn); bu hem acilisi geciktiriyor hem de tek baglantili hesapta istemcinin baglantisiyla
/// carpisiyordu. Dogrudan oynatmada sunucunun yayin bilgisine ihtiyaci yok.
/// </summary>
public partial class LiveDirectPlayMiddleware
{
    private const int MaxRequestBody = 1 << 20;

    /// <summary>Android uygulamasina verilen kapsayici adi; /Videos/{id}/stream.xtreamts istegini tanitir.</summary>
    private const string NativeContainer = "xtreamts";

    /// <summary>Android uygulamasinin actigi kanallar: oge kimligi → saglayici adresi.</summary>
    private static readonly ConcurrentDictionary<Guid, string> NativeUrls = new();

    /// <summary>Mesaj, oynatici acildiktan sonra gorunsun (once gelirse oynatici ekrani ortuyor).</summary>
    private static readonly TimeSpan MessageDelay = TimeSpan.FromSeconds(3);

    private static readonly JsonSerializerOptions WriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly RequestDelegate _next;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<LiveDirectPlayMiddleware> _logger;

    public LiveDirectPlayMiddleware(RequestDelegate next, IHttpClientFactory httpClientFactory, ILogger<LiveDirectPlayMiddleware> logger)
    {
        _next = next;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    [GeneratedRegex(@"/(?:Items/[0-9a-fA-F-]{32,36}/PlaybackInfo|LiveStreams/Open)$", RegexOptions.IgnoreCase)]
    private static partial Regex TargetPath();

    /// <summary>Saglayici adresi: .../live/{kullanici}/{sifre}/{id}.{ts|m3u8}</summary>
    [GeneratedRegex(@"^(https?://[^/?#]+)(?:/[^?#]*)?/live/[^/]+/[^/]+/(\d{1,12})\.(ts|m3u8)(?:[?#].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ProviderLivePath();

    /// <summary>Eklentinin imzali adresi: .../XtreamStrm/Play/{imza}/live/{id}.{ts|m3u8}</summary>
    [GeneratedRegex(@"/XtreamStrm/Play/[0-9a-fA-F]{24}/live/(\d{1,12})\.(ts|m3u8)$", RegexOptions.IgnoreCase)]
    private static partial Regex SignedLivePath();

    [GeneratedRegex(@"Web0S|webOS|Tizen|SMART-TV|SmartTV", RegexOptions.IgnoreCase)]
    private static partial Regex TvUserAgent();

    [GeneratedRegex(@"""EnableDirectPlay""\s*:\s*false", RegexOptions.IgnoreCase)]
    private static partial Regex DirectPlayDisabled();

    [GeneratedRegex(@"(""AutoOpenLiveStream""\s*:\s*)true", RegexOptions.IgnoreCase)]
    private static partial Regex AutoOpenTrue();

    [GeneratedRegex(@"/Items/([0-9a-fA-F-]{32,36})/PlaybackInfo$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaybackInfoItem();

    [GeneratedRegex(@"/Videos/([0-9a-fA-F-]{32,36})/stream\.xtreamts$", RegexOptions.IgnoreCase)]
    private static partial Regex NativeStream();

    public async Task InvokeAsync(HttpContext context, ILibraryManager libraryManager, IAuthorizationContext authorizationContext, ISessionManager sessionManager)
    {
        var request = context.Request;
        var native = NativeStream().Match(request.Path.Value ?? string.Empty);
        if (native.Success)
        {
            await RedirectNativeAsync(context, native.Groups[1].Value, authorizationContext).ConfigureAwait(false);
            return;
        }

        var cfg = Plugin.Instance?.Configuration;
        if (cfg is not { LiveDirectPlay: true, ProxyStreams: false }
            || !(HttpMethods.IsPost(request.Method) || HttpMethods.IsGet(request.Method))
            || !TargetPath().IsMatch(request.Path.Value ?? string.Empty))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // Film ve dizilere dokunulmaz; yalnizca canli kanallar (LiveStreams/Open zaten canli yayindir).
        var item = PlaybackInfoItem().Match(request.Path.Value ?? string.Empty);
        var itemId = Guid.Empty;
        if (item.Success
            && (!Guid.TryParse(item.Groups[1].Value, out itemId)
                || !LiveTvZapMiddleware.IsLive(libraryManager.GetItemById(itemId), libraryManager)))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var isTv = TvUserAgent().IsMatch(request.Headers.UserAgent.ToString());

        // Jellyfin https ile (ör. modemin https alan adi) acilmissa tarayici saglayicinin http yayinini
        // engeller (karisik icerik; saglayicinin yayin sunucusu https vermiyor). Bu durumda yanit
        // degistirilmez: Jellyfin yayini kendisi aktarir (goruntu kopyalanir, ses gerekirse AAC'ye
        // cevrilir; MP2 sesli kanallar da boylece tarayicida acilir). TV uygulamasi etkilenmez.
        if (!isTv && SecurePage(request))
        {
            _logger.LogInformation("Xtream STRM: sayfa https; canli yayin tarayiciya Jellyfin uzerinden veriliyor (tarayici http yayini engelliyor).");
            if (!item.Success || !await ServeFromBackupAsync(context, cfg, itemId, libraryManager, authorizationContext, sessionManager).ConfigureAwait(false))
            {
                await _next(context).ConfigureAwait(false);
            }

            return;
        }

        // LG webOS uygulamasi uzak adresi ancak betik "remotevideo" destegini actiysa oynatir.
        var body = await ReadBodyAsync(request).ConfigureAwait(false);
        if ((isTv && !cfg.TvDirectPlay) || DirectPlayTurnedOff(request, body))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (item.Success)
        {
            SkipServerOpen(request, body);
        }

        // Kanal saglayicida acilmazsa mesaj bu cihaza gonderilir (LiveFallback).
        string? deviceId = null;
        var nativeItem = Guid.Empty;
        try
        {
            var auth = await authorizationContext.GetAuthorizationInfo(context).ConfigureAwait(false);
            deviceId = auth.IsAuthenticated ? auth.DeviceId : null;

            // Uygulamanin icindeki web oynaticisi tarayici gibidir (UA "Mozilla..."), ona HLS verilir.
            if (auth.Client?.StartsWith("Jellyfin for Android", StringComparison.OrdinalIgnoreCase) == true
                && !request.Headers.UserAgent.ToString().Contains("Mozilla", StringComparison.OrdinalIgnoreCase))
            {
                nativeItem = itemId;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Xtream STRM: cihaz bilgisi okunamadi: {Error}", ex.Message);
        }

        request.Headers.Remove(HeaderNames.AcceptEncoding);
        var response = context.Response;
        var original = response.Body;
        using var buffer = new MemoryStream();
        response.Body = buffer;
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            response.Body = original;
        }

        var bytes = buffer.ToArray();
        if (response.StatusCode == StatusCodes.Status200OK
            && response.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true
            && !response.Headers.ContainsKey(HeaderNames.ContentEncoding))
        {
            try
            {
                var rewritten = await RewriteAsync(bytes, cfg, isTv, nativeItem, deviceId, context, sessionManager).ConfigureAwait(false);
                if (rewritten != null)
                {
                    bytes = rewritten;
                    response.ContentLength = bytes.Length;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                _logger.LogWarning("Xtream STRM: oynatma bilgisi okunamadi, yanit degistirilmedi: {Error}", ex.Message);
            }
        }

        await original.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// Yayini Jellyfin aktariyorken ana hesap doluysa: Jellyfin yayini yedek hesaptan acsin (LiveBackupSource).
    /// Yedek secilmediyse false; istek Jellyfin'e oldugu gibi gider.
    /// </summary>
    private async Task<bool> ServeFromBackupAsync(HttpContext context, PluginConfiguration cfg, Guid itemId, ILibraryManager libraryManager, IAuthorizationContext authorizationContext, ISessionManager sessionManager)
    {
        if (!BackupAccounts.Enabled(cfg) || libraryManager.GetItemById(itemId) is not { } channel || LiveBackupSource.Channel(channel) is not { } found)
        {
            return false;
        }

        string? deviceId = null;
        try
        {
            var auth = await authorizationContext.GetAuthorizationInfo(context).ConfigureAwait(false);
            deviceId = auth.IsAuthenticated ? auth.DeviceId : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Xtream STRM: cihaz bilgisi okunamadi: {Error}", ex.Message);
        }

        // Jellyfin kanali M3U'daki bicimde acar.
        var ext = string.Equals(cfg.LiveFormat, "m3u8", StringComparison.OrdinalIgnoreCase) ? "m3u8" : "ts";
        BackupAccounts.Choice? choice;
        try
        {
            choice = await BackupAccounts.ChooseLiveAsync(cfg, found.Name, ext, deviceId, false, _logger, context.RequestAborted, found.StreamId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Xtream STRM: yedek hesap secilemedi: {Error}", ex.Message);
            return false;
        }

        if (choice == null)
        {
            return false;
        }

        var request = context.Request;
        var query = QueryHelpers.ParseQuery(request.QueryString.Value);
        query["mediaSourceId"] = LiveBackupSource.Use(itemId, choice.Url);
        request.QueryString = QueryString.Create(query);
        request.Headers.Remove(HeaderNames.AcceptEncoding);

        var response = context.Response;
        var original = response.Body;
        using var buffer = new MemoryStream();
        response.Body = buffer;
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            response.Body = original;
            LiveBackupSource.Clear();
        }

        var bytes = buffer.ToArray();
        var ui = request.Query.ContainsKey("xtreamAsk");
        if (cfg.ShowSwitchMessages && response.StatusCode == StatusCodes.Status200OK)
        {
            if (!ui)
            {
                LiveFallback.NoteRequest(found.StreamId, deviceId);
                LiveFallback.Notify(sessionManager, found.StreamId, context.Connection.RemoteIpAddress, choice.Note, _logger, MessageDelay);
            }
            else if (response.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true
                && !response.Headers.ContainsKey(HeaderNames.ContentEncoding))
            {
                try
                {
                    if (JsonNode.Parse(bytes) is JsonObject root)
                    {
                        root["XtreamNote"] = choice.Note;
                        bytes = Encoding.UTF8.GetBytes(root.ToJsonString(WriteOptions));
                        response.ContentLength = bytes.Length;
                    }
                }
                catch (JsonException ex)
                {
                    _logger.LogDebug("Xtream STRM: oynatma bilgisine mesaj eklenemedi: {Error}", ex.Message);
                }
            }
        }

        _logger.LogInformation("Xtream STRM: {Channel} Jellyfin uzerinden {Account} hesabindan aktariliyor.", found.Name, choice.Label);
        await original.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        return true;
    }

    /// <summary>Android uygulamasinin oynaticisini saglayicinin yayinina yonlendirir.</summary>
    private static async Task RedirectNativeAsync(HttpContext context, string id, IAuthorizationContext authorizationContext)
    {
        bool allowed;
        try
        {
            allowed = (await authorizationContext.GetAuthorizationInfo(context).ConfigureAwait(false)).IsAuthenticated;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            allowed = false;
        }

        var response = context.Response;
        if (!allowed)
        {
            response.StatusCode = StatusCodes.Status401Unauthorized;
        }
        else if (Guid.TryParse(id, out var itemId) && NativeUrls.TryGetValue(itemId, out var url))
        {
            response.Headers.CacheControl = "no-store";
            response.Redirect(url);
        }
        else
        {
            // Sunucu yeniden baslamis olabilir; uygulama hata gorunce oynatma bilgisini yeniden ister.
            response.StatusCode = StatusCodes.Status404NotFound;
        }
    }

    private static async Task<string?> ReadBodyAsync(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method) || request.ContentLength is 0 or > MaxRequestBody)
        {
            return null;
        }

        request.EnableBuffering();
        using var reader = new StreamReader(request.Body, Encoding.UTF8, false, 4096, leaveOpen: true);
        var body = await reader.ReadToEndAsync(request.HttpContext.RequestAborted).ConfigureAwait(false);
        request.Body.Position = 0;
        return body;
    }

    /// <summary>Istek https bir sayfadan mi geliyor (dogrudan, ters vekil arkasinda ya da Origin/Referer'a gore).</summary>
    private static bool SecurePage(HttpRequest request)
    {
        static bool Https(string? v) => v != null && v.TrimStart().StartsWith("https", StringComparison.OrdinalIgnoreCase);

        return request.IsHttps
            || request.Cookies.ContainsKey("xtreamHttps")
            || request.Query.ContainsKey("xtreamHttps")
            || Https(request.Headers["X-Forwarded-Proto"].ToString())
            || Https(request.Headers.Origin.ToString())
            || Https(request.Headers.Referer.ToString());
    }

    /// <summary>Istemci dogrudan oynatmayi kendisi kapattiysa (ornegin kalite secimi) dokunulmaz.</summary>
    private static bool DirectPlayTurnedOff(HttpRequest request, string? body) =>
        string.Equals(request.Query["EnableDirectPlay"], "false", StringComparison.OrdinalIgnoreCase)
        || (body != null && DirectPlayDisabled().IsMatch(body));

    /// <summary>Sunucu canli yayini acmasin (bekleme ve yoklama olmasin); kaynak istemciye acilmadan verilir.</summary>
    private static void SkipServerOpen(HttpRequest request, string? body)
    {
        var query = QueryHelpers.ParseQuery(request.QueryString.Value);
        query["AutoOpenLiveStream"] = "false";
        request.QueryString = QueryString.Create(query);

        if (body != null && AutoOpenTrue().IsMatch(body))
        {
            var bytes = Encoding.UTF8.GetBytes(AutoOpenTrue().Replace(body, "${1}false"));
            request.Body = new MemoryStream(bytes);
            request.ContentLength = bytes.Length;
        }
    }

    private async Task<byte[]?> RewriteAsync(byte[] json, PluginConfiguration cfg, bool isTv, Guid nativeItem, string? deviceId, HttpContext context, ISessionManager sessionManager)
    {
        if (JsonNode.Parse(json) is not JsonObject root)
        {
            return null;
        }

        var sources = new List<JsonObject>();
        if (root["MediaSources"] is JsonArray list)
        {
            sources.AddRange(list.OfType<JsonObject>());
        }

        if (root["MediaSource"] is JsonObject single)
        {
            sources.Add(single);
        }

        var client = new XtreamClient(_httpClientFactory.CreateClient(), cfg);
        if (sources.Count == 0 || !client.IsConfigured)
        {
            return null;
        }

        var providerHost = Uri.TryCreate(cfg.BaseUrl.Trim(), UriKind.Absolute, out var baseUri) ? baseUri.Host : null;
        var tvExt = string.Equals(cfg.LiveFormat, "m3u8", StringComparison.OrdinalIgnoreCase) ? "m3u8" : "ts";
        var native = nativeItem != Guid.Empty;
        var ext = isTv ? tvExt : native ? "ts" : "m3u8";
        var changed = 0;
        string? name = null;

        // Cihazda eklentinin betigi varsa mesaj yanitta gider (XtreamNote), betik oynaticinin ustunde gosterir;
        // LG TV uygulamasi sunucunun gonderdigi mesaj komutunu hic kabul etmiyor.
        var ui = context.Request.Query.ContainsKey("xtreamAsk");
        string? note = null;
        void Say(string id, System.Net.IPAddress? ip, string text)
        {
            if (!cfg.ShowSwitchMessages)
            {
                return;
            }

            if (ui)
            {
                note = text;
            }
            else
            {
                LiveFallback.Notify(sessionManager, id, ip, text, _logger, MessageDelay);
            }
        }

        foreach (var source in sources)
        {
            var path = source["Path"]?.GetValue<string>();
            var id = LiveStreamId(path, providerHost);
            if (id == null)
            {
                continue;
            }

            // Cihaz canli yayini her zaman dogrudan saglayicinin adresinden acar. Adres sunucudan
            // (/XtreamStrm/Play) gecerse LG TV yayini 15-25 sn sonra kapatiyor (11.12.2026, 1.5.15-1.5.16).
            // Kanal saglayicida acilmiyorsa yedek burada secilir ve cihaza yedegin adresi verilir.
            LiveFallback.NoteRequest(id, deviceId);
            var playUrl = client.LiveUrl(id, ext);
            if (cfg.LiveFallback)
            {
                var r = await LiveFallback.ResolveAsync(client, id, ext, context.Request.Headers.UserAgent.ToString(), _logger, context.RequestAborted, deviceId).ConfigureAwait(false);
                playUrl = r.Url;
                var clientIp = context.Connection.RemoteIpAddress;
                if (r.Failed)
                {
                    var text = r.ProviderBusy
                        ? "Sağlayıcı kanal açmayı kısa süreliğine durdurdu (kanallar çok hızlı değiştirilmiş olabilir). 1 dakika bekleyip tekrar deneyin."
                        : $"{r.OriginalName ?? "Bu kanal"} şu an sağlayıcıda açılmıyor{(r.OriginalName == null ? string.Empty : " ve açılan bir yedeği yok")}. Biraz sonra tekrar deneyin.";
                    Say(id, clientIp, text);
                }
                else if (r.Note != null)
                {
                    Say(id, clientIp, r.Note);
                }
                else if (r.FallbackName != null)
                {
                    Say(id, clientIp, $"{r.OriginalName} şu an sağlayıcıda açılmıyor; yerine {r.FallbackName} açıldı.");
                }
            }

            source["Path"] = playUrl;
            source["Container"] = ext == "m3u8" ? "hls" : "mpegts";
            source["Protocol"] = "Http";
            source["IsRemote"] = true;
            source["SupportsDirectPlay"] = true;

            // Sunucu yayini isleyemesin: istemci oynatamazsa sunucuda yeniden kodlama baslamasin
            // (4K kanalda islemciyi kilitliyor ve hesabin tek baglantisini tutuyordu).
            source["SupportsDirectStream"] = false;
            source["SupportsTranscoding"] = false;
            if (native)
            {
                NativeUrls[nativeItem] = playUrl;
                source["Container"] = NativeContainer;
                source["SupportsDirectPlay"] = false;
                source["SupportsDirectStream"] = true;
            }

            source["TranscodingUrl"] = null;
            source["TranscodingContainer"] = null;
            source["RequiredHttpHeaders"] = new JsonObject();

            // Sunucu yayini acmadiysa istemci de acmaya calismasin (LiveStreams/Open); adresi oynatsin.
            if (string.IsNullOrEmpty(source["LiveStreamId"]?.GetValue<string>()))
            {
                source["RequiresOpening"] = false;
                source["RequiresClosing"] = false;
            }
            name ??= source["Name"]?.GetValue<string>();
            changed++;
        }

        if (changed == 0)
        {
            return null;
        }

        if (note != null)
        {
            root["XtreamNote"] = note;
        }

        _logger.LogInformation(
            "Xtream STRM: canli yayin istemciye dogrudan saglayicidan veriliyor ({Name}, {Format}).",
            name ?? "kanal",
            ext == "m3u8" ? "HLS" : "MPEG-TS");
        return Encoding.UTF8.GetBytes(root.ToJsonString(WriteOptions));
    }

    /// <summary>Kaynak bir Xtream canli yayini ise kanal (stream) kimligi.</summary>
    internal static string? LiveStreamId(string? path, string? providerHost)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var signed = SignedLivePath().Match(path);
        if (signed.Success)
        {
            return signed.Groups[1].Value;
        }

        var m = ProviderLivePath().Match(path);
        if (!m.Success || providerHost == null
            || !Uri.TryCreate(m.Groups[1].Value, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Host, providerHost, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return m.Groups[2].Value;
    }
}
