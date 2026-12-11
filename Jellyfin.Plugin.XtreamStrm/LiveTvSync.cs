using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using Jellyfin.Plugin.XtreamStrm.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Xtream canli kanallarini bir M3U dosyasina yazar ve bu dosyayi Jellyfin Canli TV'ye
/// tuner olarak kaydeder. Yayin akisi (EPG) secili kanallara suzulup yerel dosyaya yazilir.
/// </summary>
public class LiveTvSync
{
    public const string TunerId = "7b1f6c3e52a44d0e9a653c8e0f4d2b71";
    private const string ListingsId = "7b1f6c3e52a44d0e9a653c8e0f4d2b72";

    private readonly IConfigurationManager _config;
    private readonly ILogger _logger;

    public LiveTvSync(IConfigurationManager config, ILogger logger)
    {
        _config = config;
        _logger = logger;
    }

    /// <returns>Kanal sayisi ve Jellyfin rehberinin yenilenmesi gerekip gerekmedigi.</returns>
    public async Task<(int Channels, bool Changed)> RunAsync(XtreamClient client, PluginConfiguration cfg, Plugin plugin, CancellationToken ct)
    {
        var m3uPath = plugin.LiveM3uPath;
        var epgPath = plugin.LiveEpgPath;

        if (!cfg.SyncLive || cfg.LiveCategoryIds.Length == 0)
        {
            var removed = UpdateLiveTvConfig(null, null, cfg);
            TryDelete(m3uPath);
            TryDelete(epgPath);
            TryDelete(plugin.LiveCategoriesPath);
            TryDelete(plugin.LiveFallbacksPath);
            return (0, removed);
        }

        // Kategoriler saglayicinin sirasiyla.
        var catOrder = new List<string>();
        var catNames = new Dictionary<string, string>();
        using (var cats = await client.GetAsync("get_live_categories", null, ct).ConfigureAwait(false))
        {
            if (cats.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in cats.RootElement.EnumerateArray())
                {
                    var id = XtreamClient.Str(el, "category_id");
                    if (id != null && !catNames.ContainsKey(id))
                    {
                        catOrder.Add(id);
                        catNames[id] = XtreamClient.Str(el, "category_name") ?? id;
                    }
                }
            }
        }

