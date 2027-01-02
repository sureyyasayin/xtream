using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.XtreamStrm.Configuration;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>Xtream icerigini .strm dosyalari olarak medya klasorlerine yazan zamanlanmis gorev.</summary>
public class XtreamSyncTask : IScheduledTask
{
    private static readonly HashSet<string> MetadataExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".nfo", ".xml", ".jpg", ".jpeg", ".png", ".webp", ".srt", ".ass", ".vtt", ".bif", ".strm", ".plexmatch"
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<XtreamSyncTask> _logger;
    private readonly IServerConfigurationManager _configurationManager;
    private readonly ITaskManager _taskManager;
    private readonly ITunerHostManager _tunerHostManager;
    private readonly IMediaEncoder _mediaEncoder;
    private bool _guideQueued;
    private StreamLinks? _links;
    private TmdbTitles? _tmdb;

    public XtreamSyncTask(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        IServerConfigurationManager configurationManager,
        ITaskManager taskManager,
        ITunerHostManager tunerHostManager,
        IMediaEncoder mediaEncoder,
        ILogger<XtreamSyncTask> logger)
    {
        _mediaEncoder = mediaEncoder;
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _configurationManager = configurationManager;
        _taskManager = taskManager;
        _tunerHostManager = tunerHostManager;
        _logger = logger;
    }

    public string Name => "Xtream STRM Senkronizasyonu";

    public string Key => "XtreamStrmSync";

    public string Description => "Xtream film ve dizilerini .strm kisayollari olarak medya klasorlerine yazar.";

