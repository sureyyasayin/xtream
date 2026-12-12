using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.XtreamStrm.Api;

/// <summary>Ana sayfadaki "Favorilerimden yeni bolumler" satirinin verisi (Web/FavoriteEpisodes.js).</summary>
[ApiController]
[Route("XtreamStrm/FavoriteEpisodes")]
[Authorize]
public class FavoriteEpisodesController : ControllerBase
{
    private const int MaxCards = 24;

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IDtoService _dtoService;

    public FavoriteEpisodesController(ILibraryManager libraryManager, IUserManager userManager, IDtoService dtoService)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _dtoService = dtoService;
    }

    [HttpGet]
    public ActionResult Get()
    {
        if (Plugin.Instance?.Configuration.FavoriteEpisodes != true || RequestUser.Of(this, _userManager) is not { } user)
        {
            return Ok(Array.Empty<object>());
        }

        var fresh = NewEpisodes.ForFavorites(user, _libraryManager).Take(MaxCards).ToList();
        var options = new DtoOptions(false)
        {
            EnableImages = true,
            ImageTypes = new[] { ImageType.Primary, ImageType.Thumb, ImageType.Backdrop },
            ImageTypeLimit = 1,
            EnableUserData = true
        };
        var dtos = _dtoService.GetBaseItemDtos(fresh.Select(n => (BaseItem)n.Next).ToList(), options, user);
        return Ok(fresh.Zip(dtos, (n, d) => new
        {
            Id = d.Id.ToString("N"),
            Series = n.Series.Name,
            d.Name,
            Season = d.ParentIndexNumber,
            Episode = d.IndexNumber,
            n.Count,
            n.Added,
            Position = d.UserData?.PlaybackPositionTicks ?? 0,
            Percent = d.UserData?.PlayedPercentage ?? 0,
            Image = ImageOf(d)
        }));
    }

    /// <summary>"Siradaki" satirindaki gibi: dizinin yatay gorseli, yoksa bolumun karesi, yoksa afis.</summary>
    private static object? ImageOf(BaseItemDto d)
    {
        if (d.ParentThumbItemId is { } thumb && d.ParentThumbImageTag != null)
        {
            return new { Id = thumb.ToString("N"), Type = "Thumb", Tag = d.ParentThumbImageTag };
        }

        if (d.ParentBackdropItemId is { } backdrop && d.ParentBackdropImageTags is { Length: > 0 } tags)
        {
            return new { Id = backdrop.ToString("N"), Type = "Backdrop", Tag = tags[0] };
        }

        if (d.ImageTags != null && d.ImageTags.TryGetValue(ImageType.Primary, out var own))
        {
            return new { Id = d.Id.ToString("N"), Type = "Primary", Tag = own };
        }

        return d.SeriesId is { } series && d.SeriesPrimaryImageTag != null
            ? new { Id = series.ToString("N"), Type = "Primary", Tag = d.SeriesPrimaryImageTag }
            : null;
    }
}
