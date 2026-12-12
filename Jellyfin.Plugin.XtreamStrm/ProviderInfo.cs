using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Saglayicinin film/dizi kunyesi: dizide get_series listesinden (ek istek yok), filmde get_vod_info'dan
/// (film basina bir istek; yalnizca Jellyfin'de bilgisi olmayan filmler icin, bir kez). Filmlerinki
/// vod-info.json dosyasinda saklanir (film stream_id -> kunye).
/// </summary>
public sealed partial class ProviderInfo
{
    public string? Plot { get; set; }

    public List<string>? Genres { get; set; }

    public List<string>? Cast { get; set; }

    public List<string>? Directors { get; set; }

    public string? Country { get; set; }

    /// <summary>Cikis tarihi (yyyy-MM-dd).</summary>
    public string? Released { get; set; }

    /// <summary>YouTube video kimligi.</summary>
    public string? Trailer { get; set; }

    public string? Poster { get; set; }

    public string? Backdrop { get; set; }

    public float? Rating { get; set; }

    public int? Minutes { get; set; }

    public string? Tmdb { get; set; }

    /// <summary>Saglayiciya soruldugu an (Unix saniyesi; yalnizca filmlerde).</summary>
    public long At { get; set; }

    /// <summary>Sure disinda ise yarar bir bilgi var mi (bos kunye bir sure sonra yeniden sorulur).</summary>
    public bool HasText() => Plot != null || Genres != null || Cast != null || Directors != null;

    [GeneratedRegex(@"(?:^|v=|youtu\.be/|embed/)([A-Za-z0-9_-]{11})(?:$|[?&#])")]
    private static partial Regex YouTubeId();

    /// <summary>get_series kaydi ya da get_vod_info "info" bolumu.</summary>
    public static ProviderInfo From(JsonElement el)
    {
        string? S(params string[] names)
        {
            foreach (var n in names)
            {
                if (XtreamClient.Str(el, n) is { } v && v.Trim() is { Length: > 0 } t && !t.Equals("null", StringComparison.OrdinalIgnoreCase)
                    && !t.Equals("N/A", StringComparison.OrdinalIgnoreCase))
                {
                    return t;
                }
            }

            return null;
        }

        var released = S("releasedate", "releaseDate", "release_date");
        var tmdb = S("tmdb_id", "tmdb");
        return new ProviderInfo
        {
            Plot = S("plot", "description"),
            Genres = Split(S("genre"), 8),
            Cast = Split(S("cast", "actors"), 20),
            Directors = Split(S("director"), 4),
            Country = S("country"),
            Released = DateTime.TryParseExact(released, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year > 1880 ? released : null,
            Trailer = S("youtube_trailer", "trailer") is { } y && YouTubeId().Match(y) is { Success: true } m ? m.Groups[1].Value : null,
            Poster = Url(S("movie_image", "cover_big", "cover")),
            Backdrop = Url(First(el, "backdrop_path")),
            Rating = float.TryParse(S("rating"), NumberStyles.Float, CultureInfo.InvariantCulture, out var r) && r is > 0 and <= 10 ? r : null,
            Minutes = Duration(S("duration_secs"), S("episode_run_time", "runtime")),
            Tmdb = long.TryParse(tmdb, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 ? tmdb : null
        };
    }

    private static int? Duration(string? seconds, string? minutes)
    {
        var m = int.TryParse(seconds, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s >= 60 ? (int)Math.Round(s / 60.0)
            : int.TryParse(minutes, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 0;
        return m is > 0 and < 1000 ? m : null;
    }

    private static List<string>? Split(string? value, int max)
    {
        var list = value?.Split(new[] { ',', '/', ';', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(v => v.Length is > 1 and < 80)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .ToList();
        return list is { Count: > 0 } ? list : null;
    }

    private static string? Url(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) ? u.ToString() : null;

    /// <summary>Alan bir dizi ise ilk dolu ogesi, metinse kendisi.</summary>
    private static string? First(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v))
        {
            return null;
        }

        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Array => v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)),
            _ => null
        };
    }
}
