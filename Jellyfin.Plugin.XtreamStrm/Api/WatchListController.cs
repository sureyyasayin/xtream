using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.XtreamStrm.Api;

/// <summary>
/// Film ya da dizi izlerken ekranin solunda acilan listenin verisi: Xtream kategorileri ve
/// kategorideki filmlerin/dizilerin kutuphanedeki karsiligi. Kategoriler senkronizasyonun yazdigi
/// katalogdan okunur (saglayiciya istek gitmez); yalnizca kullanicinin gorebildigi ogeler doner.
/// </summary>
[ApiController]
[Route("XtreamStrm/WatchList")]
[Authorize]
public class WatchListController : ControllerBase
{
    /// <summary>Yol -> kutuphane kimligi; binlerce filmde yollar tek tek sorulmasin diye saklanir.</summary>
    private static readonly Dictionary<BaseItemKind, (DateTime At, DateTime Stamp, Dictionary<string, Guid> Map)> Paths = new();
    private static readonly object PathsLock = new();
    private static readonly TimeSpan PathsAge = TimeSpan.FromMinutes(10);

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IDtoService _dtoService;

    public WatchListController(ILibraryManager libraryManager, IUserManager userManager, IDtoService dtoService)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _dtoService = dtoService;
    }

    /// <summary>Kategoriler; "here": izlenen film/dizi bu kategoride.</summary>
    [HttpGet("{kind}")]
    public ActionResult GetCategories(string kind, [FromQuery] Guid? playing)
    {
        var path = playing is { } id && id != Guid.Empty ? _libraryManager.GetItemById(id)?.Path : null;
        return Ok(Categories(kind).Select(c => new
        {
            key = CatalogStore.Hash(c.Name),
            name = c.Name,
            count = c.Paths.Count,
            here = path != null && c.Paths.Contains(path, StringComparer.Ordinal)
        }));
    }

    /// <summary>Kategorideki filmler/diziler, Xtream sirasiyla.</summary>
    [HttpGet("{kind}/{key}")]
    public ActionResult GetItems(string kind, string key)
    {
        var cat = Categories(kind).FirstOrDefault(c => CatalogStore.Hash(c.Name) == key);
        var user = CurrentUser();
        if (cat.Paths == null || user == null)
        {
            return Ok(Array.Empty<object>());
        }

        var type = IsSeries(kind) ? BaseItemKind.Series : BaseItemKind.Movie;
        var map = PathMap(type);
        var ids = cat.Paths.Select(p => map.TryGetValue(p, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();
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
            Played = d.UserData?.Played ?? false
        }));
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

    private Dictionary<string, Guid> PathMap(BaseItemKind type)
    {
        var stamp = CatalogStore.Stamp(CatalogPath(type == BaseItemKind.Series ? "series" : "movies"));
        lock (PathsLock)
        {
            if (Paths.TryGetValue(type, out var c) && c.Stamp == stamp && DateTime.UtcNow - c.At < PathsAge)
            {
                return c.Map;
            }

            var map = new Dictionary<string, Guid>(StringComparer.Ordinal);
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
            }

            Paths[type] = (DateTime.UtcNow, stamp, map);
            return map;
        }
    }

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
