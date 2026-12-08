using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Jellyfin Canli TV'de kanal acilamayinca (saglayici 403 verince ffmpeg hemen kapanir) oynatici
/// /videos/{kanal}/master.m3u8 / live.m3u8 isteklerini saniyede birkac kez tekrarlar; her istek yeni
/// bir ffmpeg baslatip saglayiciya yeniden baglanir. 08.12.2026'da 4 dakikada 234 deneme olmus ve
/// saglayici bu kanallari kilitlemisti. Bu ara katman ayni kanalin basarisiz isteklerini sayar; kisa
/// surede birkac kez basarisiz olursa o kanalin yeni istekleri bir sure Jellyfin'e (ve saglayiciya)
/// hic ulasmadan 503 ile yanitlanir. Calisan yayinlar etkilenmez: yalnizca basarisiz yanitlar sayilir.
/// </summary>
public partial class LiveTvFailureMiddleware
{
    private static readonly ConcurrentDictionary<Guid, bool> LiveItems = new();

    private readonly RequestDelegate _next;
    private readonly ILogger<LiveTvFailureMiddleware> _logger;

    public LiveTvFailureMiddleware(RequestDelegate next, ILogger<LiveTvFailureMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    [GeneratedRegex(@"/videos/([0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12})/(?:master|live|main)\.m3u8$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistPath();

    public async Task InvokeAsync(HttpContext context, ILibraryManager libraryManager)
    {
        Guid itemId = Guid.Empty;
        if (Plugin.Instance?.Configuration.LiveRetryGuard == true && HttpMethods.IsGet(context.Request.Method))
        {
            var match = PlaylistPath().Match(context.Request.Path.Value ?? string.Empty);
            if (match.Success && Guid.TryParse(match.Groups[1].Value, out var id)
                && LiveItems.GetOrAdd(id, key => LiveTvZapMiddleware.IsLive(libraryManager.GetItemById(key), libraryManager)))
            {
                itemId = id;
                if (LiveRetryGuard.ChannelBlocked(id) is { } wait)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    context.Response.Headers[HeaderNames.RetryAfter] = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                    return;
                }
            }
        }

        var failed = false;
        try
        {
            await _next(context).ConfigureAwait(false);
            failed = context.Response.StatusCode >= 500;
        }
        catch (Exception) when (itemId != Guid.Empty)
        {
            failed = true;
            throw;
        }
        finally
        {
            if (failed && itemId != Guid.Empty)
            {
                Report(itemId);
            }
        }
    }

    private void Report(Guid itemId)
    {
        if (LiveRetryGuard.ChannelFailed(itemId) is { } pause)
        {
            _logger.LogWarning(
                "Xtream STRM: canli kanal art arda acilamadi; saglayici kilitlemesin diye {Seconds} sn yeniden denenmeyecek ({Id}).",
                (int)pause.TotalSeconds,
                itemId);
        }
    }
}
