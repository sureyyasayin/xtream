using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.XtreamStrm.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>Yedek hesabin gece alinan listesi (film, dizi, kanal; hesap basina 3 istek).</summary>
public sealed class BackupIndex
{
    public long At { get; set; }

    public List<BackupEntry> Movies { get; set; } = new();

    public List<BackupEntry> Series { get; set; } = new();

    public List<BackupEntry> Live { get; set; } = new();

    /// <summary>
    /// Ana hesapla ayni saglayici (ayni icerik numaralari): film, bolum ve kanal numarasiyla bulunur, adla aranmaz.
    /// Gece listesinde kutuphanedeki filmlerin numaralari karsilastirilarak belirlenir.
    /// </summary>
    public bool SameProvider { get; set; }
}

public sealed class BackupEntry
{
    public string Id { get; set; } = string.Empty;

    /// <summary>Film/dizi: ad anahtari (on ek, yil, kalite atilmis); kanal: LiveFallback anahtari.</summary>
    public string Key { get; set; } = string.Empty;

    public string? Ext { get; set; }

    public int? Year { get; set; }

    public string? Tmdb { get; set; }

    /// <summary>Kanal kalitesi (0 = 4K ... 4 = SD).</summary>
    public int? Rank { get; set; }

    /// <summary>Kanal adi (mesaj icin).</summary>
    public string? Name { get; set; }
}

/// <summary>
/// Yedek Xtream hesaplari. Ayni icerik baska hesaplarda da varsa: ana hesabin izleme siniri doluysa
/// (baska cihaz izliyor) ya da ana hesapta acilmiyorsa film, bolum ya da kanal sirayla yedek hesaptan acilir.
///
/// Karar icerik acilirken (PlaybackInfo) verilir. Hesabin dolulugu saglayicinin hesap bilgisinden okunur
/// (user_info active_cons / max_connections); dolu hesaba hic baglanilmaz, boylece saglayici "eskisini kes"
/// davransa bile izlenen yayin kesilmez. Secilen hesapta yalnizca ilk adim yoklanir (yayin acilmaz).
/// Kutuphane ve .strm dosyalari degismez.
/// </summary>
public static partial class BackupAccounts
{
    /// <summary>Hesap bilgisi bu kadar sure akilda tutulur (kanal degistirirken her seferinde sorulmasin).</summary>
    private static readonly TimeSpan StateFor = TimeSpan.FromSeconds(3);

    /// <summary>Verilen karar bu sure ayni icerik icin kullanilir (Jellyfin'in yoklamasi, cihaz ve sarma ayni hesaba gitsin).</summary>
    private static readonly TimeSpan RememberFor = TimeSpan.FromHours(6);

    /// <summary>
    /// Cihazin son kullandigi hesap: bu sure icinde (ya da cihaz hala Xtream oynatiyorsa) cihazin kendi eski
    /// baglantisi dolu sayilmaz (kanal degistirme, sonraki bolum; saglayici eski baglantiyi birkac sn sayar).
    /// </summary>
    private static readonly TimeSpan DeviceFor = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan EpisodesFor = TimeSpan.FromHours(6);

