using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm.Api;

/// <summary>
/// Izleme siniri doluyken sorulan soru (Web/FullAccount.js): kullanici bir hesap secince o hesaptaki diger cihazin
/// Xtream oynatmasi durdurulur ve o hesapta yer acilmasi beklenir. Yalnizca su an Xtream izleyen bir cihaz durdurulabilir.
/// </summary>
[ApiController]
[Route("XtreamStrm/Busy")]
[Authorize]
public class BusyController : ControllerBase
{
    private readonly ISessionManager _sessionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<BusyController> _logger;

    public BusyController(ISessionManager sessionManager, ILibraryManager libraryManager, ILogger<BusyController> logger)
    {
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    [HttpPost("Stop")]
    public async Task<ActionResult> Stop([FromQuery] string sessionId, [FromQuery] string? account, CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is not { AskWhenFull: true } || string.IsNullOrEmpty(sessionId))
        {
            return NotFound();
        }

        var ok = await BackupAccounts.StopAndWaitAsync(cfg, sessionId, _sessionManager, _libraryManager, _logger, ct, account).ConfigureAwait(false);
        return Ok(new { Ok = ok });
    }
}
