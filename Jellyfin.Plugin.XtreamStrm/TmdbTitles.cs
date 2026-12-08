using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Latin disi adli (Kiril, Hangul, Cince...) film ve dizilerin Turkce, yoksa Ingilizce adini
/// dogrudan TMDb'den alir. Jellyfin'in kendi TMDb anahtari kullanilir (ayri anahtar gerekmez).
///
/// Saglayicinin verdigi TMDb kimligi once denenir; kimligin ozgun adi saglayici adiyla uyusmazsa
/// (yanlis eslesme, or. 악마판사 -> "The Way of the Househusband") ad + yil ile TMDb'de aranir.
/// Her film/dizi icin sonuc bir kez alinir ve manifest'e yazilir.
/// </summary>
public sealed partial class TmdbTitles
{
    private const string BaseUrl = "https://api.themoviedb.org/3/";

    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly string? _apiKey;
    private DateTime _last = DateTime.MinValue;

    public TmdbTitles(HttpClient http, ILogger logger)
    {
        _http = http;
        _logger = logger;
        _apiKey = ResolveApiKey();
    }

    /// <summary>Jellyfin'in TMDb anahtari bulunabildi mi.</summary>
    public bool Available => _apiKey != null;

    /// <summary>TMDb'ye bu turda ulasilamadi mi (ulasilamazsa sonuc kaydedilmez, sonra yeniden denenir).</summary>
    public bool Failed { get; private set; }

    [GeneratedRegex(@"\s*\((?:19|20)\d{2}\)\s*$")]
    private static partial Regex TrailingYear();

    /// <summary>Latin alfabeli ad ve TMDb kimligi; bulunamazsa null.</summary>
    public async Task<(string Title, string TmdbId)?> FindAsync(bool tv, string name, string? year, string? tmdbId, CancellationToken ct)
    {
        var kind = tv ? "tv" : "movie";
        var query = TrailingYear().Replace(name, string.Empty).Trim();
        var y = Naming.NormalizeYear(year);

        JsonElement? byId = null;
        if (long.TryParse(tmdbId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0)
        {
            byId = await GetAsync(kind + "/" + id.ToString(CultureInfo.InvariantCulture) + "?language=tr-TR", ct).ConfigureAwait(false);
            if (byId is { } d && SameTitle(d, tv, query))
            {
                return await PickAsync(kind, d, tv, ct).ConfigureAwait(false);
            }
        }

        if (query.Length > 0)
        {
            var yearParam = y == null ? string.Empty : (tv ? "&first_air_date_year=" : "&year=") + y;
            var found = await SearchAsync(kind, query, yearParam, ct).ConfigureAwait(false);
            if (found == null && y != null)
            {
                found = await SearchAsync(kind, query, string.Empty, ct).ConfigureAwait(false);
            }

            if (found is { } f)
            {
                return await PickAsync(kind, f, tv, ct).ConfigureAwait(false);
            }
        }

        // Arama bir sey bulamadiysa saglayicinin kimligine guvenilir.
        return byId is { } b ? await PickAsync(kind, b, tv, ct).ConfigureAwait(false) : null;
    }

    /// <summary>
    /// Adinda " - " ile eklenmis parca olan film/dizinin TMDb kimligi (or. "Dune - Çöl Gezegeni - Bölüm Bir (2021)",
    /// "Çılgın Sürücü - Stuber"). Sirayla "A: B", ilk parca, son parca ve aradaki parcalar aranir; yil varsa
    /// yil suzgeciyle. Bulunan kaydin adi aranan parcayla tutmalidir (yil yoksa birebir).
    /// </summary>
    public async Task<string?> FindIdBySegmentsAsync(bool tv, string name, string? year, CancellationToken ct)
    {
        var kind = tv ? "tv" : "movie";
        var yearMatch = TrailingYear().Match(name);
        var query = TrailingYear().Replace(name, string.Empty).Trim();
        var y = Naming.NormalizeYear(year) ?? (yearMatch.Success ? Naming.NormalizeYear(yearMatch.Value.Trim(' ', '(', ')')) : null);
        var parts = query.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        var variants = new List<string> { string.Join(": ", parts), parts[0], parts[^1] };
        if (parts.Length > 2)
        {
            variants.Add(parts[0] + ": " + parts[1]);
            variants.AddRange(parts[1..^1]);
        }

        var yearParam = y == null ? string.Empty : (tv ? "&first_air_date_year=" : "&year=") + y;
        foreach (var v in variants.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var n = Normalize(v);
            if (n.Count(char.IsLetter) < 3)
            {
                continue; // "1 & 2", "II" gibi parcalar tek basina aranmaz
            }

            if (await SearchAsync(kind, v, yearParam, ct).ConfigureAwait(false) is { } found
                && Similar(found, tv, n, y != null)
                && found.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var id) && id > 0)
            {
                return id.ToString(CultureInfo.InvariantCulture);
            }

            if (Failed)
            {
                return null;
            }
        }

        return null;
    }

