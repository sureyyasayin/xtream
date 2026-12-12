using System.Globalization;
using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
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

        var items = Items(plugin.Configuration, cancellationToken);
        if (items.Count == 0)
        {
            return;
        }

        var plots = ProviderPlots(plugin);
        var checks = new Dictionary<string, long>(CatalogStore.Load<TextChecks>(plugin.TextChecksPath).Items, StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var http = _httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(15);
        var tmdb = new TmdbTitles(http, _logger);
        var (asked, titles, episodes, done) = (0, 0, 0, 0);

        // Film ve dizi tek tek; bolumler sezon sezon (bir istekte sezonun butun bolumleri gelir).
        var groups = items.Where(i => i is not Episode).Select(i => (Path: PathOf(i), Items: new List<BaseItem> { i }))
            .Concat(items.OfType<Episode>().GroupBy(PathOf).Select(g => (Path: g.Key, Items: g.Cast<BaseItem>().ToList())))
            .ToList();
        try
        {
            foreach (var (path, group) in groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress.Report(100.0 * done++ / groups.Count);
                var language = Language(group[0])!;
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
                foreach (var item in group)
                {
                    var (text, title) = Find(item, found);
                    text ??= plots.GetValueOrDefault(item.Path) is { } plot && !IsEnglish(plot) ? plot : null;
                    if (text == null)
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

        if (titles + episodes > 0)
        {
            _logger.LogInformation(
                "Xtream STRM: Ingilizce kalan {Titles} film/dizi ve {Episodes} bolum aciklamasi kutuphanenin diliyle degistirildi ({Asked} TMDb istegi).",
                titles,
                episodes,
                asked);
        }

        progress.Report(100);
    }

    private static string? Language(BaseItem item)
    {
        var language = item.GetPreferredMetadataLanguage();
        return string.IsNullOrWhiteSpace(language) || language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? null : language;
    }

    /// <summary>
    /// Eklentinin klasorlerindeki, aciklamasi Ingilizce kalmis ogeler. Yuz bini askin bolum olabilir: once yalnizca
    /// metinlere (bolumlerde dizi dizi) bakilir, degisecek olanlar tam haliyle ayrica alinir.
    /// </summary>
    private List<BaseItem> Items(Configuration.PluginConfiguration cfg, CancellationToken ct)
    {
        var roots = new[] { cfg.MoviesPath, cfg.SeriesPath }.Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.TrimEnd('/', '\\') + Path.DirectorySeparatorChar).ToArray();
        IEnumerable<BaseItem> Query(BaseItemKind type, Guid? parent) => _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { type },
            AncestorIds = parent is { } id ? new[] { id } : Array.Empty<Guid>(),
            Recursive = true,
            IsVirtualItem = false,
            DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false }
        }).Where(i => !string.IsNullOrEmpty(i.Path) && Array.Exists(roots, r => i.Path.StartsWith(r, StringComparison.Ordinal)));

        var result = new List<BaseItem>();
        void Add(IEnumerable<BaseItem> items)
        {
            foreach (var id in items.Where(i => IsEnglish(i.Overview)).Select(i => i.Id).ToList())
            {
                if (_libraryManager.GetItemById(id) is { } item && NeedsLocalText(item)
                    && !item.IsLocked && !item.LockedFields.Contains(MetadataField.Overview))
                {
                    result.Add(item);
                }
            }
        }

        Add(Query(BaseItemKind.Movie, null));
        var series = Query(BaseItemKind.Series, null).ToList();
        Add(series);
        foreach (var s in series)
        {
            ct.ThrowIfCancellationRequested();
            Add(Query(BaseItemKind.Episode, s.Id));
        }

        return result;
    }

    /// <summary>Ogenin TMDb adresi; kimligi bilinmiyorsa null.</summary>
    private static string? PathOf(BaseItem item)
    {
        static string? Id(BaseItem? i) =>
            long.TryParse(i?.GetProviderId(MetadataProvider.Tmdb), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0
                ? id.ToString(CultureInfo.InvariantCulture)
                : null;
        return item switch
        {
            Episode e => Id(e.Series) is { } series && e.ParentIndexNumber is { } season
                ? "tv/" + series + "/season/" + season.ToString(CultureInfo.InvariantCulture)
                : null,
            Series => Id(item) is { } id ? "tv/" + id : null,
            _ => Id(item) is { } id ? "movie/" + id : null
        };
    }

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
