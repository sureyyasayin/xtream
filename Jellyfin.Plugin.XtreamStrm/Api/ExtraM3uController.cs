using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm.Api;

/// <summary>Ayar sayfasindaki "Ek M3U listeleri": listedeki gruplar ve kayitli listelerin hemen uygulanmasi.</summary>
[ApiController]
[Route("XtreamStrm/ExtraM3u")]
[Authorize(Policy = "RequiresElevation")]
[Produces("application/json")]
public class ExtraM3uController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfigurationManager _config;
    private readonly ILibraryManager _libraryManager;
    private readonly ITaskManager _taskManager;
    private readonly ILogger<ExtraM3uController> _logger;

    public ExtraM3uController(IHttpClientFactory httpClientFactory, IConfigurationManager config, ILibraryManager libraryManager, ITaskManager taskManager, ILogger<ExtraM3uController> logger)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _libraryManager = libraryManager;
        _taskManager = taskManager;
        _logger = logger;
    }

    /// <summary>Listedeki gruplar (ornegin ulkeler) ve kanal sayilari.</summary>
    [HttpGet("Groups")]
    public async Task<ActionResult> Groups([FromQuery] string url, CancellationToken ct)
    {
        try
        {
            var groups = await ExtraPlaylists.GroupsAsync(_httpClientFactory, url ?? string.Empty, ct).ConfigureAwait(false);
            return Ok(new { ok = true, groups = groups.Select(g => new { name = g.Name, count = g.Count }) });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return Ok(new { ok = false, message = "Liste alınamadı: " + (ex is OperationCanceledException ? "zaman aşımı" : ex.Message) });
        }
    }

    /// <summary>Kayitli listeleri simdi uygular (kanallar denenir, Canli TV rehberi yenilenir).</summary>
    [HttpPost("Apply")]
    public async Task<ActionResult> Apply(CancellationToken ct)
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return NotFound();
        }

        var result = await ExtraPlaylists.RunAsync(_httpClientFactory, _config, _libraryManager, plugin.Configuration, plugin, _logger, ct).ConfigureAwait(false);
        var guide = false;
        if (result.Changed)
        {
            var worker = _taskManager.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == "RefreshGuide");
            // Calisiyorsa bitince bir kez daha calisir (yeni tuner o zaman okunur).
            if (worker != null)
            {
                _taskManager.QueueScheduledTask(worker.ScheduledTask, new TaskOptions());
                guide = true;
            }
        }

        return Ok(new { channels = result.Channels, lines = result.Lines, guide });
    }
}