    private static bool Similar(JsonElement item, bool tv, string normalizedQuery, bool loose)
    {
        foreach (var key in tv ? new[] { "name", "original_name" } : new[] { "title", "original_title" })
        {
            var n = Normalize(Str(item, key) ?? string.Empty);
            if (n.Length == 0)
            {
                continue;
            }

            if (n == normalizedQuery
                || (loose && Math.Min(n.Length, normalizedQuery.Length) >= 4
                    && (n.Contains(normalizedQuery, StringComparison.Ordinal) || normalizedQuery.Contains(n, StringComparison.Ordinal))))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<JsonElement?> SearchAsync(string kind, string query, string yearParam, CancellationToken ct)
    {
        var res = await GetAsync("search/" + kind + "?language=tr-TR&query=" + Uri.EscapeDataString(query) + yearParam, ct).ConfigureAwait(false);
        if (res is { } r && r.TryGetProperty("results", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                return item;
            }
        }

        return null;
    }

    /// <summary>Turkce ad Latin ise o, degilse (TMDb ceviri yoksa ozgun adi dondurur) Ingilizce ad.</summary>
    private async Task<(string Title, string TmdbId)?> PickAsync(string kind, JsonElement item, bool tv, CancellationToken ct)
    {
        if (!item.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id) || id <= 0)
        {
            return null;
        }

        var tmdbId = id.ToString(CultureInfo.InvariantCulture);
        var title = Str(item, tv ? "name" : "title");
        if (IsUsable(title))
        {
            return (title!, tmdbId);
        }

        var en = await GetAsync(kind + "/" + tmdbId + "?language=en-US", ct).ConfigureAwait(false);
        if (en is { } e)
        {
            title = Str(e, tv ? "name" : "title");
            if (IsUsable(title))
            {
                return (title!, tmdbId);
            }
        }

        var original = Str(item, tv ? "original_name" : "original_title");
        return IsUsable(original) ? (original!, tmdbId) : null;
    }

    private static bool IsUsable(string? title) =>
        !string.IsNullOrWhiteSpace(title) && title.Any(char.IsLetter) && !Naming.HasNonLatin(title);

    /// <summary>TMDb kaydinin ozgun ya da Turkce adi saglayici adiyla ayni mi.</summary>
    private static bool SameTitle(JsonElement item, bool tv, string query)
    {
        var q = Normalize(query);
        if (q.Length == 0)
        {
            return true;
        }

        foreach (var key in tv ? new[] { "original_name", "name" } : new[] { "original_title", "title" })
        {
            var n = Normalize(Str(item, key) ?? string.Empty);
            if (n.Length > 0 && (n == q || n.Contains(q, StringComparison.Ordinal) || q.Contains(n, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s.Normalize(NormalizationForm.FormKC))
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }

    private static string? Str(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;

    private async Task<JsonElement?> GetAsync(string path, CancellationToken ct)
    {
        if (Failed || _apiKey == null)
        {
            return null;
        }

        // TMDb sinirina (saniyede ~40 istek) uzak kalmak icin istekler arasi kisa bekleme.
        var wait = _last.AddMilliseconds(250) - DateTime.UtcNow;
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, ct).ConfigureAwait(false);
        }

        _last = DateTime.UtcNow;
        try
        {
            var sep = path.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            using var resp = await _http.GetAsync(BaseUrl + path + sep + "api_key=" + _apiKey, ct).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!resp.IsSuccessStatusCode)
            {
                Failed = true;
                _logger.LogWarning("Xtream STRM: TMDb istegi basarisiz ({Status}); Latin adlar sonraki senkronizasyonda yeniden denenecek.", (int)resp.StatusCode);
                return null;
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Failed = true;
            _logger.LogWarning("Xtream STRM: TMDb'ye ulasilamadi: {Error}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Jellyfin'in TMDb eklentisindeki anahtar: kullanicinin kendi anahtari, yoksa Jellyfin'in yerlesik anahtari.
    /// Bu depoya anahtar yazilmaz; bulunamazsa TMDb kullanilmaz.
    /// </summary>
    private static string? ResolveApiKey()
    {
        try
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.GetName().Name != "MediaBrowser.Providers")
                {
                    continue;
                }

                var plugin = asm.GetType("MediaBrowser.Providers.Plugins.Tmdb.Plugin");
                var instance = plugin?.GetProperty("Instance")?.GetValue(null);
                var config = instance?.GetType().GetProperty("Configuration")?.GetValue(instance);
                if (config?.GetType().GetProperty("TmdbApiKey")?.GetValue(config) is string own && own.Trim().Length > 0)
                {
                    return own.Trim();
                }

                if (asm.GetType("MediaBrowser.Providers.Plugins.Tmdb.TmdbUtils")?.GetField("ApiKey")?.GetRawConstantValue() is string key && key.Length > 0)
                {
                    return key;
                }
            }
        }
        catch (Exception)
        {
            // Yansima basarisizsa TMDb kullanilmaz; Jellyfin kutuphanesindeki ad denenir.
        }

        return null;
    }
}