    public string Category => "Xtream STRM";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(4).Ticks
        };
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _guideQueued = false;
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Eklenti yuklenmedi.");
        var cfg = plugin.Configuration;

        var http = _httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromMinutes(5);
        var client = new XtreamClient(http, cfg);

        var manifest = Manifest.Load(plugin.ManifestPath);
        if (!client.IsConfigured)
        {
            _logger.LogWarning("Xtream STRM: adres/kullanici/sifre girilmemis, senkronizasyon atlandi.");
            manifest.LastRun = DateTime.UtcNow;
            manifest.LastMessage = "Xtream bilgileri girilmemis.";
            manifest.Save(plugin.ManifestPath);
            return;
        }

        if (cfg.HideCredentials && string.IsNullOrEmpty(cfg.StreamSecret))
        {
            cfg.StreamSecret = StreamLinks.NewSecret();
            plugin.SaveConfiguration();
        }

        _links = new StreamLinks(client, cfg);
        if (cfg.PreferLatinTitles || cfg.SplitTitleSearch || cfg.StrictSeriesMatch || cfg.StrictMovieMatch)
        {
            var tmdbHttp = _httpClientFactory.CreateClient();
            tmdbHttp.Timeout = TimeSpan.FromSeconds(30);
            _tmdb = new TmdbTitles(tmdbHttp, _logger);
        }

        var linkNote = string.Empty;
        if (cfg.HideCredentials && !_links.Hidden)
        {
            linkNote = " UYARI: Jellyfin adresi bilinmedigi icin sifre .strm dosyalarinda acik kaldi (ayarlardan 'Jellyfin adresi'ni girin).";
            _logger.LogWarning("Xtream STRM: Jellyfin adresi bilinmiyor; .strm dosyalarina dogrudan Xtream adresi yaziliyor.");
        }

        var run = new RunState(manifest);
        var firstRun = manifest.LastRun == null;
        var complete = true;
        string? error = null;

        try
        {
            if (cfg.SyncMovies && cfg.MovieCategoryIds.Length > 0)
            {
                await SyncMoviesAsync(client, cfg, run, progress, cancellationToken).ConfigureAwait(false);
            }

            progress.Report(30);

            if (cfg.SyncSeries && cfg.SeriesCategoryIds.Length > 0)
            {
                await SyncSeriesAsync(client, cfg, run, progress, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Yarida kesildi: hicbir sey silinmez, yazilanlar kayda eklenir.
            SaveManifest(plugin, manifest, run, false, false, "Senkronizasyon iptal edildi.");
            throw;
        }
        catch (Exception ex)
        {
            complete = false;
            error = ex.Message;
            _logger.LogError(ex, "Xtream STRM: senkronizasyon hatasi");
        }

        progress.Report(95);

        // Canli TV, film/dizi senkronizasyonundan bagimsizdir.
        var liveText = string.Empty;
        try
        {
            var live = new LiveTvSync(_configurationManager, _logger);
            var (channels, liveChanged) = await live.RunAsync(client, cfg, plugin, cancellationToken).ConfigureAwait(false);
            liveText = $" Canli TV kanali: {channels}.";
            if (channels > 0)
            {
                var removed = await new StaleChannelCleaner(_libraryManager, _tunerHostManager, _logger).RunAsync(cancellationToken).ConfigureAwait(false);
                if (removed > 0)
                {
                    liveText += $" Kaldirilan eski kanal: {removed}.";
                }
            }

            if (liveChanged)
            {
                QueueGuideRefresh();
            }
        }
        catch (OperationCanceledException)
        {
            SaveManifest(plugin, manifest, run, false, false, "Senkronizasyon iptal edildi.");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Xtream STRM: canli TV senkronizasyon hatasi");
            liveText = " Canli TV HATASI: " + ex.Message;
            error ??= "Canli TV: " + ex.Message;
        }

        // Ek M3U listeleri (Xtream'e istek gitmez): kanallar yeniden denenir, acilmayanlar cikar, duzelenler geri gelir.
        try
        {
            var extra = await ExtraPlaylists.RunAsync(_httpClientFactory, _configurationManager, _libraryManager, _mediaEncoder.ProbePath, cfg, plugin, _logger, cancellationToken).ConfigureAwait(false);
            if (extra.Channels > 0 || extra.Lines.Count > 0)
            {
                liveText += $" Ek M3U kanali: {extra.Channels}.";
            }

            if (extra.Changed)
            {
                QueueGuideRefresh();
            }
        }
        catch (OperationCanceledException)
        {
            SaveManifest(plugin, manifest, run, false, false, "Senkronizasyon iptal edildi.");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Xtream STRM: ek M3U listeleri guncellenemedi: {Error}", ex.Message);
        }

        // Yedek hesaplarin film/dizi/kanal listesi (hesap basina 3 istek); alinamayan liste eskisiyle kalir.
        if (BackupAccounts.Enabled(cfg))
        {
            try
            {
                var lines = await BackupAccounts.RefreshAsync(_httpClientFactory, cfg, _logger, false, cancellationToken).ConfigureAwait(false);
                liveText += " Yedek hesaplar: " + string.Join("; ", lines) + ".";
            }
            catch (OperationCanceledException)
            {
                SaveManifest(plugin, manifest, run, false, false, "Senkronizasyon iptal edildi.");
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Xtream STRM: yedek hesap listeleri alinamadi: {Error}", ex.Message);
            }
        }

        // Eksik veriyle temizlik yapilmaz: alinamayan kategorinin kisayollari silinmesin.
        var cleanup = complete && run.FailedCategories == 0 && cfg.RemoveOrphans;
        if (cleanup)
        {
            RemoveOrphans(manifest, run);
        }


        var failedCats = run.FailedCategories > 0
            ? " EKSIK: " + string.Join(" | ", run.Errors) + " (sonraki senkronizasyonda yeniden denenir, bu turda silme yapilmadi)."
            : string.Empty;

        if (client.Blocked)
        {
            failedCats += " Sunucu ust uste istekleri reddettigi icin bu tur erken durduruldu; bir sure sonra yeniden deneyin.";
        }

        var message = !complete
            ? $"HATA: {error} (hicbir dosya silinmedi).{liveText}"
            : $"Film: {run.Movies}, dizi: {run.Series}, bolum: {run.Episodes}. Yeni/guncellenen dosya: {run.Written}, silinen: {run.Deleted}, " +
              $"mevcut klasor oldugu icin atlanan: {run.SkippedExisting}, hatali dizi: {run.FailedSeries}.{failedCats}{liveText}{linkNote}";

        SaveManifest(plugin, manifest, run, complete, cleanup, message);
        _logger.LogInformation("Xtream STRM: {Message}", message);

        // Ilk senkronizasyonda yapilmaz: kutuphane beklemeden dolsun, kunyeler sonraki gecelerde alinir.
        if (complete && !firstRun)
        {
            await FetchMovieInfoAsync(client, plugin, run, progress, cancellationToken).ConfigureAwait(false);
        }

        if (cfg.ScanLibraryAfterSync && (run.Written > 0 || run.Deleted > 0))
        {
            _libraryManager.QueueLibraryScan();
        }

        progress.Report(100);

        if (error != null)
        {
            throw new InvalidOperationException("Xtream STRM senkronizasyonu basarisiz: " + error);
        }
    }

    /// <summary>Jellyfin'in kendi "Rehberi Yenile" gorevini kuyruga alir (kanal listesi ve EPG yeniden okunur).</summary>
    private void QueueGuideRefresh()
    {
        // Canli TV ve ek listeler ayni calismada bir kez (iki kez kuyruga alinirsa rehber iki kez yenilenir).
        if (_guideQueued)
        {
            return;
        }

        _guideQueued = true;
        try
        {
            var worker = _taskManager.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == "RefreshGuide");
            if (worker != null)
            {
                _taskManager.QueueScheduledTask(worker.ScheduledTask, new TaskOptions());
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Xtream STRM: rehber yenileme baslatilamadi: {Error}", ex.Message);
        }
    }

    private static readonly Regex TvgNameRegex = new("tvg-name=\"([^\"]*)\"", RegexOptions.Compiled);
    private static readonly Regex GroupTitleRegex = new("group-title=\"([^\"]*)\"", RegexOptions.Compiled);
    private static readonly Regex LogoRegex = new("tvg-logo=\"([^\"]*)\"", RegexOptions.Compiled);
    private static readonly Regex SeriesUrlRegex = new(@"/series/[^/]+/[^/]+/(\d+)\.([A-Za-z0-9]{1,5})$", RegexOptions.Compiled);
    private static readonly Regex EpisodeRegex = new(@"^(.+?)\s+S(\d{1,3})\s*E(\d{1,4})\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Ogenin secili kategorileri (category_id ve category_ids, tekrarsiz).</summary>
    private static List<string> SelectedCategories(JsonElement el, HashSet<string> selected)
    {
        var result = new List<string>();
        var cat = XtreamClient.Str(el, "category_id");
        if (cat != null && selected.Contains(cat))
        {
            result.Add(cat);
        }

        if (el.TryGetProperty("category_ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
        {
            foreach (var id in ids.EnumerateArray())
            {
                var s = id.ValueKind == JsonValueKind.String ? id.GetString() : id.ValueKind == JsonValueKind.Number ? id.GetRawText() : null;
                if (s != null && selected.Contains(s) && !result.Contains(s))
                {
                    result.Add(s);
                }
            }
        }

        return result;
    }

    /// <summary>Bir ogenin secili kategorilerden birinde olup olmadigi (category_id ya da category_ids).</summary>
    private static bool InSelected(JsonElement el, HashSet<string> selected)
    {
        var cat = XtreamClient.Str(el, "category_id");
        if (cat != null && selected.Contains(cat))
        {
            return true;
        }

        if (el.TryGetProperty("category_ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
        {
            foreach (var id in ids.EnumerateArray())
            {
                var s = id.ValueKind == JsonValueKind.String ? id.GetString() : id.ValueKind == JsonValueKind.Number ? id.GetRawText() : null;
                if (s != null && selected.Contains(s))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Tum filmleri TEK istekle alir ve secili kategorilere gore suzer. Saglayicilar dakikada
    /// ~30 istekten sonra engelledigi icin kategori basina ayri istek atilmaz.
    /// </summary>
    private async Task SyncMoviesAsync(XtreamClient client, PluginConfiguration cfg, RunState run, IProgress<double> progress, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = await client.GetAsync("get_vod_streams", null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            run.Fail("Film listesi alinamadi: " + ex.Message);
            _logger.LogWarning("Xtream STRM: film listesi alinamadi: {Error}", ex.Message);
            return;
        }

        using var scope = doc;
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            run.Fail("Film listesi beklenen bicimde degil.");
            return;
        }

        // Bolumlerin eklenme tarihi bu listeden hesaplanir (SyncSeriesAsync).
        run.Dates = StreamDates.From(doc.RootElement);

        // Kategori adlari ve sirasi ("Xtream Filmler" kutusu icin); alinamazsa katalog bu tur yenilenmez.
        var catOrder = new List<string>();
        var catNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var catalogOk = true;
        try
        {
            using var cats = await client.GetAsync("get_vod_categories", null, ct).ConfigureAwait(false);
            if (cats.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in cats.RootElement.EnumerateArray())
                {
                    if (XtreamClient.Str(c, "category_id") is string cid && !catNames.ContainsKey(cid))
                    {
                        catOrder.Add(cid);
                        catNames[cid] = (XtreamClient.Str(c, "category_name") ?? cid).Trim();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            catalogOk = false;
            _logger.LogWarning("Xtream STRM: film kategori adlari alinamadi: {Error}", ex.Message);
        }

        progress.Report(5);
        var fixes = Naming.ParseFixes(cfg.TitleFixes);
        var infos = cfg.ProviderInfo ? CatalogStore.Load<VodInfoStore>(Plugin.Instance!.VodInfoPath).Items : new Dictionary<string, ProviderInfo>();
        var lacking = cfg.ProviderInfo ? MoviesWithoutOverview() : new HashSet<string>();
        var selected = new HashSet<string>(cfg.MovieCategoryIds, StringComparer.Ordinal);
        var vod = new Dictionary<string, VodCategory>(StringComparer.Ordinal);
        var total = Math.Max(1, doc.RootElement.GetArrayLength());
        var index = 0;

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if ((++index & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
                progress.Report(5 + (25.0 * index / total));
            }

            if (!InSelected(el, selected))
            {
                continue;
            }

            var id = XtreamClient.Str(el, "stream_id");
            var name = XtreamClient.Str(el, "name");
            if (id == null || name == null)
            {
                continue;
            }

            var ext = CleanExt(XtreamClient.Str(el, "container_extension"), "mp4");
            var year = XtreamClient.Str(el, "year");
            var tmdb = XtreamClient.Str(el, "tmdb") ?? XtreamClient.Str(el, "tmdb_id");
            string? imdb = null;

            // Listede kimlik yoksa filmin kunyesindeki kimlik denetlenir (daha once alindiysa).
            var info = infos.GetValueOrDefault(id);
            if (info?.Tmdb != null && !(long.TryParse(tmdb, out var listed) && listed > 0))
            {
                tmdb = info.Tmdb;
                year ??= info.Released;
            }

            // Elle duzeltme ya da bosluksuz bitisik ad (or. "AfterTruthDisinformationandtheCostofFakeNews"):
            // Jellyfin bu adla eslestiremez; dogru ad ve TMDb/IMDb kimligi klasor adina yazilir.
            if (fixes.TryGetValue(Naming.Key(name), out var fix))
            {
                (name, tmdb, imdb) = (fix.Title ?? (Naming.IsGlued(name) ? Naming.SplitGlued(name) : name), fix.Tmdb ?? tmdb, fix.Imdb);
            }
            else if (cfg.FixGluedTitles && Naming.IsGlued(name))
            {
                var g = await GluedMovieAsync(client, id, name, run, ct).ConfigureAwait(false);
                (name, tmdb, year) = (g.Title, tmdb ?? g.Tmdb, year ?? g.Year);
            }

            // Yili ada bitisik yazilmis ad ("Rio2011", "Up2009"): Jellyfin "Rio2011" diye arayip alakasiz kayit buluyordu.
            if (cfg.FixGluedTitles && fix == null)
            {
                (name, year) = Naming.SplitGluedYear(name, year);
            }

            // Adinda " - " ile ek parca olan, TMDb kimligi bilinmeyen film (or. "Çılgın Sürücü - Stuber"):
            // Jellyfin bu adla eslestiremez; TMDb'de parca parca aranir, kimlik klasor adina yazilir.
            if (cfg.SplitTitleSearch && imdb == null && !(long.TryParse(tmdb, out var knownTmdb) && knownTmdb > 0)
                && name.Contains(" - ", StringComparison.Ordinal))
            {
                tmdb = await SplitTitleTmdbAsync(id, name, year, cfg, run, ct).ConfigureAwait(false) ?? tmdb;
            }

            // "Xtream Filmler" kutusu: filmin secili her kategorisine (kutuphanedeki klasorden bagimsiz).
            var entry = new VodItem
            {
                Id = id,
                Name = Naming.Build(name, year, null, cfg.StripPrefixes).Base,
                Ext = ext,
                Icon = XtreamClient.Str(el, "stream_icon"),
                Year = ParseYear(year),
                Rating = ParseRating(XtreamClient.Str(el, "rating")),
                Tmdb = tmdb,
                Added = ParseUnix(XtreamClient.Str(el, "added"))
            };
            foreach (var catId in SelectedCategories(el, selected))
            {
                if (!vod.TryGetValue(catId, out var vc))
                {
                    vod[catId] = vc = new VodCategory { Name = catNames.GetValueOrDefault(catId, catId) };
                }

                vc.Items.Add(entry);
            }

            // Emin olunan TMDb eslesmesi: saglayici kimligi ad + yille denetlenir; emin olunmazsa kimlik yazilmaz.
            var strict = false;
            if (cfg.StrictMovieMatch && fix == null && imdb == null)
            {
                var plainName = Naming.Build(name, year, null, cfg.StripPrefixes);
                var current = Path.Combine(cfg.MoviesPath, plainName.Folder, plainName.Base + ".strm");
                if (await DecideMatchAsync(false, "movie:" + id, Naming.Build(name, null, null, cfg.StripPrefixes).Base, year, tmdb, current, run, ct).ConfigureAwait(false) is { } d)
                {
                    (strict, tmdb) = (true, d.Length > 0 ? d : null);
                    entry.Tmdb = tmdb;
                }
            }

            var (baseName, folder) = Naming.Build(name, year, tmdb, cfg.StripPrefixes, imdb);
            var dir = Path.Combine(cfg.MoviesPath, folder);

            // Latin disi adli film (or. "Поводир (2014)"): TMDb'deki Turkce/Ingilizce adla adlandirilir
            // (TMDb'de yoksa Jellyfin'in buldugu adla). Eski klasordeki .strm bu turda istenmedigi icin
            // normal temizlikle kaldirilir.
            var renamed = false;
            string? displayName = null;
            if (cfg.PreferLatinTitles && Naming.HasNonLatin(baseName)
                && await LatinNameAsync(id, false, Naming.Build(name, null, null, cfg.StripPrefixes).Base, year, tmdb, Path.Combine(dir, baseName + ".strm"), run, ct, strict).ConfigureAwait(false) is { } latin)
            {
                var latinTmdb = strict ? tmdb : latin.Tmdb;
                var (latinBase, latinFolder) = Naming.Build(latin.Title, year, latinTmdb, false);
                var latinDir = Path.Combine(cfg.MoviesPath, latinFolder);
                if (!Naming.HasNonLatin(latinBase) && run.Claim(latinDir))
                {
                    (baseName, folder, dir) = (latinBase, latinFolder, latinDir);
                    entry.Name = Naming.Build(latin.Title, year, null, false).Base;
                    entry.Tmdb = strict ? latinTmdb : latin.Tmdb ?? entry.Tmdb;
                    displayName = latin.Title;
                    renamed = true;
                }
            }

            if (!renamed && !run.Claim(dir))
            {
                run.SkippedExisting++;
                continue;
            }

            var file = Path.Combine(dir, baseName + ".strm");
            entry.Path = file;
            if (!run.Desired.Add(file))
            {
                continue; // ayni film birden fazla kez listelenmis
            }

            if (displayName != null)
            {
                run.DisplayNames[file] = displayName;
            }

            if (WriteIfChanged(file, _links!.Movie(id, ext)))
            {
                run.Written++;
            }

            // TMDb'de emin olunan eslesme yok: Jellyfin'in kendi aramasi da kapatilir (alakasiz filme baglanmasin).
            if (strict && tmdb == null)
            {
                var nfo = Path.Combine(dir, baseName + ".nfo");
                var title = displayName ?? Naming.Build(name, null, null, cfg.StripPrefixes).Base;
                var (nfoYear, rating, icon) = (year, XtreamClient.Str(el, "rating"), XtreamClient.Str(el, "stream_icon"));
                void Write(ProviderInfo? p) => WriteLockedNfo(nfo, false, title, nfoYear, rating, icon, p, run);
                Write(info);
                if (cfg.ProviderInfo && NeedsInfo(info))
                {
                    run.InfoWanted.Add((id, Write));
                }
            }
            else if (lacking.Contains(file) && NeedsInfo(info))
            {
                // TMDb'de var ama ozeti yok ya da Ingilizce: kunye alinir, taramadan sonra Provider/LocalTextPostScanTask yazar.
                run.InfoWanted.Add((id, null));
            }

            run.Movies++;
        }

        LogMatchStats("film", run);

        if (catalogOk)
        {
            var catalog = new VodCatalog();
            foreach (var catId in catOrder.Concat(vod.Keys.Except(catOrder)))
            {
                if (vod.TryGetValue(catId, out var vc) && vc.Items.Count > 0)
                {
                    vc.Items.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
                    catalog.Categories.Add(vc);
                }
            }

            CatalogStore.Save(Plugin.Instance!.VodCatalogPath, catalog);
        }
    }

    /// <summary>Bir senkronizasyonda en fazla bu kadar film kunyesi alinir (2,5 sn arayla ~17 dk); kalanlar sonraki gecelere kalir.</summary>
    private const int MaxInfoLookups = 400;

    /// <summary>Saglayicida bos cikan kunye bu kadar gun sonra yeniden sorulur.</summary>
    private const int EmptyInfoRecheckDays = 60;

    private static bool NeedsInfo(ProviderInfo? info) =>
        info == null || (!info.HasText() && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - info.At > EmptyInfoRecheckDays * 86400L);

    /// <summary>Kutuphanede ozeti olmayan ya da Ingilizce kalan filmlerin yollari.</summary>
    private HashSet<string> MoviesWithoutOverview() =>
        _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie },
            Recursive = true,
            DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(false) { EnableImages = false, EnableUserData = false }
        }).Where(i => !string.IsNullOrEmpty(i.Path)
            && (string.IsNullOrWhiteSpace(i.Overview) || (Plugin.Instance!.Configuration.LocalizeTexts && LocalTextPostScanTask.NeedsLocalText(i)))).Select(i => i.Path).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Jellyfin'de bilgisi olmayan filmlerin saglayicidaki kunyesi (get_vod_info): ozet, tur, oyuncular, yonetmen,
    /// fragman, arka plan, sure. Film basina bir istek oldugu icin gecede sinirli sayida ve bir kez alinir; kalici olarak
    /// vod-info.json'da durur. TMDb'de karsiligi olmayan filmin nfo'su hemen yeniden yazilir.
    /// </summary>
    private async Task FetchMovieInfoAsync(XtreamClient client, Plugin plugin, RunState run, IProgress<double> progress, CancellationToken ct)
    {
        if (run.InfoWanted.Count == 0)
        {
            return;
        }

        var items = new Dictionary<string, ProviderInfo>(CatalogStore.Load<VodInfoStore>(plugin.VodInfoPath).Items);

        // Sira her gece karistirilir: hep hata veren birkac film digerlerinin onunu tikamasin.
        var wanted = run.InfoWanted.OrderBy(_ => Random.Shared.Next()).Take(MaxInfoLookups).ToList();
        var (asked, filled) = (0, 0);
        var failed = new List<string>();
        try
        {
            foreach (var (id, write) in wanted)
            {
                // Ust uste hata: saglayici yorulmasin, kalanlar sonraki geceye.
                if (client.Blocked || failed.Count >= 3)
                {
                    break;
                }

                progress.Report(96 + (4.0 * asked++ / wanted.Count));
                try
                {
                    using var doc = await client.GetAsync("get_vod_info", "&vod_id=" + Uri.EscapeDataString(id), ct).ConfigureAwait(false);
                    var info = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("info", out var i) && i.ValueKind == JsonValueKind.Object
                        ? ProviderInfo.From(i)
                        : new ProviderInfo();
                    info.At = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    items[id] = info;

                    // Aradaki tek tuk hatalar saglayicidan degil filmden: bos sayilir, uzun sure yeniden sorulmaz.
                    failed.ForEach(f => items[f] = new ProviderInfo { At = info.At });
                    failed.Clear();
                    if (info.HasText())
                    {
                        filled++;
                    }

                    write?.Invoke(info);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed.Add(id);
                    _logger.LogDebug("Xtream STRM: {Id} icin film kunyesi alinamadi: {Error}", id, ex.Message);
                }
            }
        }
        finally
        {
            CatalogStore.Save(plugin.VodInfoPath, new VodInfoStore { Items = items });
        }

        _logger.LogInformation(
            "Xtream STRM: TMDb'de bilgisi olmayan {Asked} filmin kunyesi saglayicidan alindi ({Filled} tanesinde ozet/oyuncu var), kalan: {Left}",
            asked,
            filled,
            run.InfoWanted.Count - asked);
    }

    /// <summary>
    /// Bitisik adli filmin dogru adi, TMDb kimligi ve yili: once kayitli sonuc, yoksa Xtream film kunyesi
    /// (get_vod_info; yalnizca bu filmler icin, her film icin bir kez). Kunyede de duzgun ad yoksa ad
    /// buyuk harflerden bolunur. Istek basarisizsa sonuc kaydedilmez, sonraki senkronizasyonda yeniden denenir.
    /// </summary>
    private async Task<(string Title, string? Tmdb, string? Year)> GluedMovieAsync(XtreamClient client, string id, string name, RunState run, CancellationToken ct)
    {
        static string? Nz(string? v) => string.IsNullOrWhiteSpace(v) ? null : v;
        if (run.Manifest.FixedTitles.TryGetValue(id, out var known) && known.Split('\t') is { Length: 3 } k && k[0].Length > 0)
        {
            run.FixedTitles[id] = known;
            return (k[0], Nz(k[1]), Nz(k[2]));
        }

        var title = Naming.SplitGlued(name);
        if (run.GluedLookups >= MaxGluedLookups || client.Blocked)
        {
            return (title, null, null);
        }

        run.GluedLookups++;
        string? tmdb = null, year = null;
        try
        {
            using var doc = await client.GetAsync("get_vod_info", "&vod_id=" + Uri.EscapeDataString(id), ct).ConfigureAwait(false);
            var root = doc.RootElement;
            var info = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("info", out var i) ? i : default;
            var data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("movie_data", out var d) ? d : default;
            foreach (var cand in new[] { XtreamClient.Str(info, "name"), XtreamClient.Str(info, "o_name"), XtreamClient.Str(info, "title"), XtreamClient.Str(data, "name") })
            {
                if (cand != null && !Naming.IsGlued(cand) && cand.Any(char.IsLetter) && !Naming.IsNonLatin(cand))
                {
                    title = cand;
                    break;
                }
            }

            tmdb = XtreamClient.Str(info, "tmdb_id") ?? XtreamClient.Str(info, "tmdb");
            if (!long.TryParse(tmdb, out var t) || t <= 0)
            {
                tmdb = null;
            }

            year = Naming.NormalizeYear(XtreamClient.Str(info, "releasedate") ?? XtreamClient.Str(info, "release_date") ?? XtreamClient.Str(info, "year"));
            run.FixedTitles[id] = title + "\t" + tmdb + "\t" + year;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Xtream STRM: {Id} icin film kunyesi alinamadi: {Error}", id, ex.Message);
        }

        return (title, tmdb, year);
    }

    /// <summary>Dizinin klasor adi: elle duzeltme varsa o, bitisik adsa buyuk harflerden bolunmus hali.</summary>
    private static (string Name, string? Imdb) SeriesDisplayName(string seriesName, Dictionary<string, Naming.TitleFix> fixes, PluginConfiguration cfg, ref string? tmdb)
    {
        if (fixes.TryGetValue(Naming.Key(seriesName), out var fix))
        {
            tmdb = fix.Tmdb ?? tmdb;
            return (fix.Title ?? (Naming.IsGlued(seriesName) ? Naming.SplitGlued(seriesName) : seriesName), fix.Imdb);
        }

        return (cfg.FixGluedTitles && Naming.IsGlued(seriesName) ? Naming.SplitGlued(seriesName) : seriesName, null);
    }

    /// <summary>Bir senkronizasyonda bitisik adli filmler icin en fazla bu kadar get_vod_info istegi atilir.</summary>
    private const int MaxGluedLookups = 300;

    /// <summary>
    /// " - " ile ek parcali film adi icin TMDb kimligi. Jellyfin filmi mevcut klasorde zaten eslestirdiyse
    /// (TMDb kimligi varsa) null doner: klasor adi degismez, izlenme durumu korunur. Sonuc bir kez kaydedilir.
    /// </summary>
    private async Task<string?> SplitTitleTmdbAsync(string id, string name, string? year, PluginConfiguration cfg, RunState run, CancellationToken ct)
    {
        var key = "split:" + id;
        if (run.Manifest.TmdbTitles.TryGetValue(key, out var cached))
        {
            run.TmdbTitles[key] = cached;
            return cached.Length > 0 ? cached : null;
        }

        try
        {
            var (baseName, folder) = Naming.Build(name, year, null, cfg.StripPrefixes);
            var current = _libraryManager.FindByPath(Path.Combine(cfg.MoviesPath, folder, baseName + ".strm"), false);
            if (current != null && current.ProviderIds.TryGetValue("Tmdb", out var matched) && !string.IsNullOrEmpty(matched))
            {
                return null;
            }

            if (_tmdb is not { Available: true, Failed: false })
            {
                return null;
            }

            var found = await _tmdb.FindIdBySegmentsAsync(false, Naming.Build(name, null, null, cfg.StripPrefixes).Base, year, ct).ConfigureAwait(false);
            if (found != null || !_tmdb.Failed)
            {
                run.TmdbTitles[key] = found ?? string.Empty;
            }

            if (found != null)
            {
                _logger.LogInformation("Xtream STRM: {Name} -> TMDb {Id}", name, found);
            }

            return found;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Xtream STRM: {Name} icin TMDb kimligi aranamadi: {Error}", name, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Latin disi adli bir film/dizinin Latin alfabeli adi ve TMDb kimligi: once TMDb (Turkce, yoksa Ingilizce;
    /// sonuc bir kez alinip kaydedilir), TMDb'de bulunamazsa Jellyfin kutuphanesindeki ad.
    /// </summary>
    private async Task<(string Title, string? Tmdb)?> LatinNameAsync(string key, bool tv, string name, string? year, string? tmdb, string defaultPath, RunState run, CancellationToken ct, bool verified = false)
    {
        if (run.Manifest.TmdbTitles.TryGetValue(key, out var cached))
        {
            run.TmdbTitles[key] = cached;
            var parts = cached.Split('\t');
            if (parts.Length == 2 && parts[0].Length > 0)
            {
                return (parts[0], parts[1]);
            }
        }

        if (verified && tmdb == null)
        {
            // Emin olunan TMDb eslesmesi yok: TMDb'de ad aranmaz, kutuphanedeki (yanlis eslesmis olabilecek) ad kullanilmaz.
            if (run.Manifest.LatinTitles.TryGetValue(key, out var known) && !string.IsNullOrWhiteSpace(known))
            {
                run.LatinTitles[key] = known;
                return (known, null);
            }

            return null;
        }

        if (!run.Manifest.TmdbTitles.ContainsKey(key) && _tmdb is { Available: true, Failed: false })
        {
            try
            {
                if (await (verified ? _tmdb.TitleForIdAsync(tv, tmdb!, ct) : _tmdb.FindAsync(tv, name, year, tmdb, ct)).ConfigureAwait(false) is { } found)
                {
                    run.TmdbTitles[key] = found.Title + "\t" + found.TmdbId;
                    _logger.LogInformation("Xtream STRM: {Name} -> {Title} (TMDb {Id})", name, found.Title, found.TmdbId);
                    return (found.Title, found.TmdbId);
                }

                if (!_tmdb.Failed)
                {
                    run.TmdbTitles[key] = string.Empty; // TMDb'de yok: tekrar sorulmaz
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("Xtream STRM: {Name} icin TMDb adi alinamadi: {Error}", name, ex.Message);
            }
        }

        return LatinTitle(key, tv ? BaseItemKind.Series : BaseItemKind.Movie, defaultPath, tmdb, run) is string t ? (t, tmdb) : null;
    }

    /// <summary>
    /// Latin disi adli bir film/dizinin Latin alfabeli adi: once kayitli ad (klasor her turda ayni kalsin),
    /// yoksa kutuphanedeki ayni TMDb kimlikli ya da ayni yoldaki ogenin Jellyfin adi / ozgun adi.
    /// Xtream'e istek gitmez; film henuz taranmadiysa sonraki senkronizasyonda yeniden denenir.
    /// </summary>
    private string? LatinTitle(string id, BaseItemKind kind, string defaultPath, string? tmdb, RunState run)
    {
        if (run.Manifest.LatinTitles.TryGetValue(id, out var known) && !string.IsNullOrWhiteSpace(known))
        {
            run.LatinTitles[id] = known;
            return known;
        }

        try
        {
            BaseItem? item = null;
            if (long.TryParse(tmdb, out var tmdbId) && tmdbId > 0)
            {
                item = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { kind },
                    HasAnyProviderId = new Dictionary<string, string> { ["Tmdb"] = tmdbId.ToString(CultureInfo.InvariantCulture) },
                    Recursive = true
                }).FirstOrDefault(i => !Naming.IsNonLatin(i.Name ?? string.Empty) || !Naming.IsNonLatin(i.OriginalTitle ?? string.Empty));
            }

            item ??= _libraryManager.FindByPath(defaultPath, kind == BaseItemKind.Series);
            if (item == null)
            {
                return null;
            }

            foreach (var title in new[] { item.Name, item.OriginalTitle })
            {
                var t = title?.Trim();
                if (!string.IsNullOrEmpty(t) && !Naming.IsNonLatin(t) && t.Any(char.IsLetter))
                {
                    run.LatinTitles[id] = t;
                    return t;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Xtream STRM: {Id} icin Latin ad bulunamadi: {Error}", id, ex.Message);
        }

        return null;
    }

    /// <summary>Eklentinin yazdigi tvshow.nfo'yu taniyan isaret (temizlikte yalnizca bunlar silinir).</summary>
    internal const string NfoMarker = "<!-- Xtream STRM: TMDb'de emin olunan eslesme yok -->";

    internal const string NfoName = "tvshow.nfo";

    /// <summary>Bir senkronizasyonda en fazla bu kadar icerik TMDb'de denetlenir (kalanlar sonraki gecelere kalir).</summary>
    private const int MaxMatchChecks = 4000;

    /// <summary>Eslesmeyen dizi bu kadar gun sonra TMDb'de yeniden aranir (TMDb'ye sonradan eklenmis olabilir).</summary>
    private const int UnmatchedRecheckDays = 30;

    /// <summary>
    /// Secili kategorilerdeki dizilerin TMDb kimligini denetler (bkz. <see cref="DecideMatchAsync"/>).
    /// Bolum listesi acilmadan once calisir; Xtream'e istek gitmez.
    /// </summary>
    private async Task MatchSeriesAsync(
        HashSet<string> names,
        Dictionary<string, (string? Year, string? Tmdb, string? Cover, string? Plot, string? Rating, ProviderInfo? Info)> meta,
        Dictionary<string, Naming.TitleFix> fixes,
        PluginConfiguration cfg,
        Dictionary<string, string?> matches,
        RunState run,
        IProgress<double> progress,
        CancellationToken ct)
    {
        var done = 0;
        foreach (var seriesName in names)
        {
            if ((++done & 63) == 0)
            {
                progress.Report(31 + (4.0 * done / names.Count));
            }

            // Elle verilmis kimlik (Elle ad duzeltmeleri) denetlenmez.
            if (fixes.TryGetValue(Naming.Key(seriesName), out var fix) && (fix.Tmdb != null || fix.Imdb != null))
            {
                continue;
            }

            meta.TryGetValue(seriesName, out var info);
            var display = SeriesDisplayName(seriesName, fixes, cfg, ref info.Tmdb).Name;
            var plain = Path.Combine(cfg.SeriesPath, Naming.Build(display, info.Year, null, cfg.StripPrefixes).Folder);
            if (await DecideMatchAsync(true, seriesName, Naming.Build(display, null, null, cfg.StripPrefixes).Base, info.Year, info.Tmdb, plain, run, ct).ConfigureAwait(false) is { } d)
            {
                matches[seriesName] = d.Length > 0 ? d : null;
            }
        }

        LogMatchStats("dizi", run);
    }

    /// <summary>
    /// TMDb eslesme karari (dizi ve film): saglayici kimligi ad + yille tutuyor mu, tutmuyorsa TMDb'de emin olunan bir
    /// kayit var mi (<see cref="TmdbTitles.MatchAsync"/>). Donus: kimlik = klasore bu yazilir; bos = emin olunan eslesme
    /// yok (kimlik yazilmaz, kilitli nfo); null = karar yok, eski davranis (TMDb'ye ulasilamadi ya da Jellyfin'in mevcut
    /// eslesmesi zaten dogru, klasor degismesin). Sonuc bir kez alinip manifest'e yazilir (eslesmeyenler 30 gunde bir,
    /// saglayici kimligi degisince yeniden denetlenir).
    /// </summary>
    private async Task<string?> DecideMatchAsync(bool tv, string key, string name, string? year, string? providerTmdbRaw, string currentPath, RunState run, CancellationToken ct)
    {
        var providerTmdb = long.TryParse(providerTmdbRaw, out var p) && p > 0 ? p.ToString(CultureInfo.InvariantCulture) : string.Empty;
        if (run.Manifest.SeriesMatches.TryGetValue(key, out var cached)
            && cached.Split('\t') is { Length: 3 } c && c[0] == providerTmdb
            && (c[1].Length > 0 || (DateTime.TryParse(c[2], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when)
                                    && (DateTime.UtcNow - when).TotalDays < UnmatchedRecheckDays)))
        {
            run.SeriesMatches[key] = cached;
            return c[1].StartsWith('=') ? null : c[1];
        }

        if (_tmdb is not { Available: true, Failed: false } || run.MatchChecks >= MaxMatchChecks)
        {
            return null;
        }

        try
        {
            run.MatchChecks++;
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var (decided, id) = await _tmdb.MatchAsync(tv, name, year, providerTmdb, ct).ConfigureAwait(false);
            if (!decided)
            {
                return null;
            }

            // Saglayici kimlik vermemisse ve Jellyfin mevcut klasoru zaten eslestirdiyse: Jellyfin'in kimligi ayni ya da
            // ayni kurallarla dogrulaniyorsa klasor degismez, kilitlenmez ("=kimlik").
            if (providerTmdb.Length == 0
                && _libraryManager.FindByPath(currentPath, tv) is { } current
                && current.ProviderIds.TryGetValue("Tmdb", out var jf) && long.TryParse(jf, out var jfId) && jfId > 0)
            {
                var keep = id == jf;
                if (!keep && id == null)
                {
                    var check = await _tmdb.MatchAsync(tv, name, year, jf, ct).ConfigureAwait(false);
                    if (!check.Decided)
                    {
                        return null;
                    }

                    keep = check.Id == jf;
                }

                if (keep)
                {
                    run.SeriesMatches[key] = providerTmdb + "\t=" + jf + "\t" + today;
                    return null;
                }
            }

            if (id == null)
            {
                run.MatchUnmatched++;
                if (providerTmdb.Length > 0)
                {
                    run.MatchRejected++;
                    _logger.LogInformation("Xtream STRM: {Name} saglayici TMDb {Id} tutmuyor, emin olunan eslesme yok", name, providerTmdb);
                }
            }
            else if (id != providerTmdb)
            {
                _logger.LogInformation("Xtream STRM: {Name} -> TMDb {Id} (saglayici: {Old})", name, id, providerTmdb.Length > 0 ? providerTmdb : "-");
            }

            run.SeriesMatches[key] = providerTmdb + "\t" + (id ?? string.Empty) + "\t" + today;
            return id ?? string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Xtream STRM: {Name} icin TMDb eslesmesi denetlenemedi: {Error}", name, ex.Message);
            return null;
        }
    }

    private void LogMatchStats(string kind, RunState run)
    {
        if (run.MatchChecks > 0)
        {
            _logger.LogInformation(
                "Xtream STRM: {Kind} eslesme denetimi: {Asked} TMDb sorgusu, {Unmatched} icerikte emin olunan eslesme yok ({Rejected} yanlis saglayici kimligi)",
                kind,
                run.MatchChecks,
                run.MatchUnmatched,
                run.MatchRejected);
        }

        (run.MatchChecks, run.MatchUnmatched, run.MatchRejected) = (0, 0, 0);
    }

    /// <summary>
    /// TMDb'de karsiligi bulunamayan dizi (dir/tvshow.nfo) ya da film (film.strm yanina film.nfo) icin kilitli nfo:
    /// Jellyfin internetten bilgi aramaz (alakasiz kayda baglanmaz); ad, yil, aciklama, tur, oyuncular, yonetmen, ulke,
    /// fragman, sure, afis ve arka plan saglayicidan gelir.
    /// Kullanicinin ya da Jellyfin'in yazdigi nfo'ya (eklenti isareti yoksa) dokunulmaz.
    /// </summary>
    private void WriteLockedNfo(string file, bool tv, string title, string? year, string? rating, string? cover, ProviderInfo? info, RunState run)
    {
        try
        {
            if (File.Exists(file) && !File.ReadAllText(file).Contains(NfoMarker, StringComparison.Ordinal))
            {
                return;
            }

            var root = tv ? "tvshow" : "movie";
            static string X(string? v) => System.Security.SecurityElement.Escape(v?.Trim() ?? string.Empty);
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n");
            sb.Append(NfoMarker).Append('\n');
            sb.Append('<').Append(root).Append(">\n");
            sb.Append("  <title>").Append(X(title)).Append("</title>\n");
            void Add(string tag, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    sb.Append("  <").Append(tag).Append('>').Append(X(value)).Append("</").Append(tag).Append(">\n");
                }
            }

            Add("plot", info?.Plot);
            if (ParseYear(year) is { } y)
            {
                sb.Append("  <year>").Append(y.ToString(CultureInfo.InvariantCulture)).Append("</year>\n");
            }

            if ((ParseRating(rating) ?? info?.Rating) is { } r)
            {
                sb.Append("  <rating>").Append(r.ToString("0.#", CultureInfo.InvariantCulture)).Append("</rating>\n");
            }

            Add("premiered", info?.Released);
            Add("runtime", info?.Minutes?.ToString(CultureInfo.InvariantCulture));
            Add("country", info?.Country);
            foreach (var genre in info?.Genres ?? new List<string>())
            {
                Add("genre", genre);
            }

            foreach (var director in info?.Directors ?? new List<string>())
            {
                Add("director", director);
            }

            foreach (var actor in info?.Cast ?? new List<string>())
            {
                sb.Append("  <actor><name>").Append(X(actor)).Append("</name><type>Actor</type></actor>\n");
            }

            if (info?.Trailer != null)
            {
                Add("trailer", "https://www.youtube.com/watch?v=" + info.Trailer);
            }

            if ((Uri.TryCreate(cover?.Trim(), UriKind.Absolute, out var img) && (img.Scheme == Uri.UriSchemeHttp || img.Scheme == Uri.UriSchemeHttps)
                    ? img.ToString() : info?.Poster) is { } poster)
            {
                sb.Append("  <thumb aspect=\"poster\">").Append(X(poster)).Append("</thumb>\n");
            }

            if (info?.Backdrop != null)
            {
                sb.Append("  <fanart><thumb>").Append(X(info.Backdrop)).Append("</thumb></fanart>\n");
            }

            sb.Append("  <lockdata>true</lockdata>\n");
            sb.Append("</").Append(root).Append('>');
            if (WriteIfChanged(file, sb.ToString()))
            {
                run.Written++; // tarama baslasin: ProviderInfoPostScanTask yeni bilgiyi okutur
            }

            run.Desired.Add(file);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Xtream STRM: {File} yazilamadi: {Error}", file, ex.Message);
        }
    }

    private static int? ParseYear(string? value) =>
        value != null && value.Length >= 4 && int.TryParse(value.AsSpan(0, 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) && y > 1880 ? y : null;

    private static float? ParseRating(string? value) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var r) && r > 0 ? r : null;

    /// <summary>
    /// Dizileri saglayicinin M3U listesinden (tek istek, tum bolumler) okur. Dizi basina
    /// get_series_info istegi atmak binlerce istek demektir ve hiz sinirina takilir.
    /// </summary>
    private async Task SyncSeriesAsync(XtreamClient client, PluginConfiguration cfg, RunState run, IProgress<double> progress, CancellationToken ct)
    {
        // 1) Secili kategori kimliklerinin adlari (M3U'da bolumler kategori adiyla gruplanir).
        var selectedIds = new HashSet<string>(cfg.SeriesCategoryIds, StringComparer.Ordinal);
        var selectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var categoryOrder = new List<string>();
        try
        {
            using var cats = await client.GetAsync("get_series_categories", null, ct).ConfigureAwait(false);
            if (cats.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in cats.RootElement.EnumerateArray())
                {
                    var id = XtreamClient.Str(el, "category_id");
                    var name = XtreamClient.Str(el, "category_name");
                    if (id != null && name != null && selectedIds.Contains(id) && selectedNames.Add(name.Trim()))
                    {
                        categoryOrder.Add(name.Trim());
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            run.Fail("Dizi kategorileri alinamadi: " + ex.Message);
            _logger.LogWarning("Xtream STRM: dizi kategorileri alinamadi: {Error}", ex.Message);
            return;
        }

        // 2) Dizi kunyeleri (yil, tmdb) - yalnizca daha iyi eslesme icin; alinamasa da devam edilir.
        var meta = new Dictionary<string, (string? Year, string? Tmdb, string? Cover, string? Plot, string? Rating, ProviderInfo? Info)>(StringComparer.OrdinalIgnoreCase);
        var selectedSeries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changed = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var numbers = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var all = await client.GetAsync("get_series", null, ct).ConfigureAwait(false);
            if (all.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in all.RootElement.EnumerateArray())
                {
                    var name = XtreamClient.Str(el, "name");
                    if (name != null)
                    {
                        if (XtreamClient.Str(el, "category_id") is { } catId && selectedIds.Contains(catId))
                        {
                            selectedSeries.Add(name.Trim());
                        }

                        if (ParseUnix(XtreamClient.Str(el, "last_modified")) is { } at && at > changed.GetValueOrDefault(name.Trim()))
                        {
                            changed[name.Trim()] = at;
                        }

                        if (ParseUnix(XtreamClient.Str(el, "series_id")) is { } number && number > numbers.GetValueOrDefault(name.Trim()))
                        {
                            numbers[name.Trim()] = number;
                        }

                        meta.TryAdd(
                            name.Trim(),
                            (XtreamClient.Str(el, "year") ?? XtreamClient.Str(el, "releaseDate") ?? XtreamClient.Str(el, "release_date"),
                             XtreamClient.Str(el, "tmdb") ?? XtreamClient.Str(el, "tmdb_id"),
                             XtreamClient.Str(el, "cover"),
                             XtreamClient.Str(el, "plot"),
                             XtreamClient.Str(el, "rating"),
                             cfg.ProviderInfo ? ProviderInfo.From(el) : null));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Xtream STRM: dizi kunyeleri alinamadi, yil bilgisi olmadan devam ediliyor: {Error}", ex.Message);
        }

        var fixes = Naming.ParseFixes(cfg.TitleFixes);

        // 2b) TMDb eslesme denetimi (bolum listesi acilmadan once: liste akisi uzun sure beklemesin).
        var matches = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (cfg.StrictSeriesMatch)
        {
            await MatchSeriesAsync(selectedSeries, meta, fixes, cfg, matches, run, progress, ct).ConfigureAwait(false);
        }

        progress.Report(35);

        // 3) Bolumler: M3U akisi satir satir okunur (onlarca MB olabilir, bellege alinmaz).
        var folders = new Dictionary<string, (string Base, string Dir, bool Claimed)>(StringComparer.OrdinalIgnoreCase);

        // "Xtream Diziler" kutusu: kategori -> dizi -> bolumler (kutuphanedeki klasorden bagimsiz).
        var catalog = new Dictionary<string, Dictionary<string, CatalogSeries>>(StringComparer.OrdinalIgnoreCase);
        var seenEpisodes = new HashSet<string>(StringComparer.Ordinal);
        var catalogOk = false;
        try
        {
            using var resp = await client.OpenM3uAsync(ct).ConfigureAwait(false);
            var length = resp.Content.Headers.ContentLength ?? 0;
            await using var raw = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

            // Saglayici akisi yarida durdurursa sonsuza kadar beklenmez.
            await using var stream = new IdleTimeoutStream(raw, IdleTimeoutStream.DefaultTimeout, "Bolum listesi (M3U)");
            using var reader = new StreamReader(stream, Encoding.UTF8);

            string? line;
            string? pendingName = null;
            string? pendingGroup = null;
            string? pendingLogo = null;
            long read = 0;
            long lines = 0;

            while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) != null)
            {
                read += line.Length + 1;
                if ((++lines & 4095) == 0)
                {
                    // Uzunluk bilinmiyorsa tipik liste boyutuna (50 MB) gore yaklasik ilerleme.
                    var ratio = Math.Min(1.0, read / (double)(length > 0 ? length : 50_000_000));
                    progress.Report(35 + (55.0 * ratio));
                }

                if (line.StartsWith("#EXTINF", StringComparison.Ordinal))
                {
                    var nm = TvgNameRegex.Match(line);
                    var gm = GroupTitleRegex.Match(line);
                    pendingGroup = gm.Success ? gm.Groups[1].Value.Trim() : null;
                    var lm = LogoRegex.Match(line);
                    pendingLogo = lm.Success && lm.Groups[1].Value.Length > 0 ? lm.Groups[1].Value : null;
                    pendingName = nm.Success && nm.Groups[1].Value.Length > 0
                        ? nm.Groups[1].Value
                        : (line.LastIndexOf(',') is var c and >= 0 ? line[(c + 1)..] : null);
                    continue;
                }

                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }

                var title = pendingName;
                var group = pendingGroup;
                var logo = pendingLogo;
                pendingName = null;
                pendingGroup = null;
                pendingLogo = null;

                if (title == null || group == null
                    || !line.Contains("/series/", StringComparison.Ordinal)
                    || !selectedNames.Contains(group))
                {
                    continue;
                }

                var m = EpisodeRegex.Match(title.Trim());
                if (!m.Success)
                {
                    continue;
                }

                var seriesName = m.Groups[1].Value.Trim();
                var season = int.Parse(m.Groups[2].Value);
                var number = int.Parse(m.Groups[3].Value);

                var um = SeriesUrlRegex.Match(line.Trim());
                if (um.Success && seenEpisodes.Add(group + "|" + seriesName + "|" + season + "|" + number))
                {
                    if (!catalog.TryGetValue(group, out var bucket))
                    {
                        catalog[group] = bucket = new Dictionary<string, CatalogSeries>(StringComparer.OrdinalIgnoreCase);
                    }

                    if (!bucket.TryGetValue(seriesName, out var si))
                    {
                        meta.TryGetValue(seriesName, out var sm);
                        bucket[seriesName] = si = new CatalogSeries
                        {
                            Name = Naming.Build(SeriesDisplayName(seriesName, fixes, cfg, ref sm.Tmdb).Name, sm.Year, null, cfg.StripPrefixes).Base,
                            Cover = sm.Cover ?? logo,
                            Plot = sm.Plot,
                            Info = sm.Info,
                            Year = ParseYear(sm.Year),
                            Rating = ParseRating(sm.Rating),
                            Tmdb = sm.Tmdb,
                            Id = numbers.TryGetValue(seriesName, out var sid) ? sid : null,
                            Added = changed.TryGetValue(seriesName, out var at) ? at : null
                        };
                    }

                    si.Episodes.Add(new EpisodeItem
                    {
                        S = season,
                        E = number,
                        Id = um.Groups[1].Value,
                        Ext = um.Groups[2].Value.ToLowerInvariant(),
                        Added = run.Dates?.Of(um.Groups[1].Value, si.Added)
                    });
                }

                if (!folders.TryGetValue(seriesName, out var f))
                {
                    meta.TryGetValue(seriesName, out var info);
                    var (display, imdb) = SeriesDisplayName(seriesName, fixes, cfg, ref info.Tmdb);

                    // Denetlenmis karar: emin olunan kimlik ya da (null) kimlik yok.
                    var strict = matches.TryGetValue(seriesName, out var matched);
                    if (strict)
                    {
                        info.Tmdb = matched;
                    }

                    var (baseName, folder) = Naming.Build(display, info.Year, info.Tmdb, cfg.StripPrefixes, imdb);
                    var dir = Path.Combine(cfg.SeriesPath, folder);
                    var claimed = false;
                    var displayTitle = Naming.Build(display, null, null, cfg.StripPrefixes).Base;

                    // Latin disi adli dizi: TMDb'deki Turkce/Ingilizce adla adlandirilir (yoksa Jellyfin'in buldugu adla).
                    if (cfg.PreferLatinTitles && Naming.HasNonLatin(baseName)
                        && await LatinNameAsync("series:" + seriesName, true, displayTitle, info.Year, info.Tmdb, dir, run, ct, strict).ConfigureAwait(false) is { } latin)
                    {
                        var latinTmdb = strict ? info.Tmdb : latin.Tmdb;
                        var (latinBase, latinFolder) = Naming.Build(latin.Title, info.Year, latinTmdb, false);
                        var latinDir = Path.Combine(cfg.SeriesPath, latinFolder);
                        if (!Naming.HasNonLatin(latinBase) && run.Claim(latinDir))
                        {
                            (baseName, dir, claimed) = (latinBase, latinDir, true);
                            displayTitle = latin.Title;
                            run.DisplayNames[latinDir] = latin.Title;
                            if (catalog.TryGetValue(group, out var lb) && lb.TryGetValue(seriesName, out var ls))
                            {
                                ls.Name = Naming.Build(latin.Title, info.Year, null, false).Base;
                                ls.Tmdb = strict ? latinTmdb : latin.Tmdb ?? ls.Tmdb;
                            }
                        }
                    }

                    claimed = claimed || run.Claim(dir);
                    if (claimed)
                    {
                        run.Series++;

                        if (strict)
                        {
                            if (catalog.TryGetValue(group, out var mb) && mb.TryGetValue(seriesName, out var ms))
                            {
                                ms.Tmdb = info.Tmdb;
                            }

                            // TMDb'de emin olunan eslesme yok: Jellyfin'in kendi aramasi da kapatilir (yanlis diziye baglanmasin).
                            if (info.Tmdb == null && imdb == null)
                            {
                                WriteLockedNfo(Path.Combine(dir, NfoName), true, displayTitle, info.Year, info.Rating, info.Cover, info.Info ?? new ProviderInfo { Plot = info.Plot }, run);
                            }
                        }
                    }
                    else
                    {
                        run.SkippedExisting++;
                    }

                    f = (baseName, dir, claimed);
                    folders[seriesName] = f;
                }

                if (!f.Claimed)
                {
                    continue;
                }

                if (catalog.TryGetValue(group, out var cb) && cb.TryGetValue(seriesName, out var cs) && cs.Dir == null)
                {
                    cs.Dir = f.Dir;
                    cs.Base = f.Base;
                }

                var file = Path.Combine(f.Dir, $"Season {season:00}", $"{f.Base} S{season:00}E{number:00}.strm");
                if (!run.Desired.Add(file))
                {
                    continue; // ayni bolum iki kez listelenmis
                }

                if (WriteIfChanged(file, _links!.FromM3u(line.Trim())))
                {
                    run.Written++;
                }

                run.Episodes++;
            }

            catalogOk = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            run.Fail("Bolum listesi (M3U) alinamadi ya da yarim kaldi: " + ex.Message);
            _logger.LogWarning("Xtream STRM: bolum listesi (M3U) okunamadi: {Error}", ex.Message);
        }

        // Yarim kalan listeyle katalog yenilenmez (kutu bosalmasin).
        if (catalogOk)
        {
            var result = new SeriesCatalog();
            foreach (var name in categoryOrder.Concat(catalog.Keys.Except(categoryOrder, StringComparer.OrdinalIgnoreCase)))
            {
                if (catalog.TryGetValue(name, out var bucket) && bucket.Count > 0)
                {
                    result.Categories.Add(new SeriesCategory
                    {
                        Name = name,
                        Series = bucket.Values.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList()
                    });
                }
            }

            SettleEpisodeDates(result, CatalogStore.Load<SeriesCatalog>(Plugin.Instance!.SeriesCatalogPath));
            CatalogStore.Save(Plugin.Instance!.SeriesCatalogPath, result);
        }
    }

    /// <summary>
    /// Bolum tarihlerinin son hali. Saglayici bolumu yeniden yukleyince numarasi degisir; daha once bilinen bolum
    /// yeni sayilmasin diye eski tarih korunur. Tarih hesaplanamayan saglayicida dizinin degisme ani, onceki
    /// katalogda olmayan bolumlere (dizi yeniyse son bolume) yazilir.
    /// </summary>
    private static void SettleEpisodeDates(SeriesCatalog catalog, SeriesCatalog previous)
    {
        static string Key(CatalogSeries s, EpisodeItem e) => s.Name + "|" + e.S + "|" + e.E;
        var known = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in previous.Categories.SelectMany(c => c.Series))
        {
            names.Add(s.Name);
            foreach (var e in s.Episodes)
            {
                known[Key(s, e)] = known.TryGetValue(Key(s, e), out var first) && !(e.Added < first) ? first ?? e.Added : e.Added;
            }
        }

        foreach (var s in catalog.Categories.SelectMany(c => c.Series).Where(s => s.Episodes.Count > 0))
        {
            var last = s.Episodes.MaxBy(e => (e.S, e.E));
            foreach (var e in s.Episodes)
            {
                var old = known.TryGetValue(Key(s, e), out var first);
                if (first != null && (e.Added == null || first < e.Added))
                {
                    e.Added = first;
                }
                else if (e.Added == null && (names.Contains(s.Name) ? !old : e == last))
                {
                    e.Added = s.Added;
                }
            }
        }
    }

    private void RemoveOrphans(Manifest manifest, RunState run)
    {
        foreach (var file in manifest.Files)
        {
            if (run.Desired.Contains(file))
            {
                continue;
            }

            // Eklentinin yazdigi kilitli tvshow.nfo (dizi artik eslesiyor ya da kaldirildi); Jellyfin ya da kullanici
            // dosyayi degistirdiyse (isaret yoksa) dokunulmaz.
            if (file.EndsWith(".nfo", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (File.Exists(file) && File.ReadAllText(file).Contains(NfoMarker, StringComparison.Ordinal))
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Xtream STRM: {File} silinemedi: {Error}", file, ex.Message);
                }

                continue;
            }

            if (!file.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                    run.Deleted++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Xtream STRM: {File} silinemedi: {Error}", file, ex.Message);
            }
        }

        // Eklentinin actigi ve artik kullanilmayan klasorler: icinde yalnizca
        // metadata (nfo/resim/altyazi) kaldiysa silinir, baska dosya varsa dokunulmaz.
        foreach (var dir in manifest.Dirs)
        {
            if (run.Claimed.Contains(dir))
            {
                continue;
            }

            try
            {
                if (!Directory.Exists(dir))
                {
                    continue;
                }

                var leftovers = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList();
                var onlyMetadata = leftovers.All(f =>
                    MetadataExtensions.Contains(Path.GetExtension(f)) && !f.EndsWith(".strm", StringComparison.OrdinalIgnoreCase));
                if (onlyMetadata)
                {
                    Directory.Delete(dir, true);
                }
                else
                {
                    run.KeptDirs.Add(dir);
                }
            }
            catch (Exception ex)
            {
                run.KeptDirs.Add(dir);
                _logger.LogWarning("Xtream STRM: {Dir} klasoru silinemedi: {Error}", dir, ex.Message);
            }
        }
    }

    private static void SaveSnapshot(RunState run, string message)
    {
        var old = run.Manifest;
        var files = new HashSet<string>(run.Desired, StringComparer.Ordinal);
        files.UnionWith(old.Files);
        var dirs = new HashSet<string>(run.Claimed, StringComparer.Ordinal);
        dirs.UnionWith(old.Dirs);

        var seriesFiles = new Dictionary<string, List<string>>(old.SeriesFiles);
        foreach (var kv in run.NewSeriesFiles)
        {
            seriesFiles[kv.Key] = kv.Value;
        }

        var stamps = new Dictionary<string, string>(old.SeriesStamp);
        foreach (var kv in run.NewSeriesStamp)
        {
            stamps[kv.Key] = kv.Value;
        }

        var latin = new Dictionary<string, string>(old.LatinTitles, StringComparer.Ordinal);
        foreach (var kv in run.LatinTitles)
        {
            latin[kv.Key] = kv.Value;
        }

        var fixedTitles = new Dictionary<string, string>(old.FixedTitles, StringComparer.Ordinal);
        foreach (var kv in run.FixedTitles)
        {
            fixedTitles[kv.Key] = kv.Value;
        }

        var tmdbTitles = new Dictionary<string, string>(old.TmdbTitles, StringComparer.Ordinal);
        foreach (var kv in run.TmdbTitles)
        {
            tmdbTitles[kv.Key] = kv.Value;
        }

        var seriesMatches = new Dictionary<string, string>(old.SeriesMatches, StringComparer.Ordinal);
        foreach (var kv in run.SeriesMatches)
        {
            seriesMatches[kv.Key] = kv.Value;
        }

        var displayNames = new Dictionary<string, string>(old.DisplayNames, StringComparer.Ordinal);
        foreach (var kv in run.DisplayNames)
        {
            displayNames[kv.Key] = kv.Value;
        }

        new Manifest
        {
            Files = files.ToList(),
            LatinTitles = latin,
            FixedTitles = fixedTitles,
            TmdbTitles = tmdbTitles,
            SeriesMatches = seriesMatches,
            DisplayNames = displayNames,
            Dirs = dirs.ToList(),
            SeriesFiles = seriesFiles,
            SeriesStamp = stamps,
            LastRun = DateTime.UtcNow,
            LastMessage = message
        }.Save(Plugin.Instance!.ManifestPath);
    }

    private static void SaveManifest(Plugin plugin, Manifest manifest, RunState run, bool complete, bool cleaned, string message)
    {
        var files = new HashSet<string>(run.Desired, StringComparer.Ordinal);
        var dirs = new HashSet<string>(run.Claimed, StringComparer.Ordinal);
        dirs.UnionWith(run.KeptDirs);

        if (!cleaned)
        {
            // Temizlik yapilmadiysa eski kayitlar korunur.
            files.UnionWith(manifest.Files);
            dirs.UnionWith(manifest.Dirs);
            foreach (var kv in manifest.SeriesFiles)
            {
                run.NewSeriesFiles.TryAdd(kv.Key, kv.Value);
            }
        }

        manifest.Files = files.ToList();
        manifest.Dirs = dirs.ToList();
        manifest.SeriesFiles = run.NewSeriesFiles;
        manifest.SeriesStamp = run.NewSeriesStamp;
        foreach (var kv in run.LatinTitles)
        {
            manifest.LatinTitles[kv.Key] = kv.Value;
        }

        foreach (var kv in run.FixedTitles)
        {
            manifest.FixedTitles[kv.Key] = kv.Value;
        }

        foreach (var kv in run.TmdbTitles)
        {
            manifest.TmdbTitles[kv.Key] = kv.Value;
        }

        foreach (var kv in run.SeriesMatches)
        {
            manifest.SeriesMatches[kv.Key] = kv.Value;
        }

        if (cleaned)
        {
            // Yalnizca bu turda yazilan dosya/klasorlerin adlari tutulur.
            manifest.DisplayNames = new Dictionary<string, string>(run.DisplayNames, StringComparer.Ordinal);
        }
        else
        {
            foreach (var kv in run.DisplayNames)
            {
                manifest.DisplayNames[kv.Key] = kv.Value;
            }
        }

        manifest.LastRun = DateTime.UtcNow;
        manifest.LastMessage = message;
        manifest.Save(plugin.ManifestPath);
    }

    private static long? ParseUnix(string? value) =>
        long.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

    private static bool WriteIfChanged(string file, string content)
    {
        if (File.Exists(file) && File.ReadAllText(file).Trim() == content)
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return true;
    }

    private static string CleanExt(string? ext, string fallback)
    {
        ext = ext?.Trim().TrimStart('.').ToLowerInvariant();
        return !string.IsNullOrEmpty(ext) && ext.Length <= 5 && ext.All(char.IsLetterOrDigit) ? ext : fallback;
    }

    private static int? ParseInt(string? s) => int.TryParse(s, out var n) && n >= 0 ? n : null;

    private sealed record SeriesItem(string Id, string Name, string? Year, string? Tmdb, string Stamp);

    private sealed class RunState
    {
        /// <summary>Yayin numarasi -> eklenme tarihi (film listesinden); bilinmiyorsa bos.</summary>
        public StreamDates? Dates { get; set; }

        private readonly HashSet<string> _ownedDirs;

        public RunState(Manifest manifest)
        {
            Manifest = manifest;
            _ownedDirs = new HashSet<string>(manifest.Dirs, StringComparer.Ordinal);
        }

        public object Gate { get; } = new();

        public Manifest Manifest { get; }

        public HashSet<string> Desired { get; } = new(StringComparer.Ordinal);


        public HashSet<string> Claimed { get; } = new(StringComparer.Ordinal);

        public HashSet<string> KeptDirs { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, List<string>> NewSeriesFiles { get; } = new();

        public Dictionary<string, string> NewSeriesStamp { get; } = new();

        public Dictionary<string, string> LatinTitles { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> FixedTitles { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> TmdbTitles { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> DisplayNames { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> SeriesMatches { get; } = new(StringComparer.Ordinal);

        public int MatchChecks { get; set; }

        public int MatchUnmatched { get; set; }

        public int MatchRejected { get; set; }

        public int GluedLookups { get; set; }

        /// <summary>Kunyesi saglayicidan istenecek filmler ve (TMDb'de karsiligi olmayanlarda) kunye gelince nfo'yu yazan is.</summary>
        public List<(string Id, Action<ProviderInfo?>? Write)> InfoWanted { get; } = new();

        public int Movies { get; set; }

        public int Series { get; set; }

        public int Episodes { get; set; }

        public int Written { get; set; }

        public int Deleted { get; set; }

        public int SkippedExisting { get; set; }

        public int FailedSeries { get; set; }

        public int FailedCategories { get; set; }

        public List<string> Errors { get; } = new();

        /// <summary>Bir asama tamamlanamadi: bu turda temizlik yapilmaz.</summary>
        public void Fail(string message)
        {
            FailedCategories++;
            Errors.Add(message);
        }

        /// <summary>
        /// Klasoru eklenti adina sahiplenir. Klasor zaten varsa ve eklenti acmadiysa
        /// (kullanicinin kendi filmi/dizisi) false doner ve icine yazilmaz.
        /// </summary>
        public bool Claim(string dir)
        {
            if (Claimed.Contains(dir))
            {
                return true;
            }

            if (Directory.Exists(dir) && !_ownedDirs.Contains(dir))
            {
                return false;
            }

            Claimed.Add(dir);
            return true;
        }
    }
}
