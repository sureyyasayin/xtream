using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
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
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<ExtraM3uController> _logger;

    public ExtraM3uController(IHttpClientFactory httpClientFactory, IConfigurationManager config, ILibraryManager libraryManager, ITaskManager taskManager, IMediaEncoder mediaEncoder, ILogger<ExtraM3uController> logger)
    {
        _mediaEncoder = mediaEncoder;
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

    /// <summary>
    /// Kayitli listeleri arka planda uygular (kanallar denenir, Canli TV rehberi yenilenir); sonuc GET Apply ile
    /// okunur. Istege bagli degildir: 175 kanal ffprobe ile ~2,5 dk surer, tarayici ya da ara sunucu beklemeyi
    /// keserse is yarida kalmasin (02.01.2027 denemede istek iptal olunca uygulama da durmustu).
    /// </summary>
    [HttpPost("Apply")]
    public ActionResult Apply()
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return NotFound();
        }

        lock (JobLock)
        {
            if (_job == null || _job.IsCompleted)
            {
                _last = null;
                _job = Task.Run(() => RunJobAsync(plugin));
            }
        }

        return Ok(new { running = true });
    }

    /// <summary>Son uygulamanin durumu: suruyorsa running, bittiyse kanal sayisi ve satirlar.</summary>
    [HttpGet("Apply")]
    public ActionResult ApplyStatus()
    {
        lock (JobLock)
        {
            if (_job != null && !_job.IsCompleted)
            {
                return Ok(new { running = true });
            }

            return Ok(_last ?? new { running = false, none = true });
        }
    }

    private static readonly object JobLock = new();

    private static Task? _job;

    private static object? _last;

    private async Task RunJobAsync(Plugin plugin)
    {
        object status;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(20));
            var result = await ExtraPlaylists.RunAsync(_httpClientFactory, _config, _libraryManager, _mediaEncoder.ProbePath, plugin.Configuration, plugin, _logger, cts.Token).ConfigureAwait(false);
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

            status = new { running = false, channels = result.Channels, lines = result.Lines, guide };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Xtream STRM: ek M3U listeleri uygulanamadi.");
            status = new { running = false, channels = 0, lines = new List<string> { "Uygulanamadı: " + ex.Message }, guide = false };
        }

        lock (JobLock)
        {
            _last = status;
        }
    }
}
