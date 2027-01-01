using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Canli kanal saglayicida acilmiyorsa (403 vb.) ayni kanalin yedek ya da baska kalitedeki surumune
/// gecer (TARIH TV UHD -> TARIH TV HD) ve izleyen cihaza mesaj gosterir.
///
/// Saglayicinin yalnizca ilk adimi yoklanir: /live/... adresi ya yayin sunucusuna yonlendirir (302,
/// yayin acilmaz) ya da reddeder (403). Yoklama PlaybackInfo aninda yapilir (LiveDirectPlayMiddleware);
/// cihaz secilen kanali yine dogrudan saglayicidan acar. Yoklamanin verdigi yayin sunucusu adresi
/// cihaza verilmez ve yayin sunucudan gecirilmez: ikisinde de LG TV yayini 15-25 sn sonra kapatti.
/// Yedek adaylari kullanicinin sectigi kanallardan (live.m3u) ad eslesmesiyle bulunur.
/// </summary>
public static partial class LiveFallback
{
    /// <summary>Reddedilen kanal bu sure yoklanmadan dogrudan yedege gecilir.</summary>
    private static readonly TimeSpan RefusedFor = TimeSpan.FromSeconds(90);

    /// <summary>Bir kanal icin en fazla bu kadar yedek denenir (saglayiciya fazla istek gitmesin).</summary>
    private const int MaxFallbacks = 3;

