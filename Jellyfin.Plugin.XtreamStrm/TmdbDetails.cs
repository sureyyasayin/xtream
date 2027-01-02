using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Film/dizi sayfasina eklenen bilgiler: Jellyfin'in gostermedigi TMDb alanlari (durum, tarihler, butce, hasilat, dil,
/// ulke, ekip, kanal, yayin yeri) ve serinin diger filmleri. Yayin yerleri "Platformda ac" dugmesi olur: Netflix, Disney+ ve
/// Apple TV icin filmin kendi adresi Wikidata'dan (TMDb kimligiyle, tek istek, en cok 3 sn), digerleri icin TMDb'nin izleme sayfasi. Onerileri Jellyfin 12 zaten gosterir ("Benzerleri"). Sayfa acilinca TMDb'ye bir (serisi olan filmde
/// iki) istek gider, sonuc 12 saat bellekte kalir. Xtream saglayicisina istek gitmez.
/// </summary>
internal sealed partial class TmdbDetails
{
    /// <summary>Yayin yeri ve vizyon tarihi bu ulkeye gore.</summary>
    private const string Country = "TR";

    private const int MaxCached = 400;
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);
    private static readonly ConcurrentDictionary<string, (DateTime At, TmdbDetails Value)> Cache = new(StringComparer.Ordinal);
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>Wikidata'da adresi tutulan servisler (TMDb servis numarasi): film ve dizi ozelligi, adres basi.</summary>
    private static readonly Dictionary<int, (string MovieProp, string TvProp, string MovieUrl, string TvUrl)> DirectLinks = new()
    {
        [8] = ("P1874", "P1874", "https://www.netflix.com/title/", "https://www.netflix.com/title/"),
        [337] = ("P7595", "P7596", "https://www.disneyplus.com/movies/wd/", "https://www.disneyplus.com/series/wp/"),
        [350] = ("P9586", "P9751", "https://tv.apple.com/tr/movie/", "https://tv.apple.com/tr/show/")
    };

    /// <summary>TMDb'nin Apple TV servis numarasi ve logosu.</summary>
    private const int AppleTv = 350;
    private const string AppleTvLogo = "/6uhKBfmtzFqOcLousHwZuzcrScK.jpg";

    /// <summary>Wikidata'da Apple TV(+) ogesi: yayinlayan (P449) ya da dagitan (P750) buysa yapim Apple'in kendi yapimidir.</summary>
    private const string AppleTvItem = "Q62446736";

    /// <summary>LG webOS TV'deki uygulama kimlikleri (TMDb servis numarasiyla). TV'de dugme bu uygulamayi acar; listede olmayan servis TV'de duz ad kalir.</summary>
    private static readonly Dictionary<int, string> TvApps = new()
    {
        [8] = "netflix",
        [119] = "amazon",
        [337] = "com.disney.disneyplus-prod",
        [350] = "com.apple.appletv"
    };

    /// <summary>Gosterilecek satirlar: ad, deger.</summary>
    public List<(string Label, string Value)> Rows { get; } = new();

    public int? Minutes { get; private set; }

    /// <summary>Abonelikle ya da ucretsiz izlenebildigi servisler, TMDb'nin sirasiyla.</summary>
    public List<Provider> Providers { get; } = new();

    public sealed class Provider
    {
        public Provider(int id, string name, string? logo, string? url)
        {
            Id = id;
            Name = name;
            Logo = logo;
            Url = url;
            TvApp = TvApps.GetValueOrDefault(id);
        }

        public int Id { get; }

        /// <summary>LG TV'de acilacak uygulama; bilinmiyorsa null.</summary>
        public string? TvApp { get; }

        /// <summary>TV uygulamasina verilen acilis bilgisi (Netflix'te filmin kendisi); yoksa uygulama ana ekranla acilir.</summary>
        public string? TvTarget { get; set; }

        public string Name { get; }

        public string? Logo { get; }

        /// <summary>Filmin servisteki sayfasi (Direct) ya da TMDb'nin izleme sayfasi; ikisi de yoksa null.</summary>
        public string? Url { get; set; }

        public bool Direct { get; set; }
    }

    public string? CollectionName { get; private set; }

    /// <summary>Serinin filmleri, cikis sirasiyla.</summary>
    public List<Title> Collection { get; } = new();

    public sealed record Title(string Id, string Name, string? Date, string? Poster)
    {
        public string? Year => Date is { Length: >= 4 } ? Date[..4] : null;

        /// <summary>Henuz gosterime girmedi (tarihi ileride ya da bilinmiyor).</summary>
        public bool Soon => string.CompareOrdinal(Date ?? "9999", DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) > 0;
    }

    /// <summary>TMDb'ye ulasilamazsa null.</summary>
    public static async Task<TmdbDetails?> GetAsync(IHttpClientFactory factory, bool tv, string id, bool directLinks, ILogger logger, CancellationToken ct)
    {
        var key = (tv ? "tv/" : "movie/") + id;
        if (Cache.TryGetValue(key, out var c) && DateTime.UtcNow - c.At < MaxAge)
        {
            return c.Value;
        }

        var apiKey = TmdbTitles.ResolveApiKey();
        if (apiKey == null)
        {
            return null;
        }

        try
        {
            using var http = factory.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            var root = await FetchAsync(
                http,
                key + "?language=tr-TR&append_to_response=credits,watch/providers" + (tv ? string.Empty : ",release_dates"),
                apiKey,
                ct).ConfigureAwait(false);
            if (root is not { } r)
            {
                return null;
            }

            var d = new TmdbDetails();
            if (tv)
            {
                d.ReadSeries(r);
            }
            else
            {
                d.ReadMovie(r);
                if (r.TryGetProperty("belongs_to_collection", out var set) && set.ValueKind == JsonValueKind.Object
                    && set.TryGetProperty("id", out var setId) && setId.TryGetInt64(out var sid)
                    && await FetchAsync(http, "collection/" + sid.ToString(CultureInfo.InvariantCulture) + "?language=tr-TR", apiKey, ct).ConfigureAwait(false) is { } parts)
                {
                    d.CollectionName = Str(parts, "name") ?? Str(set, "name");
                    d.Collection.AddRange(Titles(parts, "parts").OrderBy(t => t.Date ?? "9999", StringComparer.Ordinal));
                }
            }

            // Wikidata'ya ulasilamazsa sonuc 10 dakika tutulur, sonra yeniden denenir.
            var complete = !directLinks || await d.FindDirectLinksAsync(http, tv, id, ct).ConfigureAwait(false);
            if (Cache.Count >= MaxCached)
            {
                Cache.Clear();
            }

            Cache[key] = (complete ? DateTime.UtcNow : DateTime.UtcNow - MaxAge + TimeSpan.FromMinutes(10), d);
            return d;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Istisna metni istek adresini (anahtari) icerebilir; yalnizca turu yazilir.
            logger.LogDebug("Xtream STRM: film/dizi sayfasi icin TMDb'ye ulasilamadi ({Error}).", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// Netflix, Disney+ ve Apple TV'de filmin kendi adresi. Apple'in kendi yapimi TMDb'nin Turkiye listesinde Apple TV olarak
    /// gecmiyorsa (or. Silo yalnizca Turkcell TV+ diye geciyor) Apple TV de eklenir. Yalnizca Turkiye'de bir yayin yeri varsa
    /// sorulur. Wikidata'ya ulasilamadiysa false.
    /// </summary>
    private async Task<bool> FindDirectLinksAsync(HttpClient http, bool tv, string id, CancellationToken ct)
    {
        var wanted = Providers.Where(p => p.Url != null && DirectLinks.ContainsKey(p.Id)).ToList();
        var askApple = Providers.Count > 0 && Providers.All(p => p.Id != AppleTv);
        if (wanted.Count == 0 && !askApple)
        {
            return true;
        }

        var query = new StringBuilder("SELECT * WHERE { ?i wdt:").Append(tv ? "P4983" : "P4947").Append(" \"").Append(id).Append("\" .");
        for (var n = 0; n < wanted.Count; n++)
        {
            var link = DirectLinks[wanted[n].Id];
            query.Append(" OPTIONAL { ?i wdt:").Append(tv ? link.TvProp : link.MovieProp).Append(" ?v").Append(n).Append(" }");
        }

        var apple = DirectLinks[AppleTv];
        if (askApple)
        {
            query.Append(" OPTIONAL { ?i wdt:P449|wdt:P750 wd:").Append(AppleTvItem).Append(" . ?i wdt:").Append(tv ? apple.TvProp : apple.MovieProp).Append(" ?apple }");
        }

        query.Append(" } LIMIT 1");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://query.wikidata.org/sparql?format=json&query=" + Uri.EscapeDataString(query.ToString()));
            req.Headers.TryAddWithoutValidation("User-Agent", "XtreamStrm-Jellyfin-Plugin/1.6");
            using var resp = await http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return false;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            var row = doc.RootElement.TryGetProperty("results", out var res) ? Items(res, "bindings").FirstOrDefault() : default;
            for (var n = 0; n < wanted.Count && row.ValueKind == JsonValueKind.Object; n++)
            {
                if (row.TryGetProperty("v" + n.ToString(CultureInfo.InvariantCulture), out var v) && Str(v, "value") is { } value && SafeId().IsMatch(value))
                {
                    var link = DirectLinks[wanted[n].Id];
                    wanted[n].Url = (tv ? link.TvUrl : link.MovieUrl) + value;
                    wanted[n].Direct = true;
                    if (wanted[n].Id == 8)
                    {
                        // Netflix TV uygulamasinin filmi dogrudan acma bicimi (LG webOS, contentTarget).
                        wanted[n].TvTarget = "m=https://api-global.netflix.com/catalog/titles/movie/" + value + "&source_type=4";
                    }
                }
            }

            if (row.ValueKind == JsonValueKind.Object && row.TryGetProperty("apple", out var a) && Str(a, "value") is { } appleId && SafeId().IsMatch(appleId))
            {
                Providers.Add(new Provider(AppleTv, "Apple TV", AppleTvLogo, (tv ? apple.TvUrl : apple.MovieUrl) + appleId) { Direct = true });
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,80}$")]
    private static partial Regex SafeId();

    private static async Task<JsonElement?> FetchAsync(HttpClient http, string path, string apiKey, CancellationToken ct)
    {
        using var resp = await http.GetAsync("https://api.themoviedb.org/3/" + path + "&api_key=" + apiKey, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return doc.RootElement.Clone();
    }

    private void ReadMovie(JsonElement r)
    {
        AddVotes(r);
        Add("Durum", Str(r, "status") switch
        {
            "Released" => "Yayınlandı",
            "Post Production" => "Yapım sonrası",
            "In Production" => "Çekiliyor",
            "Planned" => "Planlanıyor",
            "Rumored" => "Söylenti",
            "Canceled" => "İptal edildi",
            _ => null
        });

        var (theater, digital, disc) = ReleaseDates(r);
        Add("Vizyon tarihi", Date(theater ?? Str(r, "release_date")));
        Add("Dijital yayın", Date(digital));
        Add("Disk (DVD / Blu-ray)", Date(disc));
        Minutes = Int(r, "runtime") is > 0 and var m ? m : null;
        AddLanguage(r);
        AddCountries(r);
        Add("Bütçe", Money(r, "budget"));
        Add("Hasılat", Money(r, "revenue"));
        AddCrew(r, "Yapımcı", 3, "Producer");
        AddCrew(r, "Kurgu", 2, "Editor");
        AddCrew(r, "Müzik", 2, "Original Music Composer");
        AddCrew(r, "Görüntü yönetmeni", 2, "Director of Photography");
        AddCrew(r, "Uyarlandığı eser", 2, "Novel", "Book", "Comic Book", "Short Story", "Theatre Play");
        AddProviders(r);
    }

    private void ReadSeries(JsonElement r)
    {
        AddVotes(r);
        Add("Durum", Str(r, "status") switch
        {
            "Returning Series" => "Devam ediyor",
            "Ended" => "Sona erdi",
            "Canceled" => "İptal edildi",
            "In Production" => "Çekiliyor",
            "Planned" => "Planlanıyor",
            "Pilot" => "Pilot bölüm",
            _ => null
        });
        Add("İlk yayın", Date(Str(r, "first_air_date")));
        if (r.TryGetProperty("next_episode_to_air", out var next) && next.ValueKind == JsonValueKind.Object)
        {
            Add("Sonraki bölüm", Episode(next));
        }

        if (r.TryGetProperty("last_episode_to_air", out var last) && last.ValueKind == JsonValueKind.Object)
        {
            Add("Son yayınlanan bölüm", Episode(last));
        }

        if (Int(r, "number_of_seasons") is > 0 and var seasons && Int(r, "number_of_episodes") is > 0 and var episodes)
        {
            Add("Toplam", $"{seasons} sezon, {episodes} bölüm");
        }

        Add("Kanal", Names(r, "networks", 3));
        AddLanguage(r);
        AddCountries(r);
        Add("Yaratan", Names(r, "created_by", 3));
        AddCrew(r, "Yapımcı", 3, "Producer", "Executive Producer");
        AddCrew(r, "Müzik", 2, "Original Music Composer");
        AddProviders(r);
    }

    private void Add(string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            Rows.Add((label, value));
        }
    }

    private void AddVotes(JsonElement r)
    {
        if (r.TryGetProperty("vote_average", out var avg) && avg.TryGetDouble(out var v) && v > 0 && Int(r, "vote_count") is > 0 and var votes)
        {
            Add("TMDb puanı", v.ToString("0.0", Turkish) + " / 10 (" + votes.ToString("N0", Turkish) + " oy)");
        }
    }

    private void AddLanguage(JsonElement r)
    {
        var code = Str(r, "original_language");
        if (code is null or "xx")
        {
            return;
        }

        Add("Orijinal dil", code == "cn" ? "Kantonca" : InTurkish(() =>
        {
            var name = CultureInfo.GetCultureInfo(code).DisplayName;
            return name.Equals(code, StringComparison.OrdinalIgnoreCase) || name.Contains('(', StringComparison.Ordinal) ? null : name;
        }));
    }

    private void AddCountries(JsonElement r)
    {
        var names = Items(r, "production_countries")
            .Select(c => Str(c, "iso_3166_1") is { } iso ? CountryName(iso) ?? Str(c, "name") : null)
            .Where(n => !string.IsNullOrEmpty(n))
            .Take(4)
            .ToList();
        Add(names.Count > 1 ? "Yapım ülkeleri" : "Yapım ülkesi", string.Join(", ", names));
    }

    /// <summary>RegionInfo.DisplayName Turkce vermiyor; "tr-GB" kulturunun adindan alinir: "Türkçe (Birleşik Krallık)".</summary>
    private static string? CountryName(string iso) => InTurkish(() =>
    {
        var name = CultureInfo.GetCultureInfo("tr-" + iso).DisplayName;
        var at = name.IndexOf('(', StringComparison.Ordinal);
        return at > 0 && name.EndsWith(')') ? name[(at + 1)..^1] : null;
    });

    private void AddCrew(JsonElement r, string label, int max, params string[] jobs)
    {
        if (!r.TryGetProperty("credits", out var credits))
        {
            return;
        }

        var names = Items(credits, "crew")
            .Where(c => jobs.Contains(Str(c, "job"), StringComparer.Ordinal))
            .Select(c => Str(c, "name"))
            .Where(n => !string.IsNullOrEmpty(n) && !Naming.HasNonLatin(n))
            .Distinct()
            .Take(max);
        Add(label, string.Join(", ", names));
    }

    /// <summary>Abonelikle ya da ucretsiz izlenebildigi yerler (kaynak: JustWatch, TMDb uzerinden); adres simdilik TMDb'nin izleme sayfasi.</summary>
    private void AddProviders(JsonElement r)
    {
        if (!r.TryGetProperty("watch/providers", out var w) || !w.TryGetProperty("results", out var all) || !all.TryGetProperty(Country, out var here))
        {
            return;
        }

        var page = Str(here, "link") is { } link && link.StartsWith("https://www.themoviedb.org/", StringComparison.Ordinal) ? link : null;
        foreach (var p in new[] { "flatrate", "free", "ads" }.SelectMany(k => Items(here, k)))
        {
            if (Providers.Count < 6 && Int(p, "provider_id") is { } id && Str(p, "provider_name") is { } name && Providers.All(x => x.Id != id))
            {
                Providers.Add(new Provider(id, name, Str(p, "logo_path"), page));
            }
        }
    }

    /// <summary>Sinema, dijital ve disk tarihleri: Turkiye'ninki, yoksa ABD'ninki (en erken tarih).</summary>
    private static (string? Theater, string? Digital, string? Disc) ReleaseDates(JsonElement r)
    {
        var dates = new Dictionary<int, string>();
        if (r.TryGetProperty("release_dates", out var rd))
        {
            foreach (var country in new[] { Country, "US" })
            {
                foreach (var group in Items(rd, "results").Where(x => Str(x, "iso_3166_1") == country).SelectMany(x => Items(x, "release_dates"))
                    .Select(x => (Type: Int(x, "type") switch { 2 or 3 => 3, 4 => 4, 5 => 5, _ => 0 }, Date: Str(x, "release_date")))
                    .Where(x => x.Type > 0 && x.Date is { Length: >= 10 })
                    .GroupBy(x => x.Type))
                {
                    dates.TryAdd(group.Key, group.Select(x => x.Date![..10]).Min(StringComparer.Ordinal)!);
                }
            }
        }

        return (dates.GetValueOrDefault(3), dates.GetValueOrDefault(4), dates.GetValueOrDefault(5));
    }

    private static string? Episode(JsonElement e) =>
        Int(e, "season_number") is { } s && Int(e, "episode_number") is { } n
            ? $"{s}. sezon {n}. bölüm" + (Date(Str(e, "air_date")) is { } d ? " (" + d + ")" : string.Empty)
            : null;

    private static string? Date(string? iso) =>
        DateTime.TryParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToString("d MMMM yyyy", Turkish) : null;

    private static string? Money(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 1000 ? n.ToString("N0", Turkish) + " $" : null;

    /// <summary>Dil ve ulke adlari .NET'te arayuz diline gore gelir.</summary>
    private static string? InTurkish(Func<string?> get)
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = Turkish;
            return get();
        }
        catch (ArgumentException)
        {
            return null;
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    private static IEnumerable<Title> Titles(JsonElement r, string name)
    {
        foreach (var x in Items(r, name))
        {
            if (Int(x, "id") is { } id && Str(x, "title") is { } title)
            {
                yield return new Title(id.ToString(CultureInfo.InvariantCulture), title, Str(x, "release_date"), Str(x, "poster_path"));
            }
        }
    }

    private static string Names(JsonElement r, string list, int max) =>
        string.Join(", ", Items(r, list).Select(x => Str(x, "name")).Where(n => !string.IsNullOrEmpty(n) && !Naming.HasNonLatin(n)).Distinct().Take(max));

    private static IEnumerable<JsonElement> Items(JsonElement r, string name) =>
        r.ValueKind == JsonValueKind.Object && r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static int? Int(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static string? Str(JsonElement r, string name) =>
        r.ValueKind == JsonValueKind.Object && r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()?.Trim() is { Length: > 0 } s ? s : null;
}
