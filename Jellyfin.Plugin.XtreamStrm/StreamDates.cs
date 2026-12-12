using System.Text.Json;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Yayin numarasindan (stream_id) saglayiciya eklenme tarihi. Xtream panelleri film ve bolumleri ayni sayactan
/// numaralandirir ama bolumlerin tarihini toplu vermez; film listesindeki numara -> tarih esi bolumlere uygulanir.
/// Ek istek gerekmez. Numaralari tarih sirasinda olmayan saglayicida kullanilmaz (null doner).
/// </summary>
internal sealed class StreamDates
{
    private const int MinPoints = 50;
    private const long Day = 86400;

    private readonly long[] _ids;
    private readonly long[] _times;

    private StreamDates(long[] ids, long[] times)
    {
        _ids = ids;
        _times = times;
    }

    public static StreamDates? From(JsonElement list)
    {
        var points = new SortedDictionary<long, long>();
        foreach (var el in list.EnumerateArray())
        {
            if (Number(XtreamClient.Str(el, "stream_id")) is { } id && Number(XtreamClient.Str(el, "added")) is { } at)
            {
                points[id] = at;
            }
        }

        return From(points);
    }

    public static StreamDates? From(SortedDictionary<long, long> points)
    {
        var ids = points.Keys.ToArray();
        var times = points.Values.ToArray();
        var backwards = 0;
        for (var i = 1; i < times.Length; i++)
        {
            if (times[i] < times[i - 1] - Day)
            {
                backwards++;
            }
        }

        return ids.Length >= MinPoints && backwards <= ids.Length / 50 ? new StreamDates(ids, times) : null;
    }

    /// <summary>Numaranin eklendigi an (Unix saniyesi): iki yanindaki filmlerin tarihleri arasinda.</summary>
    /// <param name="id">Yayin numarasi.</param>
    /// <param name="modified">Dizinin son degistigi an; araliga uyuyorsa kesin tarih odur.</param>
    public long? Of(string id, long? modified)
    {
        if (Number(id) is not { } n)
        {
            return null;
        }

        var at = Array.BinarySearch(_ids, n);
        if (at >= 0)
        {
            return _times[at];
        }

        at = ~at;
        if (at == 0)
        {
            return _times[0];
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var low = _times[at - 1];
        var high = Math.Max(low, at < _ids.Length ? _times[at] : now);
        if (modified >= low && modified <= high)
        {
            return modified;
        }

        return at < _ids.Length
            ? low + (long)((high - low) * ((double)(n - _ids[at - 1]) / (_ids[at] - _ids[at - 1])))
            : low;
    }

    private static long? Number(string? value) =>
        long.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
}