    private static readonly HttpClient Probe = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(6)
    };

    /// <summary>Acildigi gorulen kanal bu sure yeniden yoklanmaz (istemci PlaybackInfo'yu art arda isteyebilir).</summary>
    private static readonly TimeSpan OkFor = TimeSpan.FromSeconds(20);

    private static readonly ConcurrentDictionary<string, DateTime> RefusedUntil = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTime> OkUntil = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, (string DeviceId, DateTime At)> Requests = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTime> LastMessage = new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<(string Id, DateTime At)> RecentRefusals = new();

    private static readonly HashSet<string> QualityWords = new(StringComparer.Ordinal)
    {
        "UHD", "FHD", "HD", "SD", "4K", "8K", "2160P", "1080P", "720P", "HEVC", "H265", "H264", "HDR", "RAW", "YEDEK", "BACKUP", "FPS"
    };

    /// <summary>Sonuc: oynatilacak kanal ve adres; yedege gecildiyse ya da hic acilmadiysa mesaj bilgisi.</summary>
    /// <param name="Note">Cihaza gosterilecek hazir mesaj (yedek hesaba gecildiyse).</param>
    public sealed record Result(string StreamId, string Url, string? Location, string? OriginalName, string? FallbackName, bool Failed, bool ProviderBusy, string? Note = null);

    [GeneratedRegex(@"[\(\[][^\)\]]*[\)\]]")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"[^A-Z0-9]+")]
    private static partial Regex NonAlnum();

    /// <summary>Cihazin hangi kanali istedigini kaydeder (PlaybackInfo); mesaj dogru cihaza gitsin.</summary>
    public static void NoteRequest(string streamId, string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        var now = DateTime.UtcNow;
        Requests[streamId] = (deviceId, now);
        if (Requests.Count > 200)
        {
            foreach (var key in Requests.Where(kv => kv.Value.At < now.AddMinutes(-5)).Select(kv => kv.Key).ToList())
            {
                Requests.TryRemove(key, out _);
            }
        }
    }

    /// <summary>
    /// Kanali yoklar; reddedilirse yedeklerini dener. Yedek hesap girilmisse: ana hesap doluysa (baska cihaz
    /// izliyor) ana hesaba hic baglanilmadan, ana hesapta hicbir surum acilmazsa en son yedek hesaba gecilir.
    /// </summary>
    public static async Task<Result> ResolveAsync(XtreamClient client, string streamId, string ext, string? userAgent, ILogger logger, CancellationToken ct, string? deviceId = null)
    {
        var entries = Candidates();
        var original = entries.FirstOrDefault(e => e.StreamId == streamId);
        var tried = new List<string>();
        var now = DateTime.UtcNow;
        var cfg = Plugin.Instance?.Configuration;

        async Task<Result?> Backup(bool primaryFailed)
        {
            if (cfg == null)
            {
                return null;
            }

            try
            {
                var b = await BackupAccounts.ChooseLiveAsync(cfg, original?.Name, ext, deviceId, primaryFailed, logger, ct, streamId).ConfigureAwait(false);
                return b == null ? null : new Result(streamId, b.Url, null, original?.Name, b.Name, false, false, b.Note);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Xtream STRM: yedek hesap secilemedi: {Error}", ex.Message);
                return null;
            }
        }

        if (await Backup(false).ConfigureAwait(false) is { } early)
        {
            return early;
        }

        // Kullanici "dolu" sorusunda ana hesabi secti: yoklanmaz (dolu hesapta yoklama reddedilir), adres oldugu gibi.
        if (cfg != null && BackupAccounts.PrefersPrimary(cfg))
        {
            return new Result(streamId, client.LiveUrl(streamId, ext), null, original?.Name, null, false, false);
        }

        var candidates = new List<(string Id, string? Name)> { (streamId, original?.Name) };
        if (original != null)
        {
            candidates.AddRange(FallbacksFor(original, entries).Take(MaxFallbacks).Select(e => (e.StreamId, (string?)e.Name)));
        }

        foreach (var (id, name) in candidates)
        {
            var url = client.LiveUrl(id, ext);
            if (RefusedUntil.TryGetValue(id, out var until) && until > now)
            {
                tried.Add(id);
                continue;
            }

            var probe = OkUntil.TryGetValue(id, out var okUntil) && okUntil > now
                ? (Status: 302, Location: (string?)null)
                : await ProbeAsync(url, userAgent, ct).ConfigureAwait(false);
            if (probe.Status == 0)
            {
                // Saglayiciya ulasilamadi: yedek hesap varsa o, yoksa eski davranis (adres oldugu gibi verilir).
                if (await Backup(true).ConfigureAwait(false) is { } unreachable)
                {
                    return unreachable;
                }

                return new Result(id, url, null, original?.Name, id == streamId ? null : name, false, false);
            }

            if (probe.Status < 400)
            {
                RefusedUntil.TryRemove(id, out _);
                OkUntil[id] = now + OkFor;
                if (OkUntil.Count > 200)
                {
                    foreach (var key in OkUntil.Where(kv => kv.Value < now).Select(kv => kv.Key).ToList())
                    {
                        OkUntil.TryRemove(key, out _);
                    }
                }

                if (id != streamId)
                {
                    logger.LogWarning(
                        "Xtream STRM: {Original} saglayicida acilmiyor; yedek {Fallback} aciliyor.",
                        original?.Name ?? streamId,
                        name);
                }

                return new Result(id, url, probe.Location, original?.Name, id == streamId ? null : name, false, false);
            }

            logger.LogWarning("Xtream STRM: saglayici {Name} kanalini reddetti ({Status}).", name ?? id, probe.Status);
            RefusedUntil[id] = now + RefusedFor;
            RecentRefusals.Enqueue((id, now));
            tried.Add(id);
        }

        // Ana hesapta hicbiri acilmadi: yedek hesaplar.
        if (await Backup(true).ConfigureAwait(false) is { } fromBackup)
        {
            return fromBackup;
        }

        // Hicbiri acilmadi. Son bir dakikada baska kanallar da reddedildiyse saglayici kisa sureligine
        // tum kanallari durdurmus olabilir (cok hizli kanal degistirme).
        while (RecentRefusals.TryPeek(out var r) && r.At < now.AddSeconds(-60))
        {
            RecentRefusals.TryDequeue(out _);
        }

        var otherChannels = RecentRefusals.Select(r => r.Id).Where(id => !tried.Contains(id)).Distinct().Count();
        return new Result(streamId, client.LiveUrl(streamId, ext), null, original?.Name, null, true, otherChannels >= 1);
    }

    /// <summary>Secili kanallar, ardindan senkronizasyonun kaydettigi diger surumler (live-fallbacks.json).</summary>
    private static List<XtreamLiveChannel.Entry> Candidates()
    {
        var list = new List<XtreamLiveChannel.Entry>(XtreamLiveChannel.Entries());
        var path = Plugin.Instance?.LiveFallbacksPath;
        if (path != null)
        {
            var seen = new HashSet<string>(list.Select(e => e.StreamId), StringComparer.Ordinal);
            foreach (var o in CatalogStore.Load<List<LiveTvSync.LiveFallbackChannel>>(path))
            {
                if (seen.Add(o.Id))
                {
                    list.Add(new XtreamLiveChannel.Entry(string.Empty, o.Id, "ts", 0, o.Name, string.Empty, null));
                }
            }
        }

        return list;
    }

    /// <summary>Ayni kanalin diger surumleri: once ayni kalitede yedek, sonra bir alt kalite, sonra ust kalite.</summary>
    internal static IEnumerable<XtreamLiveChannel.Entry> FallbacksFor(XtreamLiveChannel.Entry original, IReadOnlyList<XtreamLiveChannel.Entry> entries)
    {
        var (key, rank) = Parse(original.Name);
        if (key.Length == 0)
        {
            return Enumerable.Empty<XtreamLiveChannel.Entry>();
        }

        return entries
            .Where(e => e.StreamId != original.StreamId)
            .Select(e => (Entry: e, P: Parse(e.Name)))
            .Where(x => x.P.Key == key)
            .DistinctBy(x => x.Entry.StreamId)
            .OrderBy(x => OnlyWhenLive(x.Entry.Name) ? 1 : 0)
            .ThenBy(x => x.Entry.ItemId.Length == 0 ? 1 : 0)
            .ThenBy(x => x.P.Rank == rank ? 0 : x.P.Rank > rank ? x.P.Rank - rank : 10 + rank - x.P.Rank)
            .Select(x => x.Entry);
    }

    /// <summary>Kanal adindan kalite/yedek sozcukleri atilmis anahtar ve kalite sirasi (0 = 4K/UHD ... 4 = SD).</summary>
    internal static (string Key, int Rank) Parse(string name)
    {
        var s = RemoveDiacritics(name.ToUpperInvariant());
        s = Brackets().Replace(s, " ");
        var tokens = NonAlnum().Split(s).Where(t => t.Length > 0).ToList();

        var rank = 3;
        if (tokens.Any(t => t is "UHD" or "4K" or "8K" or "2160P"))
        {
            rank = 0;
        }
        else if (tokens.Any(t => t is "FHD" or "1080P"))
        {
            rank = 1;
        }
        else if (tokens.Any(t => t is "HD" or "720P"))
        {
            rank = 2;
        }
        else if (tokens.Contains("SD"))
        {
            rank = 4;
        }

        var kept = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            // "50 FPS" gibi kare hizi bilgisi de atilir.
            if (QualityWords.Contains(tokens[i]) || (i + 1 < tokens.Count && tokens[i + 1] == "FPS" && tokens[i].All(char.IsAsciiDigit)))
            {
                continue;
            }

            kept.Add(tokens[i]);
        }

        return (string.Join(' ', kept), rank);
    }

    /// <summary>"(SADECE MAC ZAMANI AKTIF)" gibi kanallar cogu zaman kapalidir; yedek olarak sona birakilir.</summary>
    private static bool OnlyWhenLive(string name) => name.Contains("AKTIF", StringComparison.OrdinalIgnoreCase) || name.Contains("AKTİF", StringComparison.OrdinalIgnoreCase);

    private static string RemoveDiacritics(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(c);
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>Yalnizca ilk adimi ister. Durum 0 = ulasilamadi.</summary>
    private static async Task<(int Status, string? Location)> ProbeAsync(string url, string? userAgent, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrWhiteSpace(userAgent) ? XtreamClient.UserAgent : userAgent);
        try
        {
            // Yanit basliklari gelince baglanti kapatilir; saglayici yayini dogrudan verse bile okunmaz.
            using var resp = await Probe.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var status = (int)resp.StatusCode;
            string? location = null;
            if (status is >= 300 and < 400 && resp.Headers.Location is { } loc)
            {
                location = (loc.IsAbsoluteUri ? loc : new Uri(new Uri(url), loc)).AbsoluteUri;
            }

            return (status, location);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return (0, null);
        }
    }

    /// <summary>Kanali isteyen cihaza (yoksa ayni adresten bagli cihazlara) kisa mesaj gosterir.</summary>
    public static void Notify(ISessionManager sessionManager, string requestedStreamId, IPAddress? clientIp, string text, ILogger logger, TimeSpan delay)
    {
        if (Plugin.Instance?.Configuration.ShowSwitchMessages == false)
        {
            return;
        }

        var now = DateTime.UtcNow;
        string? deviceId = Requests.TryGetValue(requestedStreamId, out var r) && r.At > now.AddMinutes(-2) ? r.DeviceId : null;
        var ip = clientIp is { IsIPv4MappedToIPv6: true } ? clientIp.MapToIPv4() : clientIp;

        var sessions = sessionManager.Sessions
            .Where(s => deviceId != null
                ? string.Equals(s.DeviceId, deviceId, StringComparison.Ordinal)
                : ip != null && IPAddress.TryParse(s.RemoteEndPoint, out var sip) && (sip.IsIPv4MappedToIPv6 ? sip.MapToIPv4() : sip).Equals(ip))
            .Where(s => s.SupportedCommands.Contains(GeneralCommandType.DisplayMessage))
            .ToList();

        foreach (var session in sessions)
        {
            // Oynatici ayni kanali birkac kez isteyebilir; ayni mesaj 20 sn icinde tekrar gosterilmez.
            var key = session.Id + "|" + text;
            if (LastMessage.TryGetValue(key, out var last) && last > now.AddSeconds(-20))
            {
                continue;
            }

            LastMessage[key] = now;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    await sessionManager.SendMessageCommand(
                        null,
                        session.Id,
                        new MessageCommand { Header = "Xtream", Text = text, TimeoutMs = 8000 },
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogDebug("Xtream STRM: mesaj gonderilemedi: {Error}", ex.Message);
                }
            });
        }

        if (LastMessage.Count > 200)
        {
            foreach (var k in LastMessage.Where(kv => kv.Value < now.AddMinutes(-5)).Select(kv => kv.Key).ToList())
            {
                LastMessage.TryRemove(k, out _);
            }
        }
    }
}
