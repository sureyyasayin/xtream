using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Kutuphane taramasindan sonra, klasoru Latin adla acilan film/dizilerin Jellyfin'deki adini da
/// duzeltir. TMDb'de Turkce ceviri yoksa Jellyfin ozgun adi (Korece, Rusca...) gosterir; bu gorev
/// adi eklentinin buldugu Turkce/Ingilizce adla degistirir ve "Ad" alanini kilitler (sonraki meta
/// veri yenilemesi geri almasin). Kullanicinin elle verdigi ya da zaten Latin olan adlara dokunmaz.
/// </summary>
public class LatinNamePostScanTask : ILibraryPostScanTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<LatinNamePostScanTask> _logger;

    public LatinNamePostScanTask(ILibraryManager libraryManager, ILogger<LatinNamePostScanTask> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    public async Task Run(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        if (plugin == null || !plugin.Configuration.PreferLatinTitles)
        {
            return;
        }

        var names = Manifest.Load(plugin.ManifestPath).DisplayNames;
        var done = 0;
        var changed = 0;
        foreach (var (path, title) in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(100.0 * done++ / Math.Max(1, names.Count));
            try
            {
                var item = _libraryManager.FindByPath(path, Directory.Exists(path));
                if (item == null || string.IsNullOrWhiteSpace(title) || item.Name == title
                    || !Naming.HasNonLatin(item.Name ?? string.Empty))
                {
                    continue;
                }

                if (string.IsNullOrEmpty(item.OriginalTitle))
                {
                    item.OriginalTitle = item.Name;
                }

                item.Name = title;
                if (!item.LockedFields.Contains(MetadataField.Name))
                {
                    item.LockedFields = item.LockedFields.Append(MetadataField.Name).ToArray();
                }

                await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
                changed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("Xtream STRM: {Path} adi guncellenemedi: {Error}", path, ex.Message);
            }
        }

        if (changed > 0)
        {
            _logger.LogInformation("Xtream STRM: {Count} film/dizinin Latin disi adi Turkce/Ingilizce adla degistirildi.", changed);
        }

        progress.Report(100);
    }
}
