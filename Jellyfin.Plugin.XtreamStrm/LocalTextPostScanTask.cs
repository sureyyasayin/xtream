using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Kutuphane taramasindan sonra, Ingilizce kalan aciklamalari kutuphanenin diliyle (Turkce) degistirir. Jellyfin,
/// TMDb o an cevap vermezse ya da Turkce metin yoksa TheTVDB / OMDb'nin Ingilizce metnini yazar ve dolu alani bir
/// daha yenilemez. Sira: TMDb'deki ceviri, yoksa saglayicinin ozeti; ikisi de yoksa metin oldugu gibi kalir.
/// Yalnizca eklentinin klasorlerindeki ogeler; kilitli oge ve alanlara dokunulmaz. Saglayiciya istek yoktur.
/// </summary>
public class LocalTextPostScanTask : ILibraryPostScanTask
{
    /// <summary>Bir taramada en fazla bu kadar TMDb istegi (saniyede en cok 4).</summary>
    private const int MaxRequests = 2500;

    /// <summary>Bir taramada en fazla bu kadar surer; kalan sonraki taramaya kalir (sunucu yorulmasin).</summary>
    private static readonly TimeSpan MaxTime = TimeSpan.FromMinutes(10);

    /// <summary>Cevirisi bulunamayan bu kadar gun sonra yeniden sorulur.</summary>
    private const int RecheckDays = 30;

    // Turkcede de gecen kisa sozcukler (her, an, on, in, a) bilerek yok.
    private static readonly HashSet<string> EnglishWords = new(StringComparer.Ordinal)
    {
        "the", "and", "of", "his", "with", "who", "their", "from", "when", "after", "into", "they", "is", "to", "for", "that", "by"
    };

    private readonly ILibraryManager _libraryManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<LocalTextPostScanTask> _logger;

