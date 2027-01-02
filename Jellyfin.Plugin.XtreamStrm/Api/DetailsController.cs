using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm.Api;

/// <summary>
/// Film/dizi sayfasina eklenen bolumun verisi (Web/Details.js): bilgi satirlari ve serinin filmleri
/// (kullanicinin kutuphanesinde gorebildikleri kimligiyle, digerleri yalnizca ad ve afisle).
/// </summary>
[ApiController]
[Route("XtreamStrm/Details")]
[Authorize]
public class DetailsController : ControllerBase
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IDtoService _dtoService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DetailsController> _logger;

    public DetailsController(
        ILibraryManager libraryManager,
        IUserManager userManager,
        IDtoService dtoService,
        IHttpClientFactory httpClientFactory,
        ILogger<DetailsController> logger)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _dtoService = dtoService;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    [HttpGet("{itemId}")]
    public async Task<ActionResult> Get(Guid itemId, CancellationToken cancellationToken)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg?.DetailInfo != true
            || RequestUser.Of(this, _userManager) is not { } user
            || _libraryManager.GetItemById<BaseItem>(itemId, user) is not { } item
            || item is not (Movie or Series))
        {
            return Ok(new { rows = Array.Empty<object>() });
        }

        var tv = item is Series;
        var tmdb = long.TryParse(item.GetProviderId("Tmdb"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number.ToString(CultureInfo.InvariantCulture)
            : null;
        var details = tmdb != null
            ? await TmdbDetails.GetAsync(_httpClientFactory, tv, tmdb, cfg.WatchButtons, _logger, cancellationToken).ConfigureAwait(false)
            : null;
        if (details == null)
        {
            return Ok(new { rows = OwnRows(item) });
        }

        var rows = details.Rows.ToList();
        if (item.RunTimeTicks is null or 0 && details.Minutes is { } m)
        {
            rows.Insert(0, ("Süre", m >= 60 ? $"{m / 60} sa {m % 60} dk" : $"{m} dk"));
        }

        return Ok(new
        {
            type = tv ? "Series" : "Movie",
            tmdb,
            rows = rows.Select(r => new { label = r.Label, value = r.Value }),
            providers = details.Providers.Select(p => new
            {
                name = p.Name,
                logo = p.Logo,
                url = cfg.WatchButtons ? p.Url : null,
                direct = p.Direct,
                tvApp = cfg.WatchButtons ? p.TvApp : null,
                tvTarget = cfg.WatchButtons ? p.TvTarget : null
            }),
            collection = details.Collection.Count > 1
                ? new { name = details.CollectionName, items = CollectionCards(details.Collection, item, tmdb!, user) }
                : null
        });
    }

    private List<object> CollectionCards(List<TmdbDetails.Title> titles, BaseItem current, string tmdb, User user)
    {
        var library = LibraryIndex.Get(_libraryManager, BaseItemKind.Movie).Tmdb;
        List<Guid> Copies(TmdbDetails.Title t) => t.Id == tmdb ? new List<Guid> { current.Id } : library.GetValueOrDefault(t.Id) ?? new List<Guid>();
        var visible = Visible(titles.SelectMany(Copies), user);
        return titles.Select(t =>
        {
            var item = Copies(t).Where(visible.ContainsKey).Select(id => visible[id]).FirstOrDefault();
            return (object)new
            {
                name = item.Name ?? t.Name,
                year = t.Year,
                id = item.Name == null ? null : item.Id.ToString("N"),
                tag = item.Tag,
                poster = t.Poster,
                soon = t.Soon,
                here = t.Id == tmdb
            };
        }).ToList();
    }

    /// <summary>TMDb'de karsiligi olmayanda: saglayicidan gelen ama Jellyfin'in sayfasinda gorunmeyen bilgiler.</summary>
    private static IEnumerable<object> OwnRows(BaseItem item)
    {
        if (item.PremiereDate is { } date)
        {
            yield return new { label = "Çıkış tarihi", value = date.ToString("d MMMM yyyy", CultureInfo.GetCultureInfo("tr-TR")) };
        }

        if (item.ProductionLocations is { Length: > 0 } places)
        {
            yield return new { label = "Yapım ülkesi", value = string.Join(", ", places) };
        }
    }

    /// <summary>Kullaniciyla sorulur: gizli kutuphane ve yas siniri Jellyfin'deki gibi uygulanir.</summary>
    private Dictionary<Guid, (Guid Id, string Name, string? Tag)> Visible(IEnumerable<Guid> ids, User user)
    {
        var list = ids.Distinct().ToArray();
        var result = new Dictionary<Guid, (Guid Id, string Name, string? Tag)>();
        if (list.Length == 0)
        {
            return result;
        }

        var options = new DtoOptions(false) { EnableImages = true, ImageTypes = new[] { ImageType.Primary }, ImageTypeLimit = 1, EnableUserData = false };
        var items = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            ItemIds = list,
            IncludeItemTypes = new[] { BaseItemKind.Movie },
            Recursive = true,
            DtoOptions = options
        });
        foreach (var d in _dtoService.GetBaseItemDtos(items, options, user))
        {
            result[d.Id] = (d.Id, d.Name, d.ImageTags != null && d.ImageTags.TryGetValue(ImageType.Primary, out var tag) ? tag : null);
        }

        return result;
    }
}
