using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Canli kanal Jellyfin uzerinden aktarilirken (https sayfadaki tarayici) ana hesap doluysa yayin yedek
/// hesaptan gelsin diye Jellyfin'e ek bir kaynak verir. Kaynak yalnizca LiveDirectPlayMiddleware'in yedek
/// sectigi istekte gorunur (AsyncLocal); istek o kaynagi secer (mediaSourceId), Jellyfin onu kendi
/// kanal kaynagi gibi acar ve yayini yedek hesabin adresinden aktarir. Ana hesaba hic baglanilmaz.
/// Kanal listesindeki (M3U) adres degistirilmez: Jellyfin kanal kimligini adresin ozetinden uretir,
/// adres degisirse kanal favorileri ve son izlenenler sifirlanir.
/// </summary>
public partial class LiveBackupSource : IMediaSourceProvider
{
    private const string IdPrefix = "xtreamyedek";

    private static readonly AsyncLocal<Pending?> Current = new();

    /// <summary>Kaynak kimligi → yedek adres (acma istegi ayri gelirse diye bir sure tutulur).</summary>
    private static readonly ConcurrentDictionary<string, (string Url, DateTime At)> Urls = new(StringComparer.Ordinal);

    private static readonly object MapLock = new();
    private static (DateTime Stamp, Dictionary<string, (string StreamId, string Name)> Map) _map = (DateTime.MinValue, new(StringComparer.OrdinalIgnoreCase));

    private sealed record Pending(Guid ItemId, string SourceId, string Url);

    [GeneratedRegex(@"/live/[^/]+/[^/]+/(\d+)\.[A-Za-z0-9]{1,5}$")]
    private static partial Regex LivePath();

    /// <summary>Bu istekte kanalin kaynagi yedek adres olsun; Jellyfin'e verilecek kaynak kimligi doner.</summary>
    internal static string Use(Guid itemId, string url)
    {
        var id = IdPrefix + Hash(url);
        var now = DateTime.UtcNow;
        Urls[id] = (url, now);
        if (Urls.Count > 50)
        {
            foreach (var key in Urls.Where(kv => kv.Value.At < now.AddMinutes(-10)).Select(kv => kv.Key).ToList())
            {
                Urls.TryRemove(key, out _);
            }
        }

        Current.Value = new Pending(itemId, id, url);
        return id;
    }

    internal static void Clear() => Current.Value = null;

    /// <summary>
    /// Jellyfin'in canli kanal ogesinden saglayicidaki kanal numarasi ve adi. Kanal kimliginin sonu M3U'daki
    /// adresin ozetidir (Jellyfin: MD5, UTF-16, Guid bicimi); liste dosyasi degisince yeniden okunur.
    /// </summary>
    internal static (string StreamId, string Name)? Channel(BaseItem item)
    {
        var external = item.ExternalId;
        var path = Plugin.Instance?.LiveM3uPath;
        if (string.IsNullOrEmpty(external) || external.Length < 32 || path == null || !File.Exists(path))
        {
            return null;
        }

        var stamp = File.GetLastWriteTimeUtc(path);
        Dictionary<string, (string StreamId, string Name)> map;
        lock (MapLock)
        {
            if (_map.Stamp != stamp)
            {
                var fresh = new Dictionary<string, (string StreamId, string Name)>(StringComparer.OrdinalIgnoreCase);
                string? name = null;
                foreach (var raw in File.ReadLines(path))
                {
                    var line = raw.Trim();
                    if (line.StartsWith("#EXTINF", StringComparison.Ordinal))
                    {
                        var comma = line.LastIndexOf(',');
                        name = comma >= 0 ? line[(comma + 1)..].Trim() : null;
                    }
                    else if (line.Length > 0 && !line.StartsWith('#'))
                    {
                        if (LivePath().Match(line) is { Success: true } m)
                        {
                            fresh[Hash(line)] = (m.Groups[1].Value, name ?? string.Empty);
                        }

                        name = null;
                    }
                }

                _map = (stamp, fresh);
            }

            map = _map.Map;
        }

        return map.TryGetValue(external[^32..], out var hit) ? hit : null;
    }

    public Task<IEnumerable<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
    {
        var p = Current.Value;
        if (p == null || p.ItemId != item.Id)
        {
            return Task.FromResult(Enumerable.Empty<MediaSourceInfo>());
        }

        var source = Source(p.SourceId, p.Url);
        source.OpenToken = p.SourceId;
        return Task.FromResult<IEnumerable<MediaSourceInfo>>(new[] { source });
    }

    public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
    {
        if (!Urls.TryGetValue(openToken, out var hit))
        {
            throw new ArgumentException("Xtream STRM: yedek hesap kaynagi artik yok.", nameof(openToken));
        }

        var stream = new BackupLiveStream(Source(openToken, hit.Url));
        stream.MediaSource.LiveStreamId = stream.UniqueId;
        return Task.FromResult<ILiveStream>(stream);
    }

    /// <summary>Jellyfin'in M3U kanal kaynagiyla ayni bicim (M3UTunerHost.CreateMediaSourceInfo), yalnizca adres yedek hesabin.</summary>
    private static MediaSourceInfo Source(string id, string url)
    {
        var source = new MediaSourceInfo
        {
            Id = id,
            Path = url,
            Protocol = MediaProtocol.Http,
            MediaStreams = new[]
            {
                new MediaStream { Type = MediaStreamType.Video, Index = -1, IsInterlaced = true },
                new MediaStream { Type = MediaStreamType.Audio, Index = -1 }
            },
            RequiresOpening = true,
            RequiresClosing = true,
            IsInfiniteStream = true,
            IsRemote = true,
            SupportsDirectPlay = false,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            IgnoreDts = true,
            RequiredHttpHeaders = new Dictionary<string, string> { ["User-Agent"] = XtreamClient.UserAgent },
            UseMostCompatibleTranscodingProfile = true,
            FallbackMaxStreamingBitrate = 30000000
        };
        source.InferTotalBitrate();
        return source;
    }

    internal static string Hash(string value) =>
        new Guid(MD5.HashData(Encoding.Unicode.GetBytes(value))).ToString("N", CultureInfo.InvariantCulture);

    /// <summary>Yayini ffmpeg adresten kendisi okur (Jellyfin'in paylasimsiz M3U yayini gibi); burada tutulan bir sey yok.</summary>
    private sealed class BackupLiveStream : ILiveStream
    {
        public BackupLiveStream(MediaSourceInfo source)
        {
            MediaSource = source;
            UniqueId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            ConsumerCount = 1;
        }

        public int ConsumerCount { get; set; }

        public string OriginalStreamId { get; set; } = string.Empty;

        public string TunerHostId => string.Empty;

        public bool EnableStreamSharing => false;

        public MediaSourceInfo MediaSource { get; set; }

        public string UniqueId { get; }

        public Task Open(CancellationToken openCancellationToken) => Task.CompletedTask;

        public Task Close() => Task.CompletedTask;

        public Stream GetStream() => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }
}
