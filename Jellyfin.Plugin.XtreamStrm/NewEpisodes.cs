using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>Bir diziye son gelen izlenmemis bolumler: ilk izlenecek olan, kac tane olduklari, en yenisinin tarihi.</summary>
internal sealed record NewEpisodes(BaseItem Series, Episode Next, int Count, long Added)
{
    private const int Days = 30;

    /// <summary>
    /// Kullanicinin favori dizilerine son 30 gunde gelenler, yeniden eskiye. Xtream dizisinde tarih katalogdan
    /// (saglayiciya eklenme), kullanicinin kendi dosyalarinda Jellyfin'in eklenme tarihinden alinir.
    /// </summary>
    public static List<NewEpisodes> ForFavorites(User user, ILibraryManager libraryManager)
    {
        var plain = new DtoOptions(false) { EnableImages = false, EnableUserData = false };
        var favorites = libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[] { BaseItemKind.Series },
            Recursive = true,
            IsFavorite = true,
            DtoOptions = plain
        });
        var result = new List<NewEpisodes>();
        if (favorites.Count == 0)
        {
            return result;
        }

        var since = DateTimeOffset.UtcNow.AddDays(-Days);
        var catalog = CatalogStore.Load<SeriesCatalog>(Plugin.Instance!.SeriesCatalogPath).Categories
            .SelectMany(c => c.Series).Where(s => s.Dir != null).ToLookup(s => s.Dir!, StringComparer.Ordinal);
        foreach (var series in favorites)
        {
            // Jellyfin ayni diziyi farkli klasorlerden birlestirebilir (Xtream + kullanicinin indirdigi bolumler);
            // bolumler bu yuzden klasorden degil, dizinin ortak anahtarindan alinir.
            var query = new InternalItemsQuery(user)
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                Recursive = true,
                IsVirtualItem = false,
                IsPlayed = false,
                DtoOptions = plain
            };
            if (string.IsNullOrEmpty(series.PresentationUniqueKey))
            {
                query.AncestorIds = new[] { series.Id };
            }
            else
            {
                query.SeriesPresentationUniqueKey = series.PresentationUniqueKey;
            }

            var episodes = libraryManager.GetItemList(query).OfType<Episode>().Where(e => !string.IsNullOrEmpty(e.Path)).ToList();
            var folders = episodes.Select(e => SeriesFolder(e.Path)).Append(series.Path ?? string.Empty).Distinct(StringComparer.Ordinal)
                .Where(catalog.Contains).ToHashSet(StringComparer.Ordinal);
            var dates = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var s in folders.SelectMany(f => catalog[f]))
            {
                foreach (var e in s.Episodes.Where(e => e.Added >= since.ToUnixTimeSeconds()))
                {
                    if (s.EpisodePath(e.S, e.E) is { } path)
                    {
                        dates[path] = e.Added!.Value;
                    }
                }
            }

            var fresh = new List<(Episode Item, long Added)>();
            foreach (var episode in episodes)
            {
                if (dates.TryGetValue(episode.Path, out var at))
                {
                    fresh.Add((episode, at));
                }
                else if (!folders.Contains(SeriesFolder(episode.Path)) && episode.DateCreated >= since.UtcDateTime)
                {
                    fresh.Add((episode, new DateTimeOffset(DateTime.SpecifyKind(episode.DateCreated, DateTimeKind.Utc)).ToUnixTimeSeconds()));
                }
            }

            // Ayni bolum hem Xtream'de hem indirilmis olabilir; bir kez sayilir.
            fresh = fresh.GroupBy(f => f.Item.IndexNumber is { } n ? (f.Item.ParentIndexNumber + "x" + n) : f.Item.Path).Select(g => g.First()).ToList();
            if (fresh.Count > 0)
            {
                var next = fresh.OrderBy(f => f.Item.ParentIndexNumber ?? int.MaxValue).ThenBy(f => f.Item.IndexNumber ?? int.MaxValue).First().Item;
                result.Add(new NewEpisodes(series, next, fresh.Count, fresh.Max(f => f.Added)));
            }
        }

        return result.OrderByDescending(n => n.Added).ToList();
    }

    /// <summary>Bolum dosyasinin dizi klasoru (dizi/sezon/dosya).</summary>
    private static string SeriesFolder(string path) => Path.GetDirectoryName(Path.GetDirectoryName(path)) ?? string.Empty;
}
