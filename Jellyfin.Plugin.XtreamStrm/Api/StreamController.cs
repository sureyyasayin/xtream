using System.Text.RegularExpressions;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.XtreamStrm.Api;

/// <summary>
/// .strm dosyalarindaki imzali adresleri asil Xtream adresine yonlendirir ya da yayini aktarir.
/// Oynaticilar ve ffmpeg oturum bilgisi gondermedigi icin giris istenmez; bunun yerine her
/// adres sunucuya ozel gizli anahtarla imzalidir, imzasiz ya da degistirilmis adres reddedilir.
/// </summary>
[ApiController]
[Route("XtreamStrm/Play")]
[AllowAnonymous]
public partial class StreamController : ControllerBase
{
    private static readonly string[] ForwardedResponseHeaders =
    {
        HeaderNames.ContentType, HeaderNames.ContentLength, HeaderNames.ContentRange,
        HeaderNames.AcceptRanges, HeaderNames.LastModified, HeaderNames.ETag
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly ISessionManager _sessionManager;
    private readonly ILogger<StreamController> _logger;

    public StreamController(IHttpClientFactory httpClientFactory, ILibraryManager libraryManager, ISessionManager sessionManager, ILogger<StreamController> logger)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _sessionManager = sessionManager;
        _logger = logger;
    }

    [GeneratedRegex(@"^(\d{1,12})\.([A-Za-z0-9]{1,5})$")]
    private static partial Regex FileName();

