using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.XtreamStrm.Api;

/// <summary>
/// Film ya da dizi izlerken ekranin solunda acilan listenin verisi: Xtream kategorileri ve
/// kategorideki filmlerin/dizilerin kutuphanedeki karsiligi. Kategoriler senkronizasyonun yazdigi
/// katalogdan okunur (saglayiciya istek gitmez); yalnizca kullanicinin gorebildigi ogeler doner.
/// Kategorilerin basinda ozel gruplar vardir: favoriler, son izlenenler, son eklenenler; ayrica arama.
/// </summary>
[ApiController]
[Route("XtreamStrm/WatchList")]
[Authorize]
public class WatchListController : ControllerBase
{
    private const string FavoritesKey = "fav";
    private const string RecentKey = "recent";
    private const string NewKey = "new";
    private const string NewSeriesKey = "newseries";
    private const string FavoriteNewKey = "favnew";
    private const string FindKey = "find";
    private const int RecentCount = 30;
    private const int FindCount = 100;
    private const int NewCount = 100;

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IDtoService _dtoService;
    private readonly IUserDataManager _userData;

    public WatchListController(ILibraryManager libraryManager, IUserManager userManager, IDtoService dtoService, IUserDataManager userData)
    {
        _userData = userData;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _dtoService = dtoService;
    }

    /// <summary>Kategoriler; "here": izlenen film/dizi bu kategoride.</summary>
    [HttpGet("{kind}")]
    public ActionResult GetCategories(string kind, [FromQuery] Guid? playing)
    {
        var path = playing is { } id && id != Guid.Empty ? _libraryManager.GetItemById(id)?.Path : null;
        var list = new List<object>();
        if (RequestUser.Of(this, _userManager) is { } user)
        {
            var type = TypeOf(kind);
            list.Add(new { key = FavoritesKey, name = "Favoriler", count = Favorites(type, user).Count, here = false });

            // Sayisi verilmez: sorgusu binlerce bolumde saniyeler surer, yalnizca grup acilinca yapilir.
            list.Add(new { key = RecentKey, name = "Son izlenenler", count = (int?)null, here = false });
            void Add(string key, string name, int count)
            {
                if (count > 0)
                {
                    list.Add(new { key, name, count, here = false });
                }
            }

            if (IsSeries(kind))
            {
                Add(FavoriteNewKey, "Favorilerimden yeni bölümler", NewEpisodes.ForFavorites(user, _libraryManager).Count);
                Add(NewKey, "Yeni bölüm gelenler", NewPaths(kind).Count());
                Add(NewSeriesKey, "Son eklenen diziler", NewSeriesPaths().Count());
            }
            else
            {
                Add(NewKey, "Son eklenen filmler", NewPaths(kind).Count());
            }
        }

        list.AddRange(Categories(kind).Select(c => new
        {
            key = CatalogStore.Hash(c.Name),
            name = c.Name,
            count = c.Paths.Count,
            here = path != null && c.Paths.Contains(path, StringComparer.Ordinal)
        }));
        return Ok(list);
    }

