using System.Globalization;
using System.Text;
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
/// Kategorilerin basinda ozel gruplar vardir: favoriler, son izlenenler, bu hafta eklenenler; ayrica arama.
/// </summary>
[ApiController]
[Route("XtreamStrm/WatchList")]
[Authorize]
public class WatchListController : ControllerBase
{
    private const string FavoritesKey = "fav";
    private const string RecentKey = "recent";
    private const string NewKey = "new";
    private const string FindKey = "find";
    private const int RecentCount = 30;
    private const int FindCount = 100;

    /// <summary>Yol -> kutuphane kimligi ve aranacak adlar; binlerce filmde tek tek sorulmasin diye saklanir.</summary>
    private static readonly Dictionary<BaseItemKind, LibraryIndex> Indexes = new();
    private static readonly object IndexLock = new();
    private static readonly TimeSpan IndexAge = TimeSpan.FromMinutes(10);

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
        if (CurrentUser() is { } user)
        {
            var type = TypeOf(kind);
            list.Add(new { key = FavoritesKey, name = "Favoriler", count = Favorites(type, user).Count, here = false });

            // Sayisi verilmez: sorgusu binlerce bolumde saniyeler surer, yalnizca grup acilinca yapilir.
            list.Add(new { key = RecentKey, name = "Son izlenenler", count = (int?)null, here = false });
            var added = NewPaths(kind).Count();
            if (added > 0)
            {
                list.Add(new { key = NewKey, name = IsSeries(kind) ? "Bu hafta yeni bölüm gelenler" : "Bu hafta eklenenler", count = added, here = false });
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
        var user = CurrentUser();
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
        var map = Index(type).Map;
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

    /// <summary>Saglayiciya son 7 gunde eklenenler (dizide: yeni bolumu gelenler), yeniden eskiye.</summary>
    private static IEnumerable<string> NewPaths(string kind)
    {
        var since = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeSeconds();
        var all = IsSeries(kind)
            ? CatalogStore.Load<SeriesCatalog>(CatalogPath(kind)).Categories.SelectMany(c => c.Series).Select(s => (Path: s.Dir, s.Added))
            : CatalogStore.Load<VodCatalog>(CatalogPath(kind)).Categories.SelectMany(c => c.Items).Select(m => (m.Path, m.Added));
        return all.Where(x => x.Path != null && x.Added >= since)
            .OrderByDescending(x => x.Added)
            .Select(x => x.Path!)
            .Distinct();
    }

    /// <summary>Ada gore arama: butun sozcukler gecmeli; adi boyle baslayanlar once.</summary>
    private IEnumerable<Guid> Find(BaseItemKind type, string? q)
    {
        var text = Fold(q);
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return Array.Empty<Guid>();
        }

        text = string.Join(' ', words);
        var tight = text.Replace(" ", string.Empty, StringComparison.Ordinal);
        return Index(type).Names
            .Where(n => words.All(w => n.Text.Contains(w, StringComparison.Ordinal))
                || n.Text.Replace(" ", string.Empty, StringComparison.Ordinal).Contains(tight, StringComparison.Ordinal))
            .OrderBy(n => n.Name == text ? 0 : n.Text.StartsWith(text, StringComparison.Ordinal) ? 1
                : n.Text.Contains(" " + text, StringComparison.Ordinal) ? 2 : 3)
            .ThenBy(n => n.Text, StringComparer.Ordinal)
            .Take(FindCount)
            .Select(n => n.Id);
    }

    /// <summary>Buyuk/kucuk harf, Turkce harf ve aksan farki olmadan karsilastirmak icin sade metin.</summary>
    private static string Fold(string? value)
    {
        var sb = new StringBuilder();
        foreach (var c in (value ?? string.Empty).Replace('İ', 'i').Replace('I', 'i').Replace('ı', 'i').ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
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

    private LibraryIndex Index(BaseItemKind type)
    {
        var stamp = CatalogStore.Stamp(CatalogPath(type == BaseItemKind.Series ? "series" : "movies"));
        lock (IndexLock)
        {
            if (Indexes.TryGetValue(type, out var c) && c.Stamp == stamp && DateTime.UtcNow - c.At < IndexAge)
            {
                return c;
            }

            var map = new Dictionary<string, Guid>(StringComparer.Ordinal);
            var names = new List<(Guid Id, string Name, string Text)>();
            foreach (var item in _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { type },
                Recursive = true,
                DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false }
            }))
            {
                if (!string.IsNullOrEmpty(item.Path))
                {
                    map[item.Path] = item.Id;
                }

                var name = Fold(item.Name);
                var original = Fold(item.OriginalTitle);
                names.Add((item.Id, name, original.Length == 0 || original == name ? name : name + " " + original));
            }

            return Indexes[type] = new LibraryIndex(DateTime.UtcNow, stamp, map, names);
        }
    }

    private sealed record LibraryIndex(DateTime At, DateTime Stamp, Dictionary<string, Guid> Map, List<(Guid Id, string Name, string Text)> Names);

    private User? CurrentUser()
    {
        var claim = User.FindFirst("Jellyfin-UserId")?.Value;
        if (Guid.TryParse(claim, CultureInfo.InvariantCulture, out var id) && id != Guid.Empty)
        {
            return _userManager.GetUserById(id);
        }

        // API anahtari (yonetici) bir kullaniciya bagli degildir; kullanici adreste verilebilir.
        return Guid.TryParse(Request.Query["userId"], CultureInfo.InvariantCulture, out id) && id != Guid.Empty
            ? _userManager.GetUserById(id)
            : null;
    }
}