        // Tum kanallar TEK istekle alinir (kategori basina istek hiz sinirina takilir).
        var selectedCats = new HashSet<string>(cfg.LiveCategoryIds, StringComparer.Ordinal);
        var buckets = new Dictionary<string, List<LiveChannel>>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var others = new List<LiveFallbackChannel>();
        using (var doc = await client.GetAsync("get_live_streams", null, ct).ConfigureAwait(false))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("Kanal listesi beklenen bicimde degil.");
            }

            var index = 0;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                index++;
                var cat = XtreamClient.Str(el, "category_id");
                var id = XtreamClient.Str(el, "stream_id");
                var name = XtreamClient.Str(el, "name");
                if (cat != null && !selectedCats.Contains(cat) && id != null && name != null)
                {
                    others.Add(new LiveFallbackChannel(id, OneLine(name)));
                }

                if (cat == null || !selectedCats.Contains(cat) || id == null || name == null || !seen.Add(id))
                {
                    continue;
                }

                var order = double.TryParse(XtreamClient.Str(el, "num"), NumberStyles.Float, CultureInfo.InvariantCulture, out var num) ? num : index;
                if (!buckets.TryGetValue(cat, out var list))
                {
                    buckets[cat] = list = new List<LiveChannel>();
                    if (!catNames.ContainsKey(cat))
                    {
                        catOrder.Add(cat);
                        catNames[cat] = cat;
                    }
                }

                list.Add(new LiveChannel(id, name, XtreamClient.Str(el, "epg_channel_id"), XtreamClient.Str(el, "stream_icon"), order));
            }
        }

        // Her kategori kendi numara blogunu alir (1-31, 101-145, 201-234...): Jellyfin kategoriyi
        // saklamadigi icin kanal listesi ve rehber numaraya gore siralanir, kategoriler bir arada kalir.
        var ext = string.Equals(cfg.LiveFormat, "m3u8", StringComparison.OrdinalIgnoreCase) ? "m3u8" : "ts";
        var sb = new StringBuilder("#EXTM3U\n");
        var epgIds = new HashSet<string>(StringComparer.Ordinal);
        var groups = new List<LiveCategory>();
        var count = 0;
        var next = 1;
        foreach (var cat in catOrder)
        {
            if (!buckets.TryGetValue(cat, out var list) || list.Count == 0)
            {
                continue;
            }

            var group = catNames[cat];
            var first = next;
            var number = first;
            foreach (var ch in list.OrderBy(c => c.Order))
            {
                sb.Append("#EXTINF:-1 tvg-chno=\"").Append(number).Append('"');
                if (ch.EpgId != null)
                {
                    epgIds.Add(ch.EpgId);
                    sb.Append(" tvg-id=\"").Append(Attr(ch.EpgId)).Append('"');
                }

                sb.Append(" tvg-name=\"").Append(Attr(ch.Name)).Append('"');
                if (ch.Icon != null)
                {
                    sb.Append(" tvg-logo=\"").Append(Attr(ch.Icon)).Append('"');
                }

                sb.Append(" group-title=\"").Append(Attr(group)).Append('"');
                sb.Append(',').Append(OneLine(ch.Name)).Append('\n');
                sb.Append(client.LiveUrl(ch.Id, ext)).Append('\n');
                number++;
                count++;
            }

            groups.Add(new LiveCategory(OneLine(group), first, number - 1));
            next = ((number - 1) / 100 + 1) * 100 + 1;
        }

        WriteIfChanged(plugin.LiveCategoriesPath, JsonSerializer.Serialize(groups));

        // Secili kanallarin baska kategorilerdeki surumleri (TARIH TV UHD secili -> TARIH TV HD): kanal
        // saglayicida acilmazsa yedek olarak kullanilir. Yalnizca adi secili bir kanalla eslesenler saklanir.
        var keys = new HashSet<string>(
            buckets.Values.SelectMany(l => l).Select(c => LiveFallback.Parse(c.Name).Key).Where(k => k.Length > 0),
            StringComparer.Ordinal);
        var fallbacks = others
            .Where(o => !seen.Contains(o.Id) && keys.Contains(LiveFallback.Parse(o.Name).Key))
            .DistinctBy(o => o.Id)
            .ToList();
        WriteIfChanged(plugin.LiveFallbacksPath, JsonSerializer.Serialize(fallbacks));

        var changed = false;
        var content = sb.ToString();
        if (!File.Exists(m3uPath) || File.ReadAllText(m3uPath) != content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(m3uPath)!);
            File.WriteAllText(m3uPath, content, new UTF8Encoding(false));
            changed = true;
        }

        if (cfg.LiveUseEpg && epgIds.Count > 0)
        {
            try
            {
                var programmes = await BuildEpgAsync(client, epgIds, epgPath, ct).ConfigureAwait(false);
                _logger.LogInformation("Xtream STRM: yayin akisi guncellendi ({Count} program).", programmes);
                changed = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // EPG alinamazsa kanallar yine calisir; eski akis dosyasi korunur.
                _logger.LogWarning("Xtream STRM: yayin akisi (EPG) alinamadi: {Error}", ex.Message);
                TryDelete(epgPath + ".tmp");
            }
        }
        else
        {
            TryDelete(epgPath);
        }

        if (UpdateLiveTvConfig(m3uPath, File.Exists(epgPath) ? epgPath : null, cfg))
        {
            changed = true;
        }

        return (count, changed);
    }

    /// <summary>XMLTV'yi akis halinde okuyup yalnizca secili kanallari yerel dosyaya yazar.</summary>
    private static async Task<int> BuildEpgAsync(XtreamClient client, HashSet<string> ids, string epgPath, CancellationToken ct)
    {
        var tmp = epgPath + ".tmp";
        var programmes = 0;

        using (var resp = await client.OpenXmltvAsync(ct).ConfigureAwait(false))
        await using (var stream = new IdleTimeoutStream(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), IdleTimeoutStream.DefaultTimeout, "Yayin akisi (XMLTV)"))
        {
            await Task.Run(
                () =>
                {
                    var readerSettings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, IgnoreWhitespace = true, XmlResolver = null };
                    var writerSettings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false };
                    using var reader = XmlReader.Create(stream, readerSettings);
                    using var writer = XmlWriter.Create(tmp, writerSettings);

                    writer.WriteStartDocument();
                    writer.WriteStartElement("tv");
                    reader.MoveToContent();
                    reader.Read();

                    var n = 0;
                    while (!reader.EOF)
                    {
                        if ((++n & 1023) == 0)
                        {
                            ct.ThrowIfCancellationRequested();
                        }

                        if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1)
                        {
                            var isProgramme = reader.Name == "programme";
                            var key = isProgramme ? reader.GetAttribute("channel") : reader.Name == "channel" ? reader.GetAttribute("id") : null;
                            if (key != null && ids.Contains(key))
                            {
                                writer.WriteNode(reader, false);
                                if (isProgramme)
                                {
                                    programmes++;
                                }
                            }
                            else
                            {
                                reader.Skip();
                            }
                        }
                        else
                        {
                            reader.Read();
                        }
                    }

                    writer.WriteEndElement();
                    writer.WriteEndDocument();
                },
                ct).ConfigureAwait(false);
        }

        File.Move(tmp, epgPath, true);
        return programmes;
    }

    /// <summary>Jellyfin Canli TV ayarlarina tuner ve rehber kaynagini ekler/gunceller/kaldirir.</summary>
    private bool UpdateLiveTvConfig(string? m3uPath, string? epgPath, PluginConfiguration cfg)
    {
        if (_config.GetConfiguration("livetv") is not LiveTvOptions options)
        {
            _logger.LogWarning("Xtream STRM: Canli TV ayarlari okunamadi, tuner kaydedilemedi.");
            return false;
        }

        // Dogrudan oynatmada sunucu saglayiciya baglanmaz; kanal sayisi siniri yalnizca kapanmamis
        // (ornegin TV uygulamasi kapatilmis) kayitlar yuzunden yeni kanali engeller.
        var tunerCount = cfg.LiveDirectPlay ? 0 : Math.Max(0, cfg.LiveTunerCount);
        var changed = false;
        var hosts = (options.TunerHosts ?? Array.Empty<TunerHostInfo>()).ToList();
        var host = hosts.FirstOrDefault(h => h.Id == TunerId);

        if (m3uPath == null)
        {
            if (host != null)
            {
                hosts.Remove(host);
                changed = true;
            }
        }
        else if (host == null)
        {
            hosts.Add(new TunerHostInfo
            {
                Id = TunerId,
                Type = "m3u",
                Url = m3uPath,
                FriendlyName = "Xtream",
                UserAgent = XtreamClient.UserAgent,
                TunerCount = tunerCount,
                ImportFavoritesOnly = false,
                AllowHWTranscoding = true,
                AllowStreamSharing = !cfg.LiveDirectPlay,
                EnableStreamLooping = false
            });
            changed = true;
        }
        else if (host.Url != m3uPath || host.TunerCount != tunerCount || host.AllowStreamSharing == cfg.LiveDirectPlay)
        {
            host.Url = m3uPath;
            host.TunerCount = tunerCount;
            host.AllowStreamSharing = !cfg.LiveDirectPlay;
            changed = true;
        }

        var providers = (options.ListingProviders ?? Array.Empty<ListingsProviderInfo>()).ToList();
        var provider = providers.FirstOrDefault(p => p.Id == ListingsId);

        if (m3uPath == null || epgPath == null)
        {
            if (provider != null)
            {
                providers.Remove(provider);
                changed = true;
            }
        }
        else if (provider == null)
        {
            providers.Add(new ListingsProviderInfo
            {
                Id = ListingsId,
                Type = "xmltv",
                Path = epgPath,
                EnableAllTuners = false,
                EnabledTuners = new[] { TunerId }
            });
            changed = true;
        }
        else if (provider.Path != epgPath)
        {
            provider.Path = epgPath;
            changed = true;
        }

        if (changed)
        {
            options.TunerHosts = hosts.ToArray();
            options.ListingProviders = providers.ToArray();
            _config.SaveConfiguration("livetv", options);
        }

        return changed;
    }

    /// <summary>
    /// Var olan Xtream tuner'inin dogrudan oynatma ayarlarini (kanal siniri, akis paylasimi) hemen
    /// uygular; ayar degisince gece senkronizasyonunu beklemeye gerek kalmaz. Tuner yoksa bir sey yapmaz.
    /// </summary>
    public static bool ApplyTunerSettings(IConfigurationManager config, PluginConfiguration cfg, ILogger logger)
    {
        if (config.GetConfiguration("livetv") is not LiveTvOptions options || options.TunerHosts == null)
        {
            return false;
        }

        var host = options.TunerHosts.FirstOrDefault(h => h.Id == TunerId);
        var tunerCount = cfg.LiveDirectPlay ? 0 : Math.Max(0, cfg.LiveTunerCount);
        if (host == null || (host.TunerCount == tunerCount && host.AllowStreamSharing != cfg.LiveDirectPlay))
        {
            return false;
        }

        host.TunerCount = tunerCount;
        host.AllowStreamSharing = !cfg.LiveDirectPlay;
        config.SaveConfiguration("livetv", options);
        logger.LogInformation(
            "Xtream STRM: Canli TV tuner ayari guncellendi (dogrudan oynatma {Direct}, kanal siniri {Count}).",
            cfg.LiveDirectPlay ? "acik" : "kapali",
            tunerCount);
        return true;
    }

    private static void WriteIfChanged(string path, string content)
    {
        if (!File.Exists(path) || File.ReadAllText(path) != content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }
    }

    private sealed record LiveChannel(string Id, string Name, string? EpgId, string? Icon, double Order);

    /// <summary>Kumanda betiginin kullandigi kategori ve numara araligi.</summary>
    public sealed record LiveCategory(string Name, int First, int Last);

    /// <summary>Yedek kanal adayi (secilmeyen kategoriden).</summary>
    public sealed record LiveFallbackChannel(string Id, string Name);

    private static string Attr(string value) => OneLine(value).Replace('"', '\'');

    private static string OneLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }
}