    /// <summary>Kategorideki filmler/diziler, Xtream sirasiyla; q: aranan ad (yalnizca "find" icin).</summary>
    [HttpGet("{kind}/{key}")]
    public ActionResult GetItems(string kind, string key, [FromQuery] string? q)
    {
        var user = RequestUser.Of(this, _userManager);
        if (user == null)
        {
            return Ok(Array.Empty<object>());
        }

        var type = TypeOf(kind);
        var favorites = Favorites(type, user);
        var ids = (key switch
        {
            FavoritesKey => favorites,
            RecentKey => Recent(type, user),
            NewKey => ByPath(type, NewPaths(kind)),
            NewSeriesKey => ByPath(type, NewSeriesPaths()),
            FavoriteNewKey => NewEpisodes.ForFavorites(user, _libraryManager).Select(n => n.Series.Id),
            FindKey => Find(type, q),
            _ => ByPath(type, Categories(kind).FirstOrDefault(c => CatalogStore.Hash(c.Name) == key).Paths)
        }).Distinct().ToArray();
        if (ids.Length == 0)
        {
            return Ok(Array.Empty<object>());
        }

        // Kullaniciyla sorulur: gizli kutuphane ve yas siniri Jellyfin'deki gibi uygulanir.
        var options = new DtoOptions(false)
        {
            EnableImages = true,
            ImageTypes = new[] { ImageType.Primary },
            ImageTypeLimit = 1,
            // Dizide izlenme durumu tum bolumlerin sayilmasini gerektirir; listede gerekmiyor.
            EnableUserData = type == BaseItemKind.Movie,
            AddCurrentProgram = false
        };
        var found = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            ItemIds = ids,
            IncludeItemTypes = new[] { type },
            Recursive = true,
            DtoOptions = options
        });

        var order = new Dictionary<Guid, int>();
        for (var i = 0; i < ids.Length; i++)
        {
            order[ids[i]] = i;
        }

        var favorite = favorites.ToHashSet();
        var items = found.OrderBy(i => order.GetValueOrDefault(i.Id, int.MaxValue)).ToList();
        return Ok(_dtoService.GetBaseItemDtos(items, options, user).Select(d => new
        {
            Id = d.Id.ToString("N"),
            d.Name,
            Year = d.ProductionYear,
            Ticks = d.RunTimeTicks,
            Rating = d.CommunityRating,
            Image = d.ImageTags != null && d.ImageTags.TryGetValue(ImageType.Primary, out var tag) ? tag : null,
            Position = d.UserData?.PlaybackPositionTicks ?? 0,
            Played = d.UserData?.Played ?? false,
            Fav = favorite.Contains(d.Id)
        }));
    }

    private static BaseItemKind TypeOf(string kind) => IsSeries(kind) ? BaseItemKind.Series : BaseItemKind.Movie;

    private IEnumerable<Guid> ByPath(BaseItemKind type, IEnumerable<string>? paths)
    {
        var map = LibraryIndex.Get(_libraryManager, type).Map;
        return (paths ?? Array.Empty<string>()).Where(map.ContainsKey).Select(p => map[p]);
    }

    /// <summary>Kullanicinin Jellyfin'deki favorileri, ada gore.</summary>
    private List<Guid> Favorites(BaseItemKind type, User user) =>
        _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[] { type },
            Recursive = true,
            IsFavorite = true,
            OrderBy = new[] { (ItemSortBy.SortName, SortOrder.Ascending) },
            DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false }
        }).Select(i => i.Id).ToList();

    /// <summary>Son izlenenler, yeniden eskiye (dizide: son izlenen bolumlerin dizileri).</summary>
    private List<Guid> Recent(BaseItemKind type, User user)
    {
        var series = type == BaseItemKind.Series;
        var items = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[] { series ? BaseItemKind.Episode : type },
            Recursive = true,
            OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) },
            Limit = series ? 300 : RecentCount,
            DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = true }
        });
        return items.Where(i => _userData.GetUserData(user, i)?.LastPlayedDate != null)
            .Select(i => i is Episode e ? e.SeriesId : i.Id)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .Take(RecentCount)
            .ToList();
    }

    /// <summary>Saglayiciya son eklenen filmler; dizide son eklenen bolumlerin dizileri. Yeniden eskiye.</summary>
    private static IEnumerable<string> NewPaths(string kind)
    {
        var all = IsSeries(kind)
            ? CatalogStore.Load<SeriesCatalog>(CatalogPath(kind)).Categories.SelectMany(c => c.Series).Select(s => (Path: s.Dir, Added: s.Episodes.Max(e => e.Added) ?? s.Added))
            : CatalogStore.Load<VodCatalog>(CatalogPath(kind)).Categories.SelectMany(c => c.Items).Select(m => (m.Path, m.Added));
        return all.Where(x => x.Path != null && x.Added != null)
            .OrderByDescending(x => x.Added)
            .Select(x => x.Path!)
            .Distinct()
            .Take(NewCount);
    }

    /// <summary>Saglayiciya son eklenen diziler (dizi numarasi sirayla verilir), yeniden eskiye.</summary>
    private static IEnumerable<string> NewSeriesPaths() =>
        CatalogStore.Load<SeriesCatalog>(CatalogPath("series")).Categories.SelectMany(c => c.Series)
            .Where(s => s.Dir != null && s.Id != null)
            .OrderByDescending(s => s.Id)
            .Select(s => s.Dir!)
            .Distinct()
            .Take(NewCount);

    /// <summary>Ada gore arama: butun sozcukler gecmeli; adi boyle baslayanlar once.</summary>
    private IEnumerable<Guid> Find(BaseItemKind type, string? q)
    {
        var text = LibraryIndex.Fold(q);
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return Array.Empty<Guid>();
        }

        text = string.Join(' ', words);
        var tight = text.Replace(" ", string.Empty, StringComparison.Ordinal);
        return LibraryIndex.Get(_libraryManager, type).Names
            .Where(n => words.All(w => n.Text.Contains(w, StringComparison.Ordinal))
                || n.Text.Replace(" ", string.Empty, StringComparison.Ordinal).Contains(tight, StringComparison.Ordinal))
            .OrderBy(n => n.Name == text ? 0 : n.Text.StartsWith(text, StringComparison.Ordinal) ? 1
                : n.Text.Contains(" " + text, StringComparison.Ordinal) ? 2 : 3)
            .ThenBy(n => n.Text, StringComparer.Ordinal)
            .Take(FindCount)
            .Select(n => n.Id);
    }

    private static bool IsSeries(string kind) => string.Equals(kind, "series", StringComparison.OrdinalIgnoreCase);

    private static string CatalogPath(string kind) =>
        IsSeries(kind) ? Plugin.Instance!.SeriesCatalogPath : Plugin.Instance!.VodCatalogPath;

    private static List<(string Name, List<string> Paths)> Categories(string kind)
    {
        var all = IsSeries(kind)
            ? CatalogStore.Load<SeriesCatalog>(CatalogPath(kind)).Categories
                .Select(c => (c.Name, Paths: c.Series.Where(s => s.Dir != null).Select(s => s.Dir!).Distinct().ToList()))
            : CatalogStore.Load<VodCatalog>(CatalogPath(kind)).Categories
                .Select(c => (c.Name, Paths: c.Items.Where(m => m.Path != null).Select(m => m.Path!).Distinct().ToList()));
        return all.Where(c => c.Paths.Count > 0).ToList();
    }
}
