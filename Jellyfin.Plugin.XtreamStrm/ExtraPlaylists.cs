using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.XtreamStrm.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Ek M3U listeleri (Xtream olmayan, ornegin ucretsiz kanallar): secilen gruplarin kanallari tek tek
/// denenir, acilanlar extra.m3u'ya Xtream kanallarinin arkasina (5001'den) yazilir ve ikinci bir M3U
/// tuner'i olarak Jellyfin'e kaydedilir. Bu kanallara eklentinin Xtream kurallari (izleme siniri, yedek
/// hesap, dogrudan oynatma) uygulanmaz; Jellyfin kendisi oynatir.
/// </summary>
public static partial class ExtraPlaylists
{
    public const string TunerId = "7b1f6c3e52a44d0e9a653c8e0f4d2b73";

    /// <summary>Sunucuyu (8 GB) ve rehberi yormamak icin ek kanal siniri.</summary>
    private const int MaxChannels = 2000;

    private const long MaxListBytes = 30L * 1024 * 1024;

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static string? _tunerHash;

    public sealed record Entry(string Group, string Name, string? TvgId, string? Logo, string Url);

    public sealed record Group(string Name, int Count);

    public sealed record Result(int Channels, bool Changed, List<string> Lines);

    [GeneratedRegex(@"([A-Za-z0-9_-]+)=""([^""]*)""")]
    private static partial Regex Attribute();

    /// <summary>Free-TV'nin isaretleri (Ⓖ cografi kisit, Ⓢ ...): addan atilir.</summary>
    [GeneratedRegex(@"[\u24B6-\u24E9]")]
    private static partial Regex Circled();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>iptv-org etiketleri: "(1080p)", "[Geo-blocked]", "[Not 24/7]". Izleyene bilgi vermez, addan atilir.</summary>
    [GeneratedRegex(@"\(\d{3,4}[pi]\)|\[[^\]]*\]")]
    private static partial Regex Tags();

    /// <summary>Rakamla baslayan ad ("24 TV", "360").</summary>
    [GeneratedRegex(@"^(\d+(?:[.,]\d+)?) ")]
    private static partial Regex LeadingNumber();

    private static string Clean(string s) => Spaces().Replace(Circled().Replace(s, " "), " ").Trim();