    [HttpGet("{signature}/{kind}/{file}")]
    [HttpHead("{signature}/{kind}/{file}")]
    public async Task<ActionResult> Play(string signature, string kind, string file)
    {
        var cfg = Plugin.Instance?.Configuration;
        var m = FileName().Match(file);
        if (cfg == null || !m.Success || (kind != "movie" && kind != "series" && kind != "live"))
        {
            return NotFound();
        }

        var id = m.Groups[1].Value;
        var ext = m.Groups[2].Value;
        if (!StreamLinks.Verify(cfg.StreamSecret, signature, kind, id, ext))
        {
            return NotFound();
        }

        var client = new XtreamClient(_httpClientFactory.CreateClient(), cfg);
        if (!client.IsConfigured)
        {
            return NotFound();
        }

        // Canli yayin art arda cok sik isteniyorsa saglayiciya gidilmez (saglayici ev IP'sini engellemesin).
        // m3u8 listesi oynatma boyunca birkac saniyede bir yeniden istendigi icin yalnizca tek baglantili
        // (.ts gibi) yayinlar sayilir.
        var guardLive = kind == "live" && cfg.LiveRetryGuard && !ext.Equals("m3u8", StringComparison.OrdinalIgnoreCase);
        if (guardLive && HttpMethods.IsGet(Request.Method)
            && LiveRetryGuard.TryOpen(id, out var justBlocked) is { } wait)
        {
            if (justBlocked)
            {
                _logger.LogWarning(
                    "Xtream STRM: canli yayin kisa surede cok sik istendi; saglayici engellemesin diye {Seconds} sn yeni istek gonderilmeyecek.",
                    (int)wait.TotalSeconds);
            }

            Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        // Film/bolum acilirken yedek hesap secildiyse (ana hesap dolu ya da acilmiyor; VodBackupMiddleware)
        // Jellyfin'in yoklamasi da cihaz da o hesaba gider.
        var backup = kind != "live" ? BackupAccounts.RememberedUrl(kind, id) : null;

        // Film saglayicida bos geliyorsa ayni filmin baska bir kopyasi acilir.
        if (kind == "movie" && backup == null)
        {
            (id, ext) = await new MovieFallback(_httpClientFactory, _libraryManager, _logger).ResolveAsync(client, id, ext, HttpContext.RequestAborted).ConfigureAwait(false);
        }

        var target = backup ?? kind switch
        {
            "movie" => client.MovieUrl(id, ext),
            "series" => client.EpisodeUrl(id, ext),
            _ => client.LiveUrl(id, ext)
        };
        Response.Headers.CacheControl = "no-store";

        // Canli kanal saglayicida acilmiyorsa ayni kanalin yedegine gec, cihaza mesaj goster.
        if (kind == "live" && cfg.LiveFallback)
        {
            var clientIp = HttpContext.Connection.RemoteIpAddress;
            var r = await LiveFallback.ResolveAsync(client, id, ext, Request.Headers.UserAgent.ToString(), _logger, HttpContext.RequestAborted).ConfigureAwait(false);
            if (r.Failed)
            {
                var text = r.ProviderBusy
                    ? "Sağlayıcı kanal açmayı kısa süreliğine durdurdu (kanallar çok hızlı değiştirilmiş olabilir). 1 dakika bekleyip tekrar deneyin."
                    : $"{r.OriginalName ?? "Bu kanal"} şu an sağlayıcıda açılmıyor{(r.OriginalName == null ? string.Empty : " ve açılan bir yedeği yok")}. Biraz sonra tekrar deneyin.";
                LiveFallback.Notify(_sessionManager, id, clientIp, text, _logger, TimeSpan.FromSeconds(1.5));
                Response.Headers.RetryAfter = "60";
                return StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            if (r.Note != null)
            {
                LiveFallback.Notify(_sessionManager, id, clientIp, r.Note, _logger, TimeSpan.Zero);
            }
            else if (r.FallbackName != null)
            {
                LiveFallback.Notify(_sessionManager, id, clientIp, $"{r.OriginalName} şu an sağlayıcıda açılmıyor; yerine {r.FallbackName} açıldı.", _logger, TimeSpan.Zero);
            }

            // Cihaz saglayicinin ilk adimini kendisi ister. Yoklamanin aldigi yayin sunucusu adresine
            // (r.Location) yonlendirmek LG TV'de yayini 15-25 sn sonra kesiyordu (11.12.2026, 1.5.15.0).
            target = r.Url;
        }

        if (!cfg.ProxyStreams)
        {
            return Redirect(target);
        }

        return await ProxyAsync(target, guardLive).ConfigureAwait(false);
    }

    /// <summary>Yayini sunucu uzerinden aktarir; sifre hicbir oynaticiya ulasmaz.</summary>
    private async Task<ActionResult> ProxyAsync(string target, bool guardLive)
    {
        var ct = HttpContext.RequestAborted;
        var http = _httpClientFactory.CreateClient();
        http.Timeout = Timeout.InfiniteTimeSpan;

        using var req = new HttpRequestMessage(HttpMethods.IsHead(Request.Method) ? HttpMethod.Head : HttpMethod.Get, target);
        req.Headers.TryAddWithoutValidation("User-Agent", XtreamClient.UserAgent);
        foreach (var name in new[] { HeaderNames.Range, HeaderNames.IfRange })
        {
            if (Request.Headers.TryGetValue(name, out var value))
            {
                req.Headers.TryAddWithoutValidation(name, value.ToString());
            }
        }

        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return StatusCode(StatusCodes.Status502BadGateway);
        }

        using (resp)
        {
            if (guardLive && LiveRetryGuard.IsRefusal((int)resp.StatusCode))
            {
                LiveRetryGuard.Refused();
                _logger.LogWarning("Xtream STRM: saglayici canli yayini reddetti ({Status}); 3 dk yeniden denenmeyecek.", (int)resp.StatusCode);
            }

            Response.StatusCode = (int)resp.StatusCode;
            foreach (var name in ForwardedResponseHeaders)
            {
                if (resp.Headers.TryGetValues(name, out var values) || resp.Content.Headers.TryGetValues(name, out values))
                {
                    Response.Headers[name] = values.ToArray();
                }
            }

            if (!HttpMethods.IsHead(Request.Method))
            {
                try
                {
                    await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await body.CopyToAsync(Response.Body, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException)
                {
                    // Oynatici baglantiyi kapatti (sarma, durdurma): normal.
                }
            }
        }

        return new EmptyResult();
    }
}