    public LocalTextPostScanTask(ILibraryManager libraryManager, IHttpClientFactory httpClientFactory, ILogger<LocalTextPostScanTask> logger)
    {
        _libraryManager = libraryManager;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>Metin Ingilizce mi (sik gecen Ingilizce sozcuklerden anlasilir).</summary>
    internal static bool IsEnglish(string? text)
    {
        var words = (text ?? string.Empty).ToLowerInvariant().Split(
            new[] { ' ', '\n', '\r', '\t', ',', '.', ';', ':', '!', '?', '"', '(', ')', '-' },
            StringSplitOptions.RemoveEmptyEntries);
        var hits = words.Where(EnglishWords.Contains).ToList();
        return hits.Distinct().Count() >= 2 && hits.Count >= words.Length * 0.12;
    }

    /// <summary>Oge, dili Ingilizce olmayan bir kutuphanede mi ve aciklamasi Ingilizce mi kalmis.</summary>
    internal static bool NeedsLocalText(BaseItem item) =>
        IsEnglish(item.Overview) && Language(item) != null;

    public async Task Run(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        if (plugin == null || !plugin.Configuration.LocalizeTexts)
        {
            return;
        }

        var clock = Stopwatch.StartNew();
        var groups = Groups(plugin.Configuration, cancellationToken);
        if (groups.Count == 0)
        {
            return;
        }

        var plots = ProviderPlots(plugin);
        var checks = new Dictionary<string, long>(CatalogStore.Load<TextChecks>(plugin.TextChecksPath).Items, StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var http = _httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(15);
        var tmdb = new TmdbTitles(http, _logger);
        var (asked, titles, episodes, done, waiting) = (0, 0, 0, 0, 0);

        try
        {
            foreach (var (path, language, group) in groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (clock.Elapsed > MaxTime)
                {
                    waiting += group.Count;
                    continue;
                }

                progress.Report(100.0 * done++ / groups.Count);
                var key = language + ":" + path;
                JsonElement? found = null;
                if (path != null && asked < MaxRequests && !tmdb.Failed && !(checks.TryGetValue(key, out var at) && now - at < RecheckDays * 86400L))
                {
                    asked++;
                    found = await tmdb.LocalAsync(path, language, cancellationToken).ConfigureAwait(false);
                    if (!tmdb.Failed)
                    {
                        checks[key] = now;
                    }
                }

                var left = false;
                foreach (var light in group)
                {
                    var (text, title) = Find(light, found);
                    text ??= plots.GetValueOrDefault(light.Path) is { } plot && !IsEnglish(plot) ? plot : null;

                    // Tam hali tek tek yuklemek pahali (binlerce bolumde yarim saat); yalnizca degisecek oge yuklenir.
                    if (text == null || _libraryManager.GetItemById(light.Id) is not { } item
                        || item.IsLocked || item.LockedFields.Contains(MetadataField.Overview))
                    {
                        left = true;
                        continue;
                    }

                    item.Overview = text;
                    if (title != null && !item.LockedFields.Contains(MetadataField.Name))
                    {
                        item.Name = title;
                    }

                    await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
                    _ = item is Episode ? episodes++ : titles++;
                }

                if (!left)
                {
                    checks.Remove(key);
                }
            }
        }
        finally
        {
            CatalogStore.Save(plugin.TextChecksPath, new TextChecks { Items = checks });
        }

        if (titles + episodes + waiting > 0)
        {
            _logger.LogInformation(
                "Xtream STRM: Ingilizce kalan {Titles} film/dizi ve {Episodes} bolum aciklamasi kutuphanenin diliyle degistirildi ({Asked} TMDb istegi, {Seconds} sn); sonraki taramaya kalan: {Waiting}.",
                titles,
                episodes,
                asked,
                (int)clock.Elapsed.TotalSeconds,
                waiting);
        }

        progress.Report(100);
    }

    private static string? Language(BaseItem item)
    {
        var language = item.GetPreferredMetadataLanguage();
        return string.IsNullOrWhiteSpace(language) || language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? null : language;
    }

    /// <summary>
    /// Eklentinin klasorlerindeki, aciklamasi Ingilizce kalmis ogeler: film ve dizi tek tek, bolumler sezon sezon
    /// (bir istekte sezonun butun bolumleri gelir). Yuz bini askin bolum olabilir; ogeler toplu sorguyla, eksik
    /// alanlarla gelir. Bunlar yalnizca okunur: kaydedilirse eksik alanlar silinir.
    /// Bolumler dizi dizi sorulmaz: ust ogeye gore sorgu (AncestorIds, Parent) buyuk kutuphanede dizi basina 0,4 sn
    /// surer (2.800 dizide 19 dk); 86 bin bolumun hepsi tek sorguda 4 sn.
    /// </summary>
    private List<(string? Path, string Language, List<BaseItem> Items)> Groups(Configuration.PluginConfiguration cfg, CancellationToken ct)
    {
        var roots = new[] { cfg.MoviesPath, cfg.SeriesPath }.Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.TrimEnd('/', '\\') + Path.DirectorySeparatorChar).ToArray();
        IEnumerable<BaseItem> Query(BaseItemKind type, params ItemFields[] fields) => _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { type },
            Recursive = true,
            IsVirtualItem = false,
            DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false, Fields = fields }
        }).Where(i => !string.IsNullOrEmpty(i.Path) && Array.Exists(roots, r => i.Path.StartsWith(r, StringComparison.Ordinal)));

        var result = new List<(string? Path, string Language, List<BaseItem> Items)>();
        void AddTitle(BaseItem item, string kind)
        {
            if (!item.IsLocked && IsEnglish(item.Overview) && Language(item) is { } language)
            {
                result.Add((TmdbId(item) is { } id ? kind + "/" + id : null, language, new List<BaseItem> { item }));
            }
        }

        foreach (var movie in Query(BaseItemKind.Movie, ItemFields.ProviderIds))
        {
            AddTitle(movie, "movie");
        }

        var series = Query(BaseItemKind.Series, ItemFields.ProviderIds).ToList();
        series.ForEach(s => AddTitle(s, "tv"));
        ct.ThrowIfCancellationRequested();
        var english = Query(BaseItemKind.Episode).OfType<Episode>().Where(e => !e.IsLocked && IsEnglish(e.Overview)).ToLookup(e => e.SeriesId);
        foreach (var s in series)
        {
            if (!english.Contains(s.Id) || Language(s) is not { } language)
            {
                continue;
            }

            var id = TmdbId(s);
            result.AddRange(english[s.Id].GroupBy(e => e.ParentIndexNumber).Select(g => (
                id != null && g.Key is { } season ? "tv/" + id + "/season/" + season.ToString(CultureInfo.InvariantCulture) : null,
                language,
                g.Cast<BaseItem>().ToList())));
        }

        return result;
    }

    private static string? TmdbId(BaseItem item) =>
        long.TryParse(item.GetProviderId(MetadataProvider.Tmdb), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id.ToString(CultureInfo.InvariantCulture)
            : null;

    /// <summary>TMDb yanitindaki aciklama ve ad; ceviri yoksa null.</summary>
    private static (string? Text, string? Title) Find(BaseItem item, JsonElement? found)
    {
        if (found is not { } root)
        {
            return (null, null);
        }

        if (item is Episode episode)
        {
            if (!root.TryGetProperty("episodes", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return (null, null);
            }

            root = list.EnumerateArray().FirstOrDefault(e =>
                e.TryGetProperty("episode_number", out var n) && n.TryGetInt32(out var number) && number == episode.IndexNumber);
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }
        }

        var text = Text(root, "overview");
        if (text == null || IsEnglish(text))
        {
            return (null, null);
        }

        // "3. Bölüm" / "Episode 3" gibi adlar gercek bolum adinin yerine yazilmaz.
        var title = Text(root, item is Episode or Series ? "name" : "title");
        var usable = title != null && !Naming.HasNonLatin(title) && !(item is Episode && title.Any(char.IsDigit) && title.Length < 14);
        return (text, usable ? title : null);
    }

    private static string? Text(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()?.Trim() is { Length: > 0 } s ? s : null;

    /// <summary>Saglayicinin verdigi ozetler: film dosyasi ya da dizi klasoru -> ozet.</summary>
    private static Dictionary<string, string> ProviderPlots(Plugin plugin)
    {
        var plots = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!plugin.Configuration.ProviderInfo)
        {
            return plots;
        }

        var infos = CatalogStore.Load<VodInfoStore>(plugin.VodInfoPath).Items;
        foreach (var m in CatalogStore.Load<VodCatalog>(plugin.VodCatalogPath).Categories.SelectMany(c => c.Items))
        {
            if (m.Path != null && infos.GetValueOrDefault(m.Id)?.Plot is { Length: > 0 } plot)
            {
                plots.TryAdd(m.Path, plot);
            }
        }

        foreach (var s in CatalogStore.Load<SeriesCatalog>(plugin.SeriesCatalogPath).Categories.SelectMany(c => c.Series))
        {
            if (s.Dir != null && (s.Info?.Plot ?? s.Plot) is { } plot && !string.IsNullOrWhiteSpace(plot))
            {
                plots.TryAdd(s.Dir, plot.Trim());
            }
        }

        return plots;
    }
}

/// <summary>TMDb'de cevirisi bulunamayanlar: adres -> sorulma ani (Unix saniyesi).</summary>
public sealed class TextChecks
{
    public Dictionary<string, long> Items { get; set; } = new();
}