    private static readonly HttpClient Probe = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(6)
    };

    private static readonly HttpClient Api = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(4),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    private static readonly ConcurrentDictionary<string, State> States = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, (string Url, string Label, DateTime Until)> Remembered = new(StringComparer.Ordinal);
    /// <summary>Cihaz → son acildigi hesap ve cihazin Jellyfin'de en son Xtream oynattigi gorulen an.</summary>
    private static readonly ConcurrentDictionary<string, (string Account, DateTime PlayingAt)> Devices = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, (DateTime At, Dictionary<(int Season, int Episode), (string Id, string Ext)> Map)> Episodes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTime> LastMessage = new(StringComparer.Ordinal);

    /// <summary>
    /// "Izleme siniri dolu" sorusunda kullanicinin sectigi hesap (anahtari). Istek boyunca gecerlidir;
    /// VodBackupMiddleware "xtreamAccount" parametresinden yazar. Secilen hesapta yer olup olmadigina bakilmaz.
    /// </summary>
    public static readonly AsyncLocal<string?> Preferred = new();

    /// <summary>Hesap: ana hesap (Backup null) ya da yedek. Max: elle girilen izleme sayisi (0 = saglayicinin).</summary>
    public sealed record Slot(string Key, string Label, BackupAccount? Backup, int Max);

    /// <summary>Secilen yedek: oynatilacak adres, hesap adi, bulunan kanal adi ve cihaza gosterilecek mesaj.</summary>
    public sealed record Choice(string Url, string Label, string? Name, string Note);

    /// <summary>Reachable=false: saglayiciya ulasilamadi. Active -1: bilinmiyor (hiz siniri vb.).</summary>
    private sealed record State(bool Reachable, bool Usable, int Active, int Max, DateTime At);

    [GeneratedRegex(@"\b(?:19|20)\d{2}\b|\b(?:4k|uhd|fhd|hd|sd|hevc|h265|x265|h264|1080p|720p|2160p|multi|dual)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Noise();

    [GeneratedRegex(@"\b((?:19|20)\d{2})\b")]
    private static partial Regex YearRegex();

    /// <summary>Kisayoldaki saglayici adresi: .../(movie|series)/{kullanici}/{sifre}/{id}.{uzanti}</summary>
    [GeneratedRegex(@"^https?://[^\s]+/(movie|series)/[^/\s]+/[^/\s]+/(\d{1,12})\.([A-Za-z0-9]{1,5})$", RegexOptions.IgnoreCase)]
    private static partial Regex DirectVod();

    /// <summary>Eklentinin imzali adresi: .../XtreamStrm/Play/{imza}/(movie|series)/{id}.{uzanti}</summary>
    [GeneratedRegex(@"/XtreamStrm/Play/[0-9a-fA-F]{24}/(movie|series)/(\d{1,12})\.([A-Za-z0-9]{1,5})$", RegexOptions.IgnoreCase)]
    private static partial Regex SignedVod();

    /// <summary>Yedek hesaplar acik ve en az biri girilmis.</summary>
    public static bool Enabled(PluginConfiguration cfg) => cfg.UseBackupAccounts && Slots(cfg).Count > 1;

    /// <summary>Ana hesap ve kullanilabilir yedekler, oncelik sirasiyla (ana hesapla ayni olan yedek atlanir).</summary>
    public static List<Slot> Slots(PluginConfiguration cfg)
    {
        var primaryLabel = string.IsNullOrWhiteSpace(cfg.AccountName) ? "ana hesap" : cfg.AccountName.Trim();
        var list = new List<Slot> { new(KeyOf(cfg.BaseUrl, cfg.Username), primaryLabel, null, Math.Max(0, cfg.MaxConnections)) };
        var n = 0;
        foreach (var a in cfg.BackupAccounts ?? Array.Empty<BackupAccount>())
        {
            n++;
            if (a is null || !a.Enabled || string.IsNullOrWhiteSpace(a.BaseUrl) || string.IsNullOrWhiteSpace(a.Username) || string.IsNullOrWhiteSpace(a.Password))
            {
                continue;
            }

            var key = KeyOf(a.BaseUrl, a.Username);
            if (list.Any(s => s.Key == key))
            {
                continue;
            }

            list.Add(new Slot(key, Label(a, n), a, Math.Max(0, a.MaxConnections)));
        }

        return list;
    }

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpper(s[0], CultureInfo.GetCultureInfo("tr-TR")) + s[1..];

    public static string Label(BackupAccount a, int number) => string.IsNullOrWhiteSpace(a.Name) ? "Yedek " + number : a.Name.Trim();

    /// <summary>Hesabin kalici anahtari (dosya adinda kullanilir; adres ve sifre gorunmez).</summary>
    public static string KeyOf(string? baseUrl, string? user)
    {
        var text = XtreamClient.NormalizeBaseUrl(baseUrl).ToLowerInvariant() + "\n" + (user ?? string.Empty).Trim();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();
    }

    private static string IndexPath(string key) => Path.Combine(Plugin.Instance!.DataFolderPath, "backup-" + key + ".json");

    private static XtreamClient ClientFor(PluginConfiguration cfg, Slot slot, HttpClient http, bool interactive = true) =>
        slot.Backup == null ? new XtreamClient(http, cfg, interactive) : new XtreamClient(http, cfg, slot.Backup, interactive);

    /// <summary>Ad anahtari: on ek, [etiket], yil ve kalite sozcukleri atilir.</summary>
    internal static string TitleKey(string? name) => string.IsNullOrWhiteSpace(name) ? string.Empty : Naming.Key(Noise().Replace(name, " "));

    /// <summary>Kanal anahtari saglayicilar arasi: on ek ("TR: ") de atilir.</summary>
    internal static (string Key, int Rank) LiveKey(string name) => LiveFallback.Parse(Naming.StripPrefix(name));

    private static int? YearOf(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var m = YearRegex().Match(text);
        return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    private static string? ValidTmdb(string? v) => long.TryParse(v, out var t) && t > 0 ? t.ToString(CultureInfo.InvariantCulture) : null;

    // ------------------------------------------------------------------ gece listesi

    /// <summary>
    /// Yedek hesaplarin film, dizi ve kanal listesini alir (hesap basina 3 istek). Alinamayan liste eskisiyle kalir.
    /// Donus: hesap basina bir ozet satiri.
    /// </summary>
    public static async Task<List<string>> RefreshAsync(IHttpClientFactory factory, PluginConfiguration cfg, ILogger logger, bool interactive, CancellationToken ct)
    {
        var lines = new List<string>();
        var slots = Slots(cfg);
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return lines;
        }

        // Artik girili olmayan hesaplarin listeleri silinir.
        try
        {
            var keep = slots.Skip(1).Select(s => "backup-" + s.Key + ".json").ToHashSet(StringComparer.Ordinal);
            if (Directory.Exists(plugin.DataFolderPath))
            {
                foreach (var f in Directory.GetFiles(plugin.DataFolderPath, "backup-*.json"))
                {
                    if (!keep.Contains(Path.GetFileName(f)))
                    {
                        File.Delete(f);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug("Xtream STRM: eski yedek listesi silinemedi: {Error}", ex.Message);
        }

        foreach (var slot in slots.Skip(1))
        {
            ct.ThrowIfCancellationRequested();
            var http = factory.CreateClient();
            http.Timeout = TimeSpan.FromMinutes(5);
            var client = ClientFor(cfg, slot, http, interactive);
            var path = IndexPath(slot.Key);
            var old = CatalogStore.Load<BackupIndex>(path);
            var index = new BackupIndex { At = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Movies = old.Movies, Series = old.Series, Live = old.Live };
            var errors = new List<string>();

            async Task<List<BackupEntry>?> Get(string action, Func<JsonElement, BackupEntry?> map)
            {
                try
                {
                    using var doc = await client.GetAsync(action, null, ct).ConfigureAwait(false);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    {
                        errors.Add(action + ": beklenen bicimde degil");
                        return null;
                    }

                    var list = new List<BackupEntry>();
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (map(el) is { } e)
                        {
                            list.Add(e);
                        }
                    }

                    return list;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add(ex.Message);
                    return null;
                }
            }

            index.Movies = await Get("get_vod_streams", el =>
            {
                var id = XtreamClient.Str(el, "stream_id");
                var name = XtreamClient.Str(el, "name");
                var key = TitleKey(name);
                return id == null || key.Length < 2 ? null : new BackupEntry
                {
                    Id = id,
                    Key = key,
                    Ext = XtreamClient.Str(el, "container_extension") ?? "mp4",
                    Year = YearOf(XtreamClient.Str(el, "year")) ?? YearOf(name),
                    Tmdb = ValidTmdb(XtreamClient.Str(el, "tmdb") ?? XtreamClient.Str(el, "tmdb_id"))
                };
            }).ConfigureAwait(false) ?? index.Movies;

            index.Series = await Get("get_series", el =>
            {
                var id = XtreamClient.Str(el, "series_id");
                var name = XtreamClient.Str(el, "name");
                var key = TitleKey(name);
                return id == null || key.Length < 2 ? null : new BackupEntry
                {
                    Id = id,
                    Key = key,
                    Year = YearOf(XtreamClient.Str(el, "year") ?? XtreamClient.Str(el, "releaseDate") ?? XtreamClient.Str(el, "release_date")) ?? YearOf(name),
                    Tmdb = ValidTmdb(XtreamClient.Str(el, "tmdb") ?? XtreamClient.Str(el, "tmdb_id"))
                };
            }).ConfigureAwait(false) ?? index.Series;

            index.Live = await Get("get_live_streams", el =>
            {
                var id = XtreamClient.Str(el, "stream_id");
                var name = XtreamClient.Str(el, "name");
                if (id == null || name == null)
                {
                    return null;
                }

                var (key, rank) = LiveKey(name);
                return key.Length == 0 ? null : new BackupEntry { Id = id, Key = key, Rank = rank, Name = name.Trim() };
            }).ConfigureAwait(false) ?? index.Live;

            index.SameProvider = IsSameProvider(index.Movies, plugin.VodCatalogPath);
            if (errors.Count < 3)
            {
                CatalogStore.Save(path, index);
            }

            var state = await ReadStateAsync(cfg, slot, true, ct).ConfigureAwait(false);
            var use = state is { Reachable: true, Usable: true, Active: >= 0 } ? $", izleme {state.Active}/{(state.Max > 0 ? state.Max.ToString(CultureInfo.InvariantCulture) : "sinirsiz")}" : string.Empty;
            var same = index.SameProvider ? ", ana hesapla ayni saglayici" : string.Empty;
            var line = errors.Count == 0
                ? $"{slot.Label}: {index.Movies.Count} film, {index.Series.Count} dizi, {index.Live.Count} kanal{use}{same}"
                : $"{slot.Label}: {(errors.Count >= 3 ? "baglanilamadi" : "eksik")} ({errors[0]}); {index.Movies.Count} film, {index.Series.Count} dizi, {index.Live.Count} kanal{use}{same}";
            lines.Add(line);
            logger.LogInformation("Xtream STRM: yedek hesap {Line}", line);
        }

        return lines;
    }

    /// <summary>
    /// Yedek hesap ana hesapla ayni saglayici mi: kutuphanedeki filmlerden yedekte ayni numarayla bulunanlarin
    /// en az %85'inin adi da ayni olmali (en az 20 film). Farkli saglayicida numaralar baska filmlere denk gelir.
    /// </summary>
    internal static bool IsSameProvider(List<BackupEntry> movies, string vodCatalogPath)
    {
        if (movies.Count == 0)
        {
            return false;
        }

        var byId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var m in movies)
        {
            byId.TryAdd(m.Id, m.Key);
        }

        int both = 0, same = 0;
        foreach (var item in CatalogStore.Load<VodCatalog>(vodCatalogPath).Categories.SelectMany(c => c.Items))
        {
            if (byId.TryGetValue(item.Id, out var key))
            {
                both++;
                if (key == TitleKey(item.Name))
                {
                    same++;
                }
            }
        }

        return both >= 20 && same >= both * 0.85;
    }

    // ------------------------------------------------------------------ hesap durumu

    private static async Task<State?> ReadStateAsync(PluginConfiguration cfg, Slot slot, bool fresh, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (!fresh && States.TryGetValue(slot.Key, out var cached) && now - cached.At < StateFor)
        {
            return cached;
        }

        State state;
        try
        {
            using var doc = await ClientFor(cfg, slot, Api).GetNoRetryAsync(null, null, ct).ConfigureAwait(false);
            var ui = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("user_info", out var u) ? u : default;
            var auth = XtreamClient.Str(ui, "auth");
            var status = XtreamClient.Str(ui, "status");
            var usable = ui.ValueKind == JsonValueKind.Object && auth != "0" && (status == null || status.Equals("Active", StringComparison.OrdinalIgnoreCase));
            var active = int.TryParse(XtreamClient.Str(ui, "active_cons"), out var a) ? a : -1;
            var max = slot.Max > 0 ? slot.Max : int.TryParse(XtreamClient.Str(ui, "max_connections"), out var m) ? m : 0;
            state = new State(true, usable, active, max, now);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.TooManyRequests)
        {
            // Hiz siniri: hesap durumu bilinmiyor, kullanilabilir sayilir.
            state = new State(true, true, -1, 0, now);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            state = new State(true, false, -1, 0, now);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
        {
            state = new State(false, false, -1, 0, now);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            state = new State(true, true, -1, 0, now);
        }

        States[slot.Key] = state;
        return state;
    }

    /// <summary>Hesapta bu cihaz icin yer var mi (cihazin ayni hesaptaki eski baglantisi sayilmaz).</summary>
    private static bool HasRoom(State s, Slot slot, string? deviceId)
    {
        if (!s.Reachable || !s.Usable)
        {
            return false;
        }

        if (s.Active < 0 || s.Max <= 0)
        {
            return true;
        }

        // Cihaz bu hesapta gercekten oynatiyorsa (ya da az once oynatiyorduysa) onun eski baglantisi yenisiyle degisecek.
        var own = deviceId != null && Devices.TryGetValue(deviceId, out var d) && d.Account == slot.Key && DateTime.UtcNow - d.PlayingAt < DeviceFor ? 1 : 0;
        return s.Active - own < s.Max;
    }

    /// <summary>Cihaz su an Xtream oynatiyorsa kaydi tazelenir (kaydi yoksa ana hesapta sayilir).</summary>
    public static void TouchDevice(PluginConfiguration cfg, string? deviceId, bool playingXtream)
    {
        if (string.IsNullOrEmpty(deviceId) || !playingXtream)
        {
            return;
        }

        Devices[deviceId] = (Devices.TryGetValue(deviceId, out var d) ? d.Account : Slots(cfg)[0].Key, DateTime.UtcNow);
    }

    /// <summary>Cihaz ana hesapla aciyor.</summary>
    public static void NotePrimary(PluginConfiguration cfg, string? deviceId) => NoteDevice(deviceId, Slots(cfg)[0]);

    private static void NoteDevice(string? deviceId, Slot slot)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        // Acilan hesap yazilir; "oynatiyor" ani yalnizca cihaz gercekten oynatinca (TouchDevice) tazelenir.
        var now = DateTime.UtcNow;
        Devices[deviceId] = (slot.Key, Devices.TryGetValue(deviceId, out var old) && old.Account == slot.Key ? old.PlayingAt : DateTime.MinValue);
        if (Devices.Count > 100)
        {
            foreach (var k in Devices.Where(kv => now - kv.Value.PlayingAt > TimeSpan.FromHours(12)).Select(kv => kv.Key).ToList())
            {
                Devices.TryRemove(k, out _);
            }
        }
    }

    /// <summary>Saglayicinin yalnizca ilk adimini ister (yayin acilmaz). 0 = ulasilamadi.</summary>
    private static async Task<int> ProbeAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", XtreamClient.UserAgent);
        try
        {
            using var resp = await Probe.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return (int)resp.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return 0;
        }
    }

    // ------------------------------------------------------------------ film ve bolum

    /// <summary>Kisayolun icindeki adresten icerik turu ve kimligi (dogrudan saglayici adresi ya da imzali adres).</summary>
    public static (string Kind, string Id, string Ext, bool Signed)? ParseShortcut(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        line = line.Trim();
        var m = DirectVod().Match(line);
        if (m.Success)
        {
            return (m.Groups[1].Value.ToLowerInvariant(), m.Groups[2].Value, m.Groups[3].Value, false);
        }

        m = SignedVod().Match(line);
        return m.Success ? (m.Groups[1].Value.ToLowerInvariant(), m.Groups[2].Value, m.Groups[3].Value, true) : null;
    }

    /// <summary>Imzali adres icin verilmis karar (StreamController yonlendirir).</summary>
    public static string? RememberedUrl(string kind, string id)
    {
        var key = kind + "/" + id;
        if (Remembered.TryGetValue(key, out var r) && r.Until > DateTime.UtcNow)
        {
            Remembered[key] = (r.Url, r.Label, DateTime.UtcNow + RememberFor);
            return r.Url;
        }

        return null;
    }

    /// <summary>
    /// Film ya da bolum acilirken hesap secer. Ana hesapta yer varsa ve icerik aciliyorsa null (degisiklik yok);
    /// yoksa sirayla yedeklerde ayni icerigi arar. Hicbiri olmazsa null (eski davranis).
    /// </summary>
    public static async Task<Choice?> ChooseVodAsync(PluginConfiguration cfg, BaseItem item, string kind, string id, string ext, string? deviceId, ILogger logger, CancellationToken ct)
    {
        var slots = Slots(cfg);
        var rememberKey = kind + "/" + id;
        var primary = slots[0];
        var primaryUrl = kind == "movie" ? ClientFor(cfg, primary, Api).MovieUrl(id, ext) : ClientFor(cfg, primary, Api).EpisodeUrl(id, ext);

        // Kullanici "dolu" sorusunda hesap secti: o hesap denenir, yer olup olmadigina bakilmaz ve icerik
        // yoklanmaz (dolu hesapta yoklama reddedilebilir ya da oradaki izlemeyi kesebilir).
        var prefer = PreferredSlot(slots);
        if (prefer?.Key == primary.Key)
        {
            Remembered.TryRemove(rememberKey, out _);
            NoteDevice(deviceId, primary);
            logger.LogInformation("Xtream STRM: {Name}: kullanici hesap secti: {Label}.", item.Name, primary.Label);
            return null;
        }

        var ps = prefer == null ? await ReadStateAsync(cfg, primary, false, ct).ConfigureAwait(false) : null;
        string reason;
        if (prefer != null)
        {
            reason = ChosenReason;
        }
        else if (ps is { Reachable: true } && HasRoom(ps, primary, deviceId))
        {
            var status = await ProbeAsync(primaryUrl, ct).ConfigureAwait(false);
            if (status is > 0 and < 400)
            {
                Remembered.TryRemove(rememberKey, out _);
                NoteDevice(deviceId, primary);
                return null;
            }

            reason = status == 0 ? "ana hesaba ulasilamadi" : $"ana hesap icerigi reddetti ({status})";
        }
        else
        {
            reason = ps is not { Reachable: true } ? "ana hesaba ulasilamadi" : !ps.Usable ? "ana hesap kullanilamiyor" : $"ana hesap dolu ({ps.Active}/{ps.Max})";
        }

        foreach (var slot in prefer != null ? new List<Slot> { prefer } : slots.Skip(1))
        {
            if (prefer == null)
            {
                var s = await ReadStateAsync(cfg, slot, false, ct).ConfigureAwait(false);
                if (s == null || !HasRoom(s, slot, deviceId))
                {
                    continue;
                }
            }

            var index = CatalogStore.Load<BackupIndex>(IndexPath(slot.Key));
            var client = ClientFor(cfg, slot, Api);
            string? url = null;
            var status = 0;
            var how = "adla";

            // Secilen hesapta yoklama yapilmaz: listede bulunan adres kullanilir.
            async Task<int> Check(string u) => prefer != null ? 200 : await ProbeAsync(u, ct).ConfigureAwait(false);

            // Ayni saglayici: icerik ayni numarayla durur (bolumde istek gerekmez, filmde listede olmali).
            if (index.SameProvider)
            {
                string? sameUrl = kind == "movie"
                    ? index.Movies.FirstOrDefault(m => m.Id == id) is { } sm ? client.MovieUrl(sm.Id, sm.Ext ?? ext) : null
                    : client.EpisodeUrl(id, ext);
                if (sameUrl != null)
                {
                    status = await Check(sameUrl).ConfigureAwait(false);
                    if (status is > 0 and < 400)
                    {
                        url = sameUrl;
                        how = "numarasiyla";
                    }
                }
            }

            if (url == null)
            {
                string? byName = null;
                if (kind == "movie" && FindMovie(index.Movies, item) is { } mv)
                {
                    byName = client.MovieUrl(mv.Id, mv.Ext ?? ext);
                }
                else if (kind == "series" && item is Episode ep && await FindEpisodeAsync(cfg, slot, index, ep, ct).ConfigureAwait(false) is { } e)
                {
                    byName = client.EpisodeUrl(e.Id, e.Ext);
                }

                if (byName == null)
                {
                    if (status != 0)
                    {
                        logger.LogInformation("Xtream STRM: {Name} yedek hesapta ({Label}) da acilmadi ({Status}).", item.Name, slot.Label, status);
                    }

                    continue;
                }

                status = await Check(byName).ConfigureAwait(false);
                if (status is <= 0 or >= 400)
                {
                    logger.LogInformation("Xtream STRM: {Name} yedek hesapta ({Label}) da acilmadi ({Status}).", item.Name, slot.Label, status);
                    continue;
                }

                url = byName;
            }

            Remembered[rememberKey] = (url, slot.Label, DateTime.UtcNow + RememberFor);
            NoteDevice(deviceId, slot);
            logger.LogInformation("Xtream STRM: {Name}: {Reason}; {Label} hesabindan aciliyor ({How} bulundu).", item.Name, reason, slot.Label, how);
            var note = reason == ChosenReason
                ? $"{Cap(slot.Label)} hesabından açılıyor."
                : reason.StartsWith("ana hesap dolu", StringComparison.Ordinal)
                ? $"{Cap(primary.Label)} başka bir yerde izleniyor; {slot.Label} hesabından açılıyor."
                : $"{Cap(primary.Label)} ile açılmadı; {slot.Label} hesabından açılıyor.";
            return new Choice(url, slot.Label, null, note);
        }

        logger.LogInformation("Xtream STRM: {Name}: {Reason}; {What}, ana hesap kullaniliyor.", item.Name, reason, prefer != null ? "secilen hesapta icerik bulunamadi" : "yedek hesaplarda yer ya da icerik yok");
        NoteDevice(deviceId, primary);
        return null;
    }

    /// <summary>Ogenin olasi adlari: Jellyfin adi, ozgun ad ve kisayol/klasor adi (saglayicinin adi).</summary>
    private static HashSet<string> Keys(BaseItem item, string? pathName)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in new[] { item.Name, item.OriginalTitle, pathName })
        {
            var k = TitleKey(n);
            if (k.Length >= 2)
            {
                keys.Add(k);
            }
        }

        return keys;
    }

    /// <summary>
    /// Ayni icerik: TMDb kimligi ayniysa kesin. Kimlik yoksa ad + yil tutmali; yili bilinmeyen tarafta ayni adli
    /// tek kayit olmali. Emin olunamazsa bulunmadi sayilir (yanlis filmi acmak acilmamasindan kotu).
    /// </summary>
    private static BackupEntry? Match(List<BackupEntry> list, string? tmdb, HashSet<string> keys, int? year)
    {
        tmdb = ValidTmdb(tmdb);
        if (tmdb != null && list.FirstOrDefault(e => e.Tmdb == tmdb) is { } byId)
        {
            return byId;
        }

        var cands = list.Where(e => keys.Contains(e.Key) && (tmdb == null || e.Tmdb == null)).ToList();
        if (cands.Count == 0)
        {
            return null;
        }

        if (year != null)
        {
            var same = cands.Where(e => e.Year == year).ToList();
            if (same.Count > 0)
            {
                return same[0];
            }

            var noYear = cands.Where(e => e.Year == null).ToList();
            return noYear.Count == 1 && cands.Count == 1 ? noYear[0] : null;
        }

        return cands.Count == 1 ? cands[0] : null;
    }

    private static BackupEntry? FindMovie(List<BackupEntry> movies, BaseItem item)
    {
        var fileName = item.Path == null ? null : Path.GetFileNameWithoutExtension(item.Path);
        return Match(movies, item.GetProviderId(MetadataProvider.Tmdb), Keys(item, fileName), item.ProductionYear ?? YearOf(fileName));
    }

    private static async Task<(string Id, string Ext)?> FindEpisodeAsync(PluginConfiguration cfg, Slot slot, BackupIndex index, Episode ep, CancellationToken ct)
    {
        if (ep.ParentIndexNumber is not int season || ep.IndexNumber is not int number || ep.Series is not { } series)
        {
            return null;
        }

        var folder = series.Path == null ? null : Path.GetFileName(series.Path.TrimEnd('/', '\\'));
        var hit = Match(index.Series, series.GetProviderId(MetadataProvider.Tmdb), Keys(series, folder), series.ProductionYear ?? YearOf(folder));
        if (hit == null)
        {
            return null;
        }

        var cacheKey = slot.Key + "/" + hit.Id;
        if (!Episodes.TryGetValue(cacheKey, out var cached) || DateTime.UtcNow - cached.At > EpisodesFor)
        {
            var map = new Dictionary<(int, int), (string, string)>();
            try
            {
                using var doc = await ClientFor(cfg, slot, Api).GetNoRetryAsync("get_series_info", "&series_id=" + Uri.EscapeDataString(hit.Id), ct).ConfigureAwait(false);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("episodes", out var eps))
                {
                    var groups = new List<(string Season, JsonElement List)>();
                    if (eps.ValueKind == JsonValueKind.Object)
                    {
                        groups.AddRange(eps.EnumerateObject().Select(p => (p.Name, p.Value)));
                    }
                    else if (eps.ValueKind == JsonValueKind.Array)
                    {
                        groups.Add((string.Empty, eps));
                    }

                    foreach (var (seasonName, list) in groups)
                    {
                        if (list.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        foreach (var e in list.EnumerateArray())
                        {
                            var s = int.TryParse(XtreamClient.Str(e, "season"), out var sv) ? sv : int.TryParse(seasonName, out var sn) ? sn : -1;
                            var n = int.TryParse(XtreamClient.Str(e, "episode_num"), out var nv) ? nv : -1;
                            var eid = XtreamClient.Str(e, "id");
                            if (s >= 0 && n >= 0 && eid != null)
                            {
                                map.TryAdd((s, n), (eid, XtreamClient.Str(e, "container_extension") ?? "mp4"));
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Bolum listesi alinamadi: bu hesap atlanir, sonuc akilda tutulmaz.
                return null;
            }

            cached = (DateTime.UtcNow, map);
            Episodes[cacheKey] = cached;
        }

        return cached.Map.TryGetValue((season, number), out var found) ? found : null;
    }

    // ------------------------------------------------------------------ canli kanal

    /// <summary>
    /// Canli kanal icin hesap secer. primaryFailed=false: yalnizca ana hesap doluysa/kullanilamiyorsa yedege gecilir;
    /// true: ana hesapta kanal (ve yedek kanallari) acilmadi. Null: ana hesapla devam (eski davranis).
    /// </summary>
    public static async Task<Choice?> ChooseLiveAsync(PluginConfiguration cfg, string? channelName, string ext, string? deviceId, bool primaryFailed, ILogger logger, CancellationToken ct, string? streamId = null)
    {
        if (!Enabled(cfg) || (string.IsNullOrWhiteSpace(channelName) && string.IsNullOrEmpty(streamId)))
        {
            return null;
        }

        var slots = Slots(cfg);
        var primary = slots[0];

        // Kullanici "dolu" sorusunda hesap secti (ana hesap kanali acamazsa yedekler eskisi gibi denenir).
        var prefer = PreferredSlot(slots);
        if (prefer?.Key == primary.Key)
        {
            if (!primaryFailed)
            {
                NoteDevice(deviceId, primary);
                logger.LogInformation("Xtream STRM: {Channel}: kullanici hesap secti: {Label}.", channelName, primary.Label);
                return null;
            }

            prefer = null;
        }

        string reason;
        if (prefer != null)
        {
            reason = ChosenReason;
        }
        else if (!primaryFailed)
        {
            var ps = await ReadStateAsync(cfg, primary, false, ct).ConfigureAwait(false);
            if (ps is { Reachable: true } && HasRoom(ps, primary, deviceId))
            {
                NoteDevice(deviceId, primary);
                return null;
            }

            reason = ps is not { Reachable: true } ? "ana hesaba ulasilamadi" : !ps.Usable ? "ana hesap kullanilamiyor" : $"ana hesap dolu ({ps.Active}/{ps.Max})";
        }
        else
        {
            reason = "kanal ana hesapta acilmadi";
        }

        var (key, rank) = string.IsNullOrWhiteSpace(channelName) ? (string.Empty, 3) : LiveKey(channelName);

        foreach (var slot in prefer != null ? new List<Slot> { prefer } : slots.Skip(1))
        {
            if (prefer == null)
            {
                var s = await ReadStateAsync(cfg, slot, false, ct).ConfigureAwait(false);
                if (s == null || !HasRoom(s, slot, deviceId))
                {
                    continue;
                }
            }

            var index = CatalogStore.Load<BackupIndex>(IndexPath(slot.Key));
            var client = ClientFor(cfg, slot, Api);
            var cands = key.Length == 0 ? new List<BackupEntry>() : index.Live
                .Where(e => e.Key == key)
                .OrderBy(e => e.Rank == rank ? 0 : e.Rank > rank ? e.Rank - rank : 10 + rank - (e.Rank ?? 3))
                .Take(3)
                .ToList();

            // Ayni saglayici: ayni numarali kanal (kalitesi de ayni) once denenir.
            if (index.SameProvider && streamId != null && index.Live.FirstOrDefault(e => e.Id == streamId) is { } same)
            {
                cands.RemoveAll(e => e.Id == same.Id);
                cands.Insert(0, same);
            }

            foreach (var c in cands)
            {
                var url = client.LiveUrl(c.Id, ext);

                // Secilen hesapta yoklama yapilmaz (dolu hesapta reddedilir ya da oradaki izlemeyi keser): ilk aday.
                var status = prefer != null ? 200 : await ProbeAsync(url, ct).ConfigureAwait(false);
                if (status is > 0 and < 400)
                {
                    NoteDevice(deviceId, slot);
                    logger.LogInformation("Xtream STRM: {Channel}: {Reason}; {Label} hesabindan {Name} aciliyor.", channelName, reason, slot.Label, c.Name);
                    var note = reason == ChosenReason
                        ? $"{c.Name} {slot.Label} hesabından açılıyor."
                        : reason.StartsWith("ana hesap dolu", StringComparison.Ordinal)
                        ? $"{Cap(primary.Label)} başka bir yerde izleniyor; {c.Name} {slot.Label} hesabından açılıyor."
                        : $"{channelName} {primary.Label} ile açılmıyor; {slot.Label} hesabından açılıyor.";
                    return new Choice(url, slot.Label, c.Name, note);
                }
            }
        }

        if (!primaryFailed)
        {
            logger.LogInformation("Xtream STRM: {Channel}: {Reason}; yedek hesaplarda yer ya da kanal yok, ana hesap kullaniliyor.", channelName, reason);
        }

        return null;
    }

    // ------------------------------------------------------------------ izleme siniri dolu

    /// <summary>Izleme siniri dolu: cihaza sorulacak metin, izleyiciler ve secilebilecek (dolu) hesaplar.</summary>
    public sealed record Busy(string Text, List<Viewer> Viewers, bool External, List<Account> Accounts);

    /// <summary>Jellyfin'de Xtream izleyen cihaz; Account: son acildigi hesap (bilinmiyorsa ana hesap).</summary>
    public sealed record Viewer(string SessionId, string Label, bool CanStop, string Account);

    /// <summary>Dolu hesap: adi, durumu, Jellyfin'de onu kullananlar ve Jellyfin disinda da kullanilip kullanilmadigi.</summary>
    public sealed record Account(string Key, string Label, string State, List<Viewer> Viewers, bool External);

    /// <summary>"Dolu" sorusunda secilen hesabin nedeni (gunluk ve mesaj icin).</summary>
    private const string ChosenReason = "kullanici secti";

    /// <summary>Bu istekte kullanicinin sectigi hesap (yoksa ya da artik girili degilse null).</summary>
    private static Slot? PreferredSlot(List<Slot> slots) =>
        Preferred.Value is { Length: > 0 } key ? slots.FirstOrDefault(s => s.Key == key) : null;

    /// <summary>Kullanici bu istekte ana hesabi secti (kanal yoklanmadan ana hesaptan acilir).</summary>
    public static bool PrefersPrimary(PluginConfiguration cfg) => PreferredSlot(Slots(cfg))?.Key == Slots(cfg)[0].Key;

    /// <summary>Cihazin son acildigi hesap (bilinmiyorsa ana hesap).</summary>
    private static string AccountOf(PluginConfiguration cfg, string? deviceId) =>
        deviceId != null && Devices.TryGetValue(deviceId, out var d) ? d.Account : Slots(cfg)[0].Key;

    /// <summary>Kullanilan hesaplar (yedekler kapaliysa yalnizca ana hesap).</summary>
    private static List<Slot> ActiveSlots(PluginConfiguration cfg) => cfg.UseBackupAccounts ? Slots(cfg) : Slots(cfg).Take(1).ToList();

    /// <summary>Xtream icerigi mi (kisayol ya da canli kanal); yerel dosyada sinir yok.</summary>
    public static bool IsXtream(BaseItem? item, MediaBrowser.Controller.Library.ILibraryManager libraryManager) =>
        item != null && ((item.Path?.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) ?? false) || LiveTvZapMiddleware.IsLive(item, libraryManager));

    /// <summary>
    /// Butun hesaplar bu cihaz icin dolu mu. Dolu degilse ya da bilinmiyorsa (hiz siniri, ulasilamadi) null:
    /// emin olunmadan soru sorulmaz. Doluysa her dolu hesap secenek olur (o hesapta Jellyfin'de izleyenlerle).
    /// </summary>
    public static async Task<Busy?> BusyAsync(PluginConfiguration cfg, string? deviceId, ISessionManager sessionManager, MediaBrowser.Controller.Library.ILibraryManager libraryManager, CancellationToken ct)
    {
        var full = new List<(Slot Slot, State State)>();
        var unusable = new List<string>();
        foreach (var slot in ActiveSlots(cfg))
        {
            // Soru sormadan once taze bilgi (hesap basina bir istek; yayin acilmaz).
            var s = await ReadStateAsync(cfg, slot, true, ct).ConfigureAwait(false);
            if (s == null || !s.Reachable || s.Active < 0 || (s.Usable && HasRoom(s, slot, deviceId)))
            {
                return null;
            }

            if (s.Usable)
            {
                full.Add((slot, s));
            }
            else
            {
                unusable.Add($"{Cap(slot.Label)}: kullanılamıyor");
            }
        }

        if (full.Count == 0)
        {
            return null;
        }

        // Her dolu hesap secilebilir: o hesapta Jellyfin'de izleyen durdurulur, Jellyfin disindaki izleme kesilebilir.
        var viewers = Viewers(cfg, deviceId, sessionManager, libraryManager);
        var accounts = full.Select(f =>
        {
            var mine = viewers.Where(v => v.Account == f.Slot.Key).ToList();
            var state = $"{f.State.Active.ToString(CultureInfo.InvariantCulture)}/{f.State.Max.ToString(CultureInfo.InvariantCulture)} dolu";
            return new Account(f.Slot.Key, Cap(f.Slot.Label), state, mine, f.State.Active > mine.Count);
        }).ToList();

        var text = new StringBuilder("İzleme sınırı dolu. ")
            .Append(accounts.Count > 1
                ? "Bütün hesaplar dolu. Hangi hesaptan açılsın? Seçtiğiniz hesaptaki izleme kapanır."
                : "Hesap dolu. Açılırsa oradaki izleme kapanır.");
        if (unusable.Count > 0)
        {
            text.Append('\n').Append(string.Join("\n", unusable));
        }

        return new Busy(text.ToString(), viewers, accounts.Any(a => a.External), accounts);
    }

    /// <summary>Jellyfin'de su an Xtream icerigi oynatan diger cihazlar.</summary>
    public static List<Viewer> Viewers(PluginConfiguration cfg, string? deviceId, ISessionManager sessionManager, MediaBrowser.Controller.Library.ILibraryManager libraryManager)
    {
        var list = new List<Viewer>();
        foreach (var s in sessionManager.Sessions)
        {
            if (s.FullNowPlayingItem is not { } item || (deviceId != null && s.DeviceId == deviceId) || !IsXtream(item, libraryManager))
            {
                continue;
            }

            var title = item is Episode ep && !string.IsNullOrEmpty(ep.SeriesName)
                ? $"{ep.SeriesName} {(ep.ParentIndexNumber is int sn ? "S" + sn.ToString("00", CultureInfo.InvariantCulture) : string.Empty)}{(ep.IndexNumber is int en ? "E" + en.ToString("00", CultureInfo.InvariantCulture) : string.Empty)}".TrimEnd()
                : item.Name;
            list.Add(new Viewer(s.Id, $"{s.DeviceName}{(string.IsNullOrEmpty(s.UserName) ? string.Empty : " (" + s.UserName + ")")}: {title}", s.SupportsMediaControl, AccountOf(cfg, s.DeviceId)));
        }

        return list;
    }

    /// <summary>
    /// Izleyiciyi durdurur ve yer acilmasini bekler (en fazla ~15 sn): account verilmisse o hesapta, yoksa herhangi birinde.
    /// </summary>
    public static async Task<bool> StopAndWaitAsync(PluginConfiguration cfg, string sessionId, ISessionManager sessionManager, MediaBrowser.Controller.Library.ILibraryManager libraryManager, ILogger logger, CancellationToken ct, string? account = null)
    {
        var target = Viewers(cfg, null, sessionManager, libraryManager).FirstOrDefault(v => v.SessionId == sessionId);
        if (target == null || !target.CanStop)
        {
            return false;
        }

        logger.LogInformation("Xtream STRM: izleme siniri dolu; kullanici istegiyle durduruldu: {Viewer}", target.Label);
        try
        {
            await sessionManager.SendPlaystateCommand(null, sessionId, new PlaystateRequest { Command = PlaystateCommand.Stop }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Xtream STRM: durdurma komutu gonderilemedi: {Error}", ex.Message);
            return false;
        }

        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false);
            var slots = ActiveSlots(cfg);
            foreach (var slot in slots.Any(x => x.Key == account) ? slots.Where(x => x.Key == account) : slots)
            {
                var s = await ReadStateAsync(cfg, slot, true, ct).ConfigureAwait(false);
                if (s != null && (!s.Reachable || s.Active < 0 || (s.Usable && HasRoom(s, slot, null))))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // ------------------------------------------------------------------ mesaj

    /// <summary>Cihaza kisa mesaj (oynatici acildiktan sonra gorunsun diye gecikmeli; ayni mesaj 20 sn'de bir).</summary>
    public static void Notify(ISessionManager sessionManager, string? deviceId, string text, ILogger logger, TimeSpan delay)
    {
        if (string.IsNullOrEmpty(deviceId) || Plugin.Instance?.Configuration.ShowSwitchMessages == false)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var key = deviceId + "|" + text;
        if (LastMessage.TryGetValue(key, out var last) && now - last < TimeSpan.FromSeconds(20))
        {
            return;
        }

        LastMessage[key] = now;
        if (LastMessage.Count > 100)
        {
            foreach (var k in LastMessage.Where(kv => now - kv.Value > TimeSpan.FromMinutes(5)).Select(kv => kv.Key).ToList())
            {
                LastMessage.TryRemove(k, out _);
            }
        }

        foreach (var session in sessionManager.Sessions.Where(s => s.DeviceId == deviceId && s.SupportedCommands.Contains(GeneralCommandType.DisplayMessage)).ToList())
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    await sessionManager.SendMessageCommand(null, session.Id, new MessageCommand { Header = "Xtream", Text = text, TimeoutMs = 8000 }, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogDebug("Xtream STRM: mesaj gonderilemedi: {Error}", ex.Message);
                }
            });
        }
    }
}
