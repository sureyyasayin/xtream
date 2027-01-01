using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.XtreamStrm.Api;

/// <summary>Web istemcisine eklenen canli TV kumanda betigini sunar (oturum acilmadan da yuklenir).</summary>
[ApiController]
[Route("XtreamStrm")]
[AllowAnonymous]
public class LiveTvRemoteController : ControllerBase
{
    private const string ResourceName = "Jellyfin.Plugin.XtreamStrm.Web.LiveTvRemote.js";

    private static readonly Lazy<string> Script = new(() => Read(ResourceName));

    private static readonly Lazy<string> ThemeScript = new(() => Read("Jellyfin.Plugin.XtreamStrm.Web.Themes.js"));

    private static readonly Lazy<string> DetailScript = new(() => Read("Jellyfin.Plugin.XtreamStrm.Web.Details.js"));

    private static readonly Lazy<string> HomeScript = new(() => Read("Jellyfin.Plugin.XtreamStrm.Web.FavoriteEpisodes.js"));

    private static readonly Lazy<string> ReconnectScript = new(() => Read("Jellyfin.Plugin.XtreamStrm.Web.LiveReconnect.js"));

    private static readonly Lazy<string> FullScript = new(() => Read("Jellyfin.Plugin.XtreamStrm.Web.FullAccount.js"));

    private static readonly Lazy<string> ThemeStyles = new(() => Read("Jellyfin.Plugin.XtreamStrm.Web.Themes.css"));

    private static string Read(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException(name + " bulunamadi.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [HttpGet("LiveTvRemote.js")]
    public ActionResult Get()
    {
        Response.Headers.CacheControl = "no-cache";
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null || !(cfg.LiveRemoteControl || cfg.LiveChannelList || cfg.OpenLibraryCard || cfg.TvDirectPlay || cfg.Themes || cfg.DetailInfo || cfg.FavoriteEpisodes || cfg.LiveReconnect || cfg.AskWhenFull || cfg.ShowSwitchMessages))
        {
            return Content(string.Empty, "application/javascript; charset=utf-8");
        }

        static string B(bool v) => v ? "true" : "false";
        var settings = "window.__xtreamLiveRemoteCfg={remote:" + B(cfg.LiveRemoteControl)
            + ",arrows:" + B(cfg.LiveRemoteArrows)
            + ",list:" + B(cfg.LiveChannelList)
            + ",libraryCard:" + B(cfg.OpenLibraryCard)
            + ",remoteVideo:" + B(cfg.TvDirectPlay)
            + ",theme:" + JsonSerializer.Serialize(cfg.DefaultTheme ?? string.Empty) + "};\n";
        return Content(settings + (cfg.AskWhenFull || cfg.ShowSwitchMessages ? FullScript.Value + "\n" : string.Empty) + (cfg.LiveReconnect ? ReconnectScript.Value + "\n" : string.Empty) + (cfg.Themes ? ThemeScript.Value + "\n" : string.Empty) + (cfg.DetailInfo ? DetailScript.Value + "\n" : string.Empty) + (cfg.FavoriteEpisodes ? HomeScript.Value + "\n" : string.Empty) + Script.Value, "application/javascript; charset=utf-8");
    }

    [HttpGet("Themes.css")]
    public ActionResult GetThemes()
    {
        Response.Headers.CacheControl = "no-cache";
        return Content(Plugin.Instance?.Configuration.Themes == true ? ThemeStyles.Value : string.Empty, "text/css; charset=utf-8");
    }
}
