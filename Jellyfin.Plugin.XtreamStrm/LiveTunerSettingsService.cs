using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Canli TV dogrudan oynatma ayari degisince (ve Jellyfin acilisinda) Xtream tuner'inin kanal sinirini
/// ve akis paylasimini hemen gunceller. Akis paylasimi acik kalirsa sunucu saglayiciya kendisi baglanir
/// ve tek baglantili hesapta istemcinin dogrudan baglantisi reddedilir.
/// </summary>
public class LiveTunerSettingsService : IHostedService
{
    private readonly IConfigurationManager _config;
    private readonly ILogger<LiveTunerSettingsService> _logger;

    public LiveTunerSettingsService(IConfigurationManager config, ILogger<LiveTunerSettingsService> logger)
    {
        _config = config;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged += OnConfigurationChanged;
            Apply();
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged -= OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration e) => Apply();

    private void Apply()
    {
        try
        {
            if (Plugin.Instance?.Configuration is { SyncLive: true } cfg)
            {
                LiveTvSync.ApplyTunerSettings(_config, cfg, _logger);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Xtream STRM: Canli TV tuner ayari guncellenemedi: {Error}", ex.Message);
        }
    }
}
