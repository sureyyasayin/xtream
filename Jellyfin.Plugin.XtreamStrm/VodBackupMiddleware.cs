using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Film ve bolum acilirken (PlaybackInfo) yedek hesap secimi (<see cref="BackupAccounts"/>). Karar
/// Jellyfin'in kisayolu yoklamasindan ONCE verilir.
/// <list type="bullet">
/// <item>Kisayolda eklentinin imzali adresi varsa (sifre gizleme acik): karar akilda tutulur;
/// Jellyfin'in yoklamasi da cihaz da /XtreamStrm/Play'den secilen hesaba yonlenir. Yanit degismez.</item>
/// <item>Kisayolda saglayicinin dogrudan adresi varsa: yanittaki kaynak adresi yedek hesabin adresiyle
/// degistirilir (cihaz dogrudan oynatir). Jellyfin'in kendi yoklamasi yine ana hesaba gider.</item>
/// </list>
/// Yedek hesap girilmemisse hicbir sey yapilmaz.
/// </summary>
public partial class VodBackupMiddleware
{
    private static readonly TimeSpan MessageDelay = TimeSpan.FromSeconds(3);

    private readonly RequestDelegate _next;
    private readonly ILogger<VodBackupMiddleware> _logger;

    public VodBackupMiddleware(RequestDelegate next, ILogger<VodBackupMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    [GeneratedRegex(@"/Items/([0-9a-fA-F-]{32,36})/PlaybackInfo$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaybackInfoItem();

    public async Task InvokeAsync(HttpContext context, ILibraryManager libraryManager, IAuthorizationContext authorizationContext, ISessionManager sessionManager)
    {
        var request = context.Request;
        var cfg = Plugin.Instance?.Configuration;
        var m = PlaybackInfoItem().Match(request.Path.Value ?? string.Empty);
        // "xtreamAsk": cihazda eklentinin betigi var (soruyu ve ekran mesajini o gosterir).
        var ui = request.Query.ContainsKey("xtreamAsk");
        var ask = cfg is { AskWhenFull: true } && ui && !request.Query.ContainsKey("xtreamForce");

        // "Dolu" sorusunda secilen hesap: bu istekte (canli kanalda LiveDirectPlayMiddleware'de de) o hesap kullanilir.
        if (!ask && request.Query.TryGetValue("xtreamAccount", out var chosen) && chosen.Count == 1)
        {
            BackupAccounts.Preferred.Value = chosen[0];
        }
        if (cfg == null
            || !m.Success
            || !(HttpMethods.IsPost(request.Method) || HttpMethods.IsGet(request.Method))
            || !(ask || BackupAccounts.Enabled(cfg))
            || !Guid.TryParse(m.Groups[1].Value, out var itemId)
            || libraryManager.GetItemById(itemId) is not { } item
            || !BackupAccounts.IsXtream(item, libraryManager))
        {
            await _next(context).ConfigureAwait(false);
            return;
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

        // Cihaz su an Xtream oynatiyorsa (kanal/bolum gecisi) kendi baglantisi dolu sayilmaz.
        var playing = deviceId != null && sessionManager.Sessions.Any(s => s.DeviceId == deviceId && BackupAccounts.IsXtream(s.FullNowPlayingItem, libraryManager));
        BackupAccounts.TouchDevice(cfg, deviceId, playing);

        // Butun hesaplar dolu ve cihazdaki betik soru sorabiliyor: Jellyfin'e (ve saglayiciya) hic gidilmez,
        // betik "durdurup acalim mi" diye sorar. Betigi olmayan uygulamalarda eski davranis.
        if (ask)
        {
            BackupAccounts.Busy? busy = null;
            try
            {
                busy = await BackupAccounts.BusyAsync(cfg, deviceId, sessionManager, libraryManager, context.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("Xtream STRM: hesap dolulugu okunamadi: {Error}", ex.Message);
            }

            if (busy != null)
            {
                _logger.LogInformation("Xtream STRM: izleme siniri dolu, {Name} acilmadan once soruluyor ({Count} izleyen).", item.Name, busy.Viewers.Count);
                await WriteBusyAsync(context, busy).ConfigureAwait(false);
                return;
            }
        }

        BackupAccounts.Choice? choice = null;
        string? shortcut = null;
        var signed = false;
        try
        {
            if (BackupAccounts.Enabled(cfg)
                && item is Video { Path: { } path } video
                && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)
                && File.Exists(path))
            {
                shortcut = File.ReadLines(path).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
                if (BackupAccounts.ParseShortcut(shortcut) is { } target)
                {
                    signed = target.Signed;
                    choice = await BackupAccounts.ChooseVodAsync(cfg, video, target.Kind, target.Id, target.Ext, deviceId, _logger, context.RequestAborted).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Yedek secimi hicbir zaman oynatmayi engellemez.
            _logger.LogWarning("Xtream STRM: yedek hesap secilemedi: {Error}", ex.Message);
            choice = null;
        }

        if (choice == null)
        {
            // Yedek secilmediyse cihaz ana hesapla aciyor (yedek hesap acikken ChooseVodAsync/LiveFallback kendisi yazar).
            if (!BackupAccounts.Enabled(cfg))
            {
                BackupAccounts.NotePrimary(cfg, deviceId);
            }

            await _next(context).ConfigureAwait(false);
            return;
        }

        // Mesaj: betik varsa yanitta (XtreamNote; betik oynaticinin ustunde gosterir, LG TV uygulamasi
        // sunucunun gonderdigi mesaji hic kabul etmiyor), yoksa Jellyfin'in mesaj komutuyla.
        if (!ui)
        {
            BackupAccounts.Notify(sessionManager, deviceId, choice.Note, _logger, MessageDelay);
        }

        // Imzali adres: StreamController akilda tutulan karara yonlendirir; adres ayni kalir.
        if (signed && !ui)
        {
            await _next(context).ConfigureAwait(false);
            return;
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
                if (Rewrite(bytes, signed ? null : shortcut, choice.Url, ui && cfg.ShowSwitchMessages ? choice.Note : null) is { } rewritten)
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
    /// "Dolu" yaniti: oynatilacak kaynak yok, hata kodu RateLimitExceeded (betik yoksa ya da "Vazgec" secilirse
    /// oynatici bunu gosterir), XtreamBusy alanini betik okur.
    /// </summary>
    private static async Task WriteBusyAsync(HttpContext context, BackupAccounts.Busy busy)
    {
        var body = new JsonObject
        {
            ["MediaSources"] = new JsonArray(),
            ["PlaySessionId"] = null,
            ["ErrorCode"] = "RateLimitExceeded",
            ["XtreamBusy"] = new JsonObject
            {
                ["Text"] = busy.Text,
                ["External"] = busy.External,
                ["Accounts"] = new JsonArray(busy.Accounts.Select(a => (JsonNode)new JsonObject
                {
                    ["Key"] = a.Key,
                    ["Label"] = a.Label,
                    ["State"] = a.State,
                    ["External"] = a.External,
                    ["Viewers"] = new JsonArray(a.Viewers.Select(v => (JsonNode)new JsonObject
                    {
                        ["SessionId"] = v.SessionId,
                        ["Label"] = v.Label,
                        ["CanStop"] = v.CanStop
                    }).ToArray())
                }).ToArray()),
                ["Viewers"] = new JsonArray(busy.Viewers.Select(v => (JsonNode)new JsonObject
                {
                    ["SessionId"] = v.SessionId,
                    ["Label"] = v.Label,
                    ["CanStop"] = v.CanStop
                }).ToArray())
            }
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        response.ContentLength = bytes.Length;
        await response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// Kaynak adresi kisayoldaki ana hesap adresi olan kaynaklarin adresini yedek adresle degistirir (shortcut null:
    /// imzali adres, degismez) ve betige gosterilecek mesaji ekler (note).
    /// </summary>
    private static byte[]? Rewrite(byte[] json, string? shortcut, string url, string? note)
    {
        if (JsonNode.Parse(json) is not JsonObject root || root["MediaSources"] is not JsonArray list)
        {
            return null;
        }

        var changed = false;
        foreach (var source in list.OfType<JsonObject>())
        {
            if (shortcut != null && source["Path"] is JsonValue v && v.TryGetValue<string>(out var p) && string.Equals(p.Trim(), shortcut, StringComparison.Ordinal))
            {
                source["Path"] = url;
                changed = true;
            }
        }

        if (note != null && list.Count > 0)
        {
            root["XtreamNote"] = note;
            changed = true;
        }

        return changed ? JsonSerializer.SerializeToUtf8Bytes(root) : null;
    }
}
