namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Canli yayinin saglayicidan art arda cok sik acilmasini engeller. Yayin acilamayinca (or. tek
/// baglantili hesapta onceki baglanti kapanmadan yenisi istenince 403) oynatici ve ffmpeg saniyede
/// birkac kez yeniden dener; saglayici (Cloudflare) bunu saldiri sayip ev IP'sini dakikalarca engeller.
/// Burada kisa surede cok fazla acma istegi gelirse, ya da sunucu uzerinden aktarirken saglayici
/// reddederse, canli yayin bir sure saglayiciya hic gitmeden 503 ile yanitlanir.
/// </summary>
public static class LiveRetryGuard
{
    /// <summary>Ayni kanal bu sure icinde bu kadar kez acilirsa bekleme baslar.</summary>
    private static readonly TimeSpan StreamWindow = TimeSpan.FromSeconds(30);
    private const int StreamLimit = 6;

    /// <summary>Tum kanallar toplami icin sinir.</summary>
    private static readonly TimeSpan GlobalWindow = TimeSpan.FromSeconds(60);
    private const int GlobalLimit = 15;

    /// <summary>Cok sik istekten sonraki bekleme.</summary>
    private static readonly TimeSpan BurstPause = TimeSpan.FromSeconds(90);

    /// <summary>Saglayici reddettikten (403/429/509...) sonraki bekleme.</summary>
    private static readonly TimeSpan RefusedPause = TimeSpan.FromMinutes(3);

    private static readonly object Gate = new();
    private static readonly Queue<DateTime> GlobalOpens = new();
    private static readonly Dictionary<string, Queue<DateTime>> StreamOpens = new(StringComparer.Ordinal);
    private static DateTime _blockedUntil = DateTime.MinValue;

    /// <summary>
    /// Bir canli yayin acma istegini kaydeder. Bekleme suruyorsa (ya da bu istekle siniri asildiysa)
    /// kalan sureyi dondurur; o zaman istek saglayiciya gonderilmemelidir.
    /// </summary>
    public static TimeSpan? TryOpen(string streamId, out bool justBlocked)
    {
        justBlocked = false;
        var now = DateTime.UtcNow;
        lock (Gate)
        {
            if (now < _blockedUntil)
            {
                return _blockedUntil - now;
            }

            Trim(GlobalOpens, now - GlobalWindow);
            if (!StreamOpens.TryGetValue(streamId, out var opens))
            {
                StreamOpens[streamId] = opens = new Queue<DateTime>();
            }

            Trim(opens, now - StreamWindow);
            if (opens.Count >= StreamLimit || GlobalOpens.Count >= GlobalLimit)
            {
                _blockedUntil = now + BurstPause;
                justBlocked = true;
                GlobalOpens.Clear();
                StreamOpens.Clear();
                return BurstPause;
            }

            opens.Enqueue(now);
            GlobalOpens.Enqueue(now);

            // Eski kanallarin kayitlari birikmesin.
            if (StreamOpens.Count > 200)
            {
                foreach (var key in StreamOpens.Where(kv => kv.Value.Count == 0 || kv.Value.Peek() < now - StreamWindow).Select(kv => kv.Key).ToList())
                {
                    StreamOpens.Remove(key);
                }
            }

            return null;
        }
    }

    /// <summary>Saglayici canli yayini reddetti: bir sure yeniden denenmez.</summary>
    public static void Refused()
    {
        lock (Gate)
        {
            var until = DateTime.UtcNow + RefusedPause;
            if (until > _blockedUntil)
            {
                _blockedUntil = until;
            }
        }
    }

    /// <summary>Saglayicinin "cok fazla istek / baglanti siniri / engel" yanitlari.</summary>
    public static bool IsRefusal(int status) => status is 403 or 429 or 456 or 458 or 509;

    private static void Trim(Queue<DateTime> q, DateTime before)
    {
        while (q.Count > 0 && q.Peek() < before)
        {
            q.Dequeue();
        }
    }
}
