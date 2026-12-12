using System.Globalization;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Kutuphane taramasindan sonra, bazi bilgileri bos kalan film/dizileri saglayicinin verdigi bilgiyle tamamlar
/// (ozet, tur, puan, yil, sure, ulke, fragman, oyuncular, afis, arka plan). Yalnizca BOS alanlar dolar; kullanicinin
/// kilitledigi oge ve alanlara dokunulmaz. Saglayiciya ek API istegi yoktur.
/// TMDb'de karsiligi olmayanlarda ayni bilgi kilitli nfo'da da vardir (XtreamSyncTask.WriteLockedNfo), ama Jellyfin
/// nfo'yu yalnizca ogeyi ilk eklerken okur; sonradan gelen kunye bu yuzden burada islenir.
/// </summary>
public class ProviderInfoPostScanTask : ILibraryPostScanTask
{
    /// <summary>Bir taramada en fazla bu kadar resim indirilir.</summary>
    private const int MaxImages = 200;

    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly ILogger<ProviderInfoPostScanTask> _logger;

    public ProviderInfoPostScanTask(
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        ILogger<ProviderInfoPostScanTask> logger)
    {
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _logger = logger;
    }

    public async Task Run(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        if (plugin == null || !plugin.Configuration.ProviderInfo)
        {
            return;
        }

        var infos = CatalogStore.Load<VodInfoStore>(plugin.VodInfoPath).Items;
        var known = new Dictionary<string, (ProviderInfo? Info, string? Poster)>(StringComparer.Ordinal);
        foreach (var m in CatalogStore.Load<VodCatalog>(plugin.VodCatalogPath).Categories.SelectMany(c => c.Items).Where(m => m.Path != null))
        {
            known.TryAdd(m.Path!, (infos.GetValueOrDefault(m.Id), m.Icon));
        }

        foreach (var s in CatalogStore.Load<SeriesCatalog>(plugin.SeriesCatalogPath).Categories.SelectMany(c => c.Series).Where(s => s.Dir != null))
        {
            known.TryAdd(s.Dir!, (s.Info, s.Cover));
        }

        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series },
            Recursive = true,
            DtoOptions = new DtoOptions(true) { EnableUserData = false }
        });
        var (done, changed, images) = (0, 0, 0);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(100.0 * done++ / items.Count);
            if (string.IsNullOrEmpty(item.Path) || !known.TryGetValue(item.Path, out var k))
            {
                continue;
            }

            try
            {
                // Kullanicinin kilitledigi ogeye dokunulmaz; eklentinin kilitledigi (TMDb'de karsiligi olmayan) doldurulur.
                if (item.IsLocked && !LockedByPlugin(item))
                {
                    continue;
                }

                var update = Fill(item, k.Info);
                if (k.Info?.Cast is { } cast && !item.LockedFields.Contains(MetadataField.Cast) && _libraryManager.GetPeople(item).Count == 0)
                {
                    await _libraryManager.UpdatePeopleAsync(item, People(k.Info, cast), cancellationToken).ConfigureAwait(false);
                    update = true;
                }

                foreach (var (type, url) in new[] { (ImageType.Primary, k.Info?.Poster ?? k.Poster), (ImageType.Backdrop, k.Info?.Backdrop) })
                {
                    if (!string.IsNullOrWhiteSpace(url) && images < MaxImages && !item.HasImage(type, 0))
                    {
                        images++;
                        update |= await SaveImageAsync(item, url, type, cancellationToken).ConfigureAwait(false);
                    }
                }

                if (update)
                {
                    await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
                    changed++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("Xtream STRM: {Path} bilgileri tamamlanamadi: {Error}", item.Path, ex.Message);
            }
        }

        if (changed > 0)
        {
            _logger.LogInformation("Xtream STRM: {Count} film/dizinin eksik bilgileri saglayicinin bilgisiyle tamamlandi.", changed);
        }

        progress.Report(100);
    }

    /// <summary>Yaninda eklentinin yazdigi kilitli nfo var mi.</summary>
    private static bool LockedByPlugin(BaseItem item)
    {
        var nfo = item is MediaBrowser.Controller.Entities.TV.Series ? Path.Combine(item.Path, XtreamSyncTask.NfoName) : Path.ChangeExtension(item.Path, ".nfo");
        return File.Exists(nfo) && File.ReadAllText(nfo).Contains(XtreamSyncTask.NfoMarker, StringComparison.Ordinal);
    }

    private static bool Fill(BaseItem item, ProviderInfo? info)
    {
        if (info == null)
        {
            return false;
        }

        var update = false;
        if (string.IsNullOrWhiteSpace(item.Overview) && info.Plot != null && !item.LockedFields.Contains(MetadataField.Overview))
        {
            item.Overview = info.Plot;
            update = true;
        }

        if (item.Genres.Length == 0 && info.Genres != null && !item.LockedFields.Contains(MetadataField.Genres))
        {
            item.Genres = info.Genres.ToArray();
            update = true;
        }

        if (item.CommunityRating == null && info.Rating != null)
        {
            item.CommunityRating = info.Rating;
            update = true;
        }

        if (item.PremiereDate == null && info.Released != null
            && DateTime.TryParseExact(info.Released, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
        {
            item.PremiereDate = date;
            item.ProductionYear ??= date.Year;
            update = true;
        }

        if (item.RunTimeTicks is null or 0 && info.Minutes is { } minutes)
        {
            item.RunTimeTicks = TimeSpan.FromMinutes(minutes).Ticks;
            update = true;
        }

        if (item.ProductionLocations is not { Length: > 0 } && info.Country != null && !item.LockedFields.Contains(MetadataField.ProductionLocations))
        {
            item.ProductionLocations = new[] { info.Country };
            update = true;
        }

        if (item.RemoteTrailers.Count == 0 && info.Trailer != null)
        {
            item.AddTrailerUrl("https://www.youtube.com/watch?v=" + info.Trailer);
            update = true;
        }

        return update;
    }

    private static List<PersonInfo> People(ProviderInfo info, List<string> cast)
    {
        var people = cast.Select((name, i) => new PersonInfo { Name = name, Type = PersonKind.Actor, SortOrder = i }).ToList();
        people.AddRange((info.Directors ?? new List<string>()).Select(name => new PersonInfo { Name = name, Type = PersonKind.Director }));
        return people;
    }

    private async Task<bool> SaveImageAsync(BaseItem item, string url, ImageType type, CancellationToken ct)
    {
        try
        {
            await _providerManager.SaveImage(item, url, type, null, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Xtream STRM: {Path} resmi alinamadi: {Error}", item.Path, ex.Message);
            return false;
        }
    }
}
