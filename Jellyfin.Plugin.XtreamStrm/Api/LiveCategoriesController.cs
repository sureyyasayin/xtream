using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.XtreamStrm.Api;

/// <summary>Canli TV kategorileri ve numara araliklari (kumanda betigi kategori gosterir ve atlar).</summary>
[ApiController]
[Route("XtreamStrm")]
[Authorize]
public class LiveCategoriesController : ControllerBase
{
    [HttpGet("LiveCategories")]
    public ActionResult Get()
    {
        // Xtream kategorileri, ardindan ek M3U listelerinin gruplari (5001'den).
        var plugin = Plugin.Instance;
        var list = new List<LiveTvSync.LiveCategory>();
        if (plugin != null)
        {
            list.AddRange(CatalogStore.Load<List<LiveTvSync.LiveCategory>>(plugin.LiveCategoriesPath));
            list.AddRange(CatalogStore.Load<List<LiveTvSync.LiveCategory>>(plugin.ExtraCategoriesPath));
        }

        Response.Headers.CacheControl = "no-cache";
        return Content(System.Text.Json.JsonSerializer.Serialize(list), "application/json; charset=utf-8");
    }
}