    /// <summary>M3U metninden kanallar (#EXTINF + adres; yalnizca http/https).</summary>
    public static List<Entry> Parse(string text)
    {
        var list = new List<Entry>();
        string? info = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
            {
                info = line;
                continue;
            }

            if (line.Length == 0 || line.StartsWith('#') || info == null)
            {
                continue;
            }

            var current = info;
            info = null;
            if (!Uri.TryCreate(line, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in Attribute().Matches(current))
            {
                attrs.TryAdd(m.Groups[1].Value, m.Groups[2].Value);
            }

            // Ad: tirnak disindaki son virgulden sonrasi.
            var comma = -1;
            var quoted = false;
            for (var i = 0; i < current.Length; i++)
            {
                if (current[i] == '"')
                {
                    quoted = !quoted;
                }
                else if (current[i] == ',' && !quoted)
                {
                    comma = i;
                }
            }

            var name = Clean(Tags().Replace(comma >= 0 ? current[(comma + 1)..] : string.Empty, " "));
            if (name.Length == 0)
            {
                name = Clean(Tags().Replace(attrs.GetValueOrDefault("tvg-name") ?? string.Empty, " "));
            }

            if (name.Length == 0)
            {
                continue;
            }

            var group = Clean(attrs.GetValueOrDefault("group-title") ?? string.Empty);
            list.Add(new Entry(
                group.Length == 0 ? "Diğer" : group,
                name,
                Empty(attrs.GetValueOrDefault("tvg-id")),
                Empty(attrs.GetValueOrDefault("tvg-logo")),
                line));
        }

        return list;

        static string? Empty(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }

    /// <summary>Listeyi indirir (yalnizca http/https, en cok 30 MB, 60 sn).</summary>
    public static async Task<string> FetchAsync(IHttpClientFactory factory, string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("adres http ya da https ile başlamalı");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        var http = factory.CreateClient();
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("User-Agent", XtreamClient.UserAgent);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException("sunucu " + ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture) + " döndürdü");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cts.Token).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxListBytes)
            {
                throw new InvalidOperationException("liste çok büyük (30 MB'tan fazla)");
            }
        }

        var text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimStart('\uFEFF');
        if (!text.Contains("#EXTINF", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("M3U listesi değil");
        }

        return text;
    }

    /// <summary>Listedeki gruplar (listedeki sirayla) ve kanal sayilari.</summary>
    public static async Task<List<Group>> GroupsAsync(IHttpClientFactory factory, string url, CancellationToken ct)
    {
        var entries = Parse(await FetchAsync(factory, url, ct).ConfigureAwait(false));
        return entries.GroupBy(e => e.Group, StringComparer.Ordinal).Select(g => new Group(g.Key, g.Count())).ToList();
    }

    /// <summary>Kanal ek tuner'dan mi (Xtream degil). Jellyfin kanal kimligi: on ek + MD5(tuner adresi) + MD5(kanal adresi).</summary>
    public static bool IsExtra(BaseItem? item)
    {
        var ext = item?.ExternalId;
        if (item is not LiveTvChannel || ext == null || ext.Length < 64 || Plugin.Instance is not { } plugin)
        {
            return false;
        }

        _tunerHash ??= LiveBackupSource.Hash(plugin.ExtraM3uPath);
        return string.Equals(ext.Substring(ext.Length - 64, 32), _tunerHash, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Listeleri alir, secilen gruplarin kanallarini dener, acilanlari yazar ve tuner'i kaydeder. Liste alinamazsa
    /// onceki alinan hali kullanilir; hicbir kanal acilmazsa (ag sorunu olabilir) onceki dosya korunur.
    /// </summary>
    public static async Task<Result> RunAsync(IHttpClientFactory factory, IConfigurationManager config, ILibraryManager libraryManager, string? probePath, PluginConfiguration cfg, Plugin plugin, ILogger logger, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RunLockedAsync(factory, config, libraryManager, probePath, cfg, plugin, logger, ct).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<Result> RunLockedAsync(IHttpClientFactory factory, IConfigurationManager config, ILibraryManager libraryManager, string? probePath, PluginConfiguration cfg, Plugin plugin, ILogger logger, CancellationToken ct)
    {
        var lines = new List<string>();
        var all = cfg.ExtraM3us ?? Array.Empty<ExtraM3u>();
        var state = CatalogStore.Load<Dictionary<string, List<Entry>>>(plugin.ExtraStatePath);
        var newState = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);
        var selected = new List<(string List, Entry Entry)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unnamed = new HashSet<string>(StringComparer.Ordinal);

        for (var n = 0; n < all.Length; n++)
        {
            var l = all[n];
            if (l == null || !l.Enabled || string.IsNullOrWhiteSpace(l.Url))
            {
                continue;
            }

            var name = string.IsNullOrWhiteSpace(l.Name) ? "M3U " + (n + 1).ToString(CultureInfo.InvariantCulture) : l.Name.Trim();
            if (string.IsNullOrWhiteSpace(l.Name))
            {
                unnamed.Add(name);
            }

            var groups = new HashSet<string>(l.Groups ?? Array.Empty<string>(), StringComparer.Ordinal);
            if (groups.Count == 0)
            {
                lines.Add($"{name}: grup seçilmedi, kanal eklenmedi.");
                continue;
            }

            var url = l.Url.Trim();
            List<Entry> entries;
            try
            {
                entries = Parse(await FetchAsync(factory, url, ct).ConfigureAwait(false));
                if (entries.Count == 0)
                {
                    throw new InvalidOperationException("listede kanal yok");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var why = ex is OperationCanceledException ? "zaman aşımı" : ex.Message;
                if (!state.TryGetValue(url, out var old))
                {
                    lines.Add($"{name}: liste alınamadı ({why}).");
                    continue;
                }

                entries = old;
                lines.Add($"{name}: liste alınamadı ({why}); önceki liste kullanılıyor.");
            }

            newState[url] = entries;
            foreach (var e in entries)
            {
                if (groups.Contains(e.Group) && seen.Add(e.Url))
                {
                    selected.Add((name, e));
                }
            }
        }

        if (selected.Count > MaxChannels)
        {
            lines.Add($"Seçilen {selected.Count} kanaldan ilk {MaxChannels} tanesi alındı (sunucuyu yormamak için sınır).");
            selected = selected.Take(MaxChannels).ToList();
        }

        // Her kanal denenir (8'i ayni anda, en cok 5 dk). Denenemeyen (sure doldu) kanal eklenir.
        var opens = new bool?[selected.Count];
        if (selected.Count > 0)
        {
            var http = factory.CreateClient();
            http.Timeout = Timeout.InfiniteTimeSpan;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, selected.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = budget.Token },
                    async (i, t) => opens[i] = await OpensAsync(http, probePath, selected[i].Entry.Url, t).ConfigureAwait(false)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lines.Add("Kanalları denemek 5 dakikayı aştı; denenemeyenler eklendi.");
            }
        }

        var kept = selected.Where((s, i) => opens[i] != false).ToList();
        foreach (var byList in selected.Select((s, i) => (s, i)).GroupBy(x => x.s.List))
        {
            foreach (var byGroup in byList.GroupBy(x => x.s.Entry.Group))
            {
                var failed = byGroup.Where(x => opens[x.i] == false).Select(x => x.s.Entry.Name).ToList();
                var total = byGroup.Count();
                var text = $"{byList.Key} · {byGroup.Key}: {total} kanal, {total - failed.Count} açılıyor";
                if (failed.Count > 0)
                {
                    text += $", {failed.Count} açılmadı ({string.Join(", ", failed.Take(8))}{(failed.Count > 8 ? ", …" : string.Empty)})";
                }

                lines.Add(text + ".");
            }
        }

        // Hicbiri acilmadiysa sunucunun internet baglantisi sorunlu olabilir: onceki liste silinmez.
        if (selected.Count > 0 && kept.Count == 0 && File.Exists(plugin.ExtraM3uPath))
        {
            lines.Add("Hiçbir kanal açılmadı (internet bağlantısı sorunu olabilir); önceki kanallar korunuyor.");
            logger.LogWarning("Xtream STRM: ek M3U kanallarinin hicbiri acilmadi, onceki liste korunuyor.");
            return new Result(0, false, lines);
        }

        CatalogStore.Save(plugin.ExtraStatePath, newState);

        var changed = false;
        if (kept.Count == 0)
        {
            changed |= UpdateTuner(config, null, logger);
            changed |= Delete(plugin.ExtraM3uPath) | Delete(plugin.ExtraCategoriesPath);
            changed |= RemoveStale(libraryManager, plugin, new HashSet<string>(), logger) > 0;
            return new Result(0, changed, lines);
        }

        // Numaralar Xtream kanallarinin arkasindan (en az 5001), her grup kendi yuzluk blogunda.
        var xtreamLast = 0;
        foreach (var c in CatalogStore.Load<List<LiveTvSync.LiveCategory>>(plugin.LiveCategoriesPath))
        {
            xtreamLast = Math.Max(xtreamLast, c.Last);
        }

        var next = Math.Max(5001, ((xtreamLast / 1000) + 1) * 1000 + 1);
        // Kategori adi listenin adi (kullanici secti, 02.01.2027; ad degisince kategori de degisir). Listeden birden
        // cok grup seciliyse "Liste · Grup"; ad bos birakildiysa grubun adi.
        var groupCount = kept.GroupBy(k => k.List).ToDictionary(g => g.Key, g => g.Select(k => k.Entry.Group).Distinct().Count(), StringComparer.Ordinal);
        var sb = new StringBuilder("#EXTM3U\n");
        var categories = new List<LiveTvSync.LiveCategory>();
        var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var block in kept.GroupBy(k => (k.List, k.Entry.Group)))
        {
            var title = unnamed.Contains(block.Key.List) ? block.Key.Group
                : groupCount[block.Key.List] > 1 ? $"{block.Key.List} · {block.Key.Group}"
                : block.Key.List;
            var first = next;
            var number = first;
            foreach (var (_, e) in block)
            {
                sb.Append("#EXTINF:-1 tvg-chno=\"").Append(number.ToString(CultureInfo.InvariantCulture)).Append('"');
                if (e.TvgId != null)
                {
                    sb.Append(" tvg-id=\"").Append(Attr(e.TvgId)).Append('"');
                }

                sb.Append(" tvg-name=\"").Append(Attr(e.Name)).Append('"');
                if (e.Logo != null)
                {
                    sb.Append(" tvg-logo=\"").Append(Attr(e.Logo)).Append('"');
                }

                // Jellyfin'in M3U okuyucusu "24 TV" gibi rakamla baslayan addan rakami kanal numarasi sayip atar
                // (canlida "24 TV" -> "TV", "360" kanali -> "(1080p)"); rakamdan sonraki bosluk bolunmez bosluk olur.
                sb.Append(" group-title=\"").Append(Attr(title)).Append("\",").Append(LeadingNumber().Replace(e.Name, "$1\u00A0")).Append('\n');
                sb.Append(e.Url).Append('\n');
                current.Add(LiveBackupSource.Hash(e.Url));
                number++;
            }

            categories.Add(new LiveTvSync.LiveCategory(title, first, number - 1));
            next = ((number - 1) / 100 + 1) * 100 + 1;
        }

        changed |= WriteIfChanged(plugin.ExtraM3uPath, sb.ToString());
        changed |= WriteIfChanged(plugin.ExtraCategoriesPath, JsonSerializer.Serialize(categories));
        changed |= UpdateTuner(config, plugin.ExtraM3uPath, logger);
        changed |= RemoveStale(libraryManager, plugin, current, logger) > 0;
        logger.LogInformation("Xtream STRM: ek M3U listeleri: {Count} kanal ({Selected} secili).", kept.Count, selected.Count);
        return new Result(kept.Count, changed, lines);

        static string Attr(string v) => v.Replace('"', '\'').Replace('\n', ' ').Replace('\r', ' ');
    }

    /// <summary>
    /// Kanal aciliyor mu: yanit 2xx; HLS listesinde ilk alt liste de 2xx ve M3U olmali (cografi kisitli ya da kapanmis
    /// kanallar genellikle burada 403/404 verir). Gecerse Jellyfin'in kendi ffprobe'u da kanali acabilmeli
    /// (<see cref="ProbeAsync"/>); ana listede yalnizca ilk alt liste denenir (ana listede ffprobe butun kaliteleri
    /// acar: TRT 1'de 27 sn, ilk alt listeyle 5 sn). Herhangi bir adimda gecici hata icin 3 sn sonra bir kez daha
    /// denenir (canlida tek denemede acilan TRT Avaz ve ATV de elenmisti, 02.01.2027).
    /// </summary>
    private static async Task<bool> OpensAsync(HttpClient http, string? probePath, string url, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }

            var target = await OnceAsync(http, new Uri(url), 0, ct).ConfigureAwait(false);
            if (target != null && (string.IsNullOrEmpty(probePath) || await ProbeAsync(probePath, target.AbsoluteUri, ct).ConfigureAwait(false)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Jellyfin'in ffprobe'u kanali acabiliyor mu (ses ya da goruntu akisi buluyor mu). HTTP denemesi yetmez: parcalari
    /// .m4v ya da baska uzantili HLS yayinlarini (fMP4) tarayici acar ama Jellyfin'in ffmpeg'i uzanti denetimiyle reddeder
    /// ("not in allowed_segment_extensions", "mismatches allowed extensions"); kanal TV'de ve tarayicida "Oynatma
    /// hatasi" verir (02.01.2027, iptv-org Turkiye listesi: BabyTV, BBC Earth, Discovery, National Geographic).
    /// ffprobe calistirilamazsa yalnizca HTTP denemesine guvenilir.
    /// </summary>
    private static async Task<bool> ProbeAsync(string probePath, string url, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(probePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-v", "error", "-user_agent", XtreamClient.UserAgent, "-rw_timeout", "10000000", "-probesize", "2000000", "-analyzeduration", "2000000", "-show_entries", "stream=codec_type", "-of", "csv=p=0", url })
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start())
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return true;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var output = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var errors = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var text = await output.ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            return proc.ExitCode == 0
                && (text.Contains("video", StringComparison.Ordinal) || text.Contains("audio", StringComparison.Ordinal));
        }
        catch (OperationCanceledException)
        {
            try
            {
                proc.Kill(true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // zaten kapandi
            }

            if (ct.IsCancellationRequested)
            {
                throw;
            }

            return false;
        }
    }

    /// <summary>Tek HTTP denemesi. Acilirsa oynatilacak adres (ana listede ilk alt liste), acilmazsa null.</summary>
    private static async Task<Uri?> OnceAsync(HttpClient http, Uri uri, int depth, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", XtreamClient.UserAgent);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var type = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            var playlist = type.Contains("mpegurl", StringComparison.OrdinalIgnoreCase)
                || uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                || uri.AbsolutePath.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase);
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            var head = new byte[playlist ? 262144 : 188];
            var total = 0;
            int read;
            while (total < head.Length && (read = await stream.ReadAsync(head.AsMemory(total), cts.Token).ConfigureAwait(false)) > 0)
            {
                total += read;
            }

            if (total == 0)
            {
                return null;
            }

            var text = Encoding.UTF8.GetString(head, 0, total);
            if (!playlist && !text.StartsWith("#EXTM3U", StringComparison.Ordinal))
            {
                return uri;
            }

            if (!text.TrimStart('\uFEFF').StartsWith("#EXTM3U", StringComparison.Ordinal))
            {
                return null;
            }

            // Ana liste: ilk alt liste de denenir (bir kademe).
            if (depth == 0 && text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                var baseUri = resp.RequestMessage?.RequestUri ?? uri;
                var child = text.Split('\n').Select(l => l.Trim()).SkipWhile(l => !l.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal)).Skip(1)
                    .FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
                return child != null && Uri.TryCreate(baseUri, child, out var next) ? await OnceAsync(http, next, 1, ct).ConfigureAwait(false) : null;
            }

            return uri;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or UriFormatException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>Ek M3U tuner'ini ekler, gunceller ya da kaldirir (Xtream tuner'ina dokunmaz).</summary>
    private static bool UpdateTuner(IConfigurationManager config, string? path, ILogger logger)
    {
        if (config.GetConfiguration("livetv") is not LiveTvOptions options)
        {
            logger.LogWarning("Xtream STRM: Canli TV ayarlari okunamadi, ek M3U tuner'i kaydedilemedi.");
            return false;
        }

        var hosts = (options.TunerHosts ?? Array.Empty<TunerHostInfo>()).ToList();
        var host = hosts.FirstOrDefault(h => h.Id == TunerId);
        if (path == null)
        {
            if (host == null)
            {
                return false;
            }

            hosts.Remove(host);
        }
        else if (host == null)
        {
            hosts.Add(new TunerHostInfo
            {
                Id = TunerId,
                Type = "m3u",
                Url = path,
                FriendlyName = "Ek M3U listeleri",
                UserAgent = XtreamClient.UserAgent,
                TunerCount = 0,
                ImportFavoritesOnly = false,
                AllowHWTranscoding = true,
                AllowStreamSharing = true,
                EnableStreamLooping = false
            });
        }
        else if (host.Url != path)
        {
            host.Url = path;
        }
        else
        {
            return false;
        }

        options.TunerHosts = hosts.ToArray();
        config.SaveConfiguration("livetv", options);
        return true;
    }

    /// <summary>Artik listede olmayan ek kanallarin veritabani kaydi silinir (yalnizca ek tuner'in kanallari).</summary>
    private static int RemoveStale(ILibraryManager libraryManager, Plugin plugin, HashSet<string> current, ILogger logger)
    {
        var tuner = LiveBackupSource.Hash(plugin.ExtraM3uPath);
        var stale = libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.LiveTvChannel } })
            .Where(i => i.ExternalId is { Length: >= 64 } e
                && string.Equals(e.Substring(e.Length - 64, 32), tuner, StringComparison.OrdinalIgnoreCase)
                && !current.Contains(e[^32..]))
            .ToList();
        var deleted = 0;
        foreach (var item in stale)
        {
            try
            {
                libraryManager.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false });
                deleted++;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Xtream STRM: eski ek kanal silinemedi ({Name}): {Error}", item.Name, ex.Message);
            }
        }

        if (deleted > 0)
        {
            logger.LogInformation("Xtream STRM: listede olmayan {Count} ek kanal kaldirildi.", deleted);
        }

        return deleted;
    }

    private static bool WriteIfChanged(string path, string content)
    {
        if (File.Exists(path) && File.ReadAllText(path) == content)
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return true;
    }

    private static bool Delete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch (IOException)
        {
        }

        return false;
    }
}
