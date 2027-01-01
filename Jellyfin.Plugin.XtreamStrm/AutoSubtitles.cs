using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Providers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Oynatilan Xtream film ve bolumune altyazi (ayar AutoSubtitles, varsayilan acik).
///
/// Jellyfin .strm oge her acildiginda (PlaybackInfo) yayini yeniden inceler ve ardindan kutuphanenin
/// "altyazi indirme dilleri" icin kendi altyazi indiricisini calistirir: o dilde metin altyazi varsa ya da
/// ("ses dili ayniysa indirme" aciksa) varsayilan ses o dildeyse hic aramaz. Indirilen altyazi ayni
/// yanitta listelenir, yani altyazi bu oynatmada hazir olur. Ancak "yalnizca tam eslesme" acikken
/// .strm icin hicbir sey bulunamaz: tam eslesme dosyanin ozetine bakar, .strm'de video dosyasi yok.
///
/// Bu kaynak yalnizca oynatma istegi sirasinda (AsyncLocal kapsam) ve yalnizca .strm icin devreye girer:
/// diger kaynaklari tam eslesme sarti olmadan arar, en uygun sonucu verir. Kutuphane taramasi ve gece
/// gorevi kapsam disindadir; altyazi hesabinin gunluk indirme hakki yalnizca gercekten acilan icerige gider.
/// </summary>
public sealed class XtreamSubtitleProvider : ISubtitleProvider, IHasOrder
{
    public const string ProviderName = "Xtream STRM (oynatirken)";

    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(6);
    private static readonly Regex CamRelease = new(@"(^|[\W_])(cam|camrip|hdcam|ts|telesync|hdts|tc|telecine)([\W_]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly IServiceProvider _services;
    private readonly ILogger<XtreamSubtitleProvider> _logger;

    public XtreamSubtitleProvider(IServiceProvider services, ILogger<XtreamSubtitleProvider> logger)
    {
        _services = services;
        _logger = logger;
    }

    public string Name => ProviderName;

    /// <summary>Diger kaynaklardan sonra sorulur (gercek dosyada tam eslesme once gelsin).</summary>
    public int Order => 1000;

    public IEnumerable<VideoContentType> SupportedMediaTypes => [VideoContentType.Movie, VideoContentType.Episode];

    public async Task<IEnumerable<RemoteSubtitleInfo>> Search(SubtitleSearchRequest request, CancellationToken cancellationToken)
    {
        if (!AutoSubtitleScope.Active
            || Plugin.Instance?.Configuration.AutoSubtitles != true
            || !request.IsAutomated
            || string.IsNullOrEmpty(request.MediaPath)
            || !request.MediaPath.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        // Dongu olmasin: ic aramada bu kaynak kapali.
        var disabled = (request.DisabledSubtitleFetchers ?? []).Append(ProviderName).ToArray();
        var inner = new SubtitleSearchRequest
        {
            Language = request.Language,
            TwoLetterISOLanguageName = request.TwoLetterISOLanguageName,
            ContentType = request.ContentType,
            MediaPath = request.MediaPath,
            SeriesName = request.SeriesName,
            Name = request.Name,
            IndexNumber = request.IndexNumber,
            IndexNumberEnd = request.IndexNumberEnd,
            ParentIndexNumber = request.ParentIndexNumber,
            ProductionYear = request.ProductionYear,
            RuntimeTicks = request.RuntimeTicks,
            ProviderIds = request.ProviderIds,
            IsPerfectMatch = false,
            SearchAllProviders = true,
            DisabledSubtitleFetchers = disabled,
            SubtitleFetcherOrder = request.SubtitleFetcherOrder ?? [],
            IsAutomated = true
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(SearchTimeout);
        RemoteSubtitleInfo[] found;
        try
        {
            found = await _services.GetRequiredService<ISubtitleManager>().SearchSubtitles(inner, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Xtream STRM: {Name} icin altyazi aramasi {Sec} sn'de bitmedi, oynatma beklemeden basliyor", request.Name, SearchTimeout.TotalSeconds);
            return [];
        }

        var list = Pick(found);
        if (list.Count == 0)
        {
            _logger.LogInformation("Xtream STRM: {Name} icin {Lang} altyazi bulunamadi", request.Name, request.Language);
        }

        return list;
    }

    public async Task<SubtitleResponse> GetSubtitles(string id, CancellationToken cancellationToken)
    {
        // id: ic aramanin verdigi "<kaynak>_<kimlik>"; indirme o kaynaga gider.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        var response = await _services.GetRequiredService<ISubtitleManager>().GetRemoteSubtitles(id, cts.Token).ConfigureAwait(false);
        _logger.LogInformation("Xtream STRM: oynatilan icerik icin {Lang} altyazi indirildi", response.Language);
        return response;
    }

    /// <summary>
    /// Sirayla: zorunlu (forced) olmayan, makine/yapay zeka cevirisi olmayan, kamera kaydi olmayan,
    /// en cok indirilen. Uygun olmayanlar yalnizca baska secenek yoksa kullanilir.
    /// </summary>
    internal static List<RemoteSubtitleInfo> Pick(IEnumerable<RemoteSubtitleInfo> found)
    {
        // Kopya ve ProviderName = bu kaynak: SubtitleManager kimligin basina saglayicinin adindan uretilen
        // oneki ekler. Ic aramanin kimligi zaten "<gercek kaynak>_<kimlik>"; ad degismezse indirme bu kaynagi
        // atlayip gercek kaynaga cift onekli kimlikle gider ve reddedilir (yalitilmis denemede goruldu).
        return found
            .Where(s => s.Forced != true)
            .OrderBy(s => s.MachineTranslated == true || s.AiTranslated == true ? 1 : 0)
            .ThenBy(s => CamRelease.IsMatch(s.Name ?? string.Empty) ? 1 : 0)
            .ThenBy(s => s.HearingImpaired == true ? 1 : 0)
            .ThenByDescending(s => s.DownloadCount ?? 0)
            .ThenByDescending(s => s.CommunityRating ?? 0)
            .Take(5)
            .Select(s => new RemoteSubtitleInfo
            {
                Id = s.Id,
                ProviderName = XtreamSubtitleProvider.ProviderName,
                Name = s.Name,
                Format = s.Format,
                Author = s.Author,
                Comment = s.ProviderName,
                ThreeLetterISOLanguageName = s.ThreeLetterISOLanguageName,
                DateCreated = s.DateCreated,
                CommunityRating = s.CommunityRating,
                FrameRate = s.FrameRate,
                DownloadCount = s.DownloadCount,
                IsHashMatch = s.IsHashMatch,
                AiTranslated = s.AiTranslated,
                MachineTranslated = s.MachineTranslated,
                Forced = s.Forced,
                HearingImpaired = s.HearingImpaired
            })
            .ToList();
    }
}

/// <summary>Altyazi kaynaginin yalnizca oynatma istegi sirasinda calismasi icin kapsam.</summary>
public static class AutoSubtitleScope
{
    private static readonly AsyncLocal<bool> Current = new();

    public static bool Active => Current.Value;

    internal static void Enter() => Current.Value = true;
}

/// <summary>
/// /Items/{id}/PlaybackInfo isteginde kapsami acar. Ilk kullanimda kutuphanede "ses dili ayniysa altyazi
/// indirme" ayarini bir kez acar: Turkce dublajli icerige bosuna altyazi inmesin (gunluk indirme hakki
/// sinirli). Kullanici sonradan kapatirsa yeniden acilmaz (kutuphane kimligi dosyaya yazilir).
/// </summary>
public partial class AutoSubtitleMiddleware
{
    private static readonly object Gate = new();
    private readonly RequestDelegate _next;
    private readonly ILogger<AutoSubtitleMiddleware> _logger;

    public AutoSubtitleMiddleware(RequestDelegate next, ILogger<AutoSubtitleMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    [GeneratedRegex(@"/Items/([0-9a-fA-F-]{32,36})/PlaybackInfo$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaybackInfoItem();

    public async Task InvokeAsync(HttpContext context, ILibraryManager libraryManager)
    {
        var request = context.Request;
        var m = PlaybackInfoItem().Match(request.Path.Value ?? string.Empty);
        if (m.Success
            && (HttpMethods.IsPost(request.Method) || HttpMethods.IsGet(request.Method))
            && Plugin.Instance?.Configuration.AutoSubtitles == true)
        {
            try
            {
                if (Guid.TryParse(m.Groups[1].Value, out var id)
                    && libraryManager.GetItemById(id) is Video { Path: { } path } video
                    && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
                {
                    AutoSubtitleScope.Enter();
                    EnsureAudioSkip(video, libraryManager);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Xtream STRM: altyazi kapsami acilamadi");
            }
        }

        await _next(context).ConfigureAwait(false);
    }

    private void EnsureAudioSkip(Video video, ILibraryManager libraryManager)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return;
        }

        foreach (var folder in libraryManager.GetCollectionFolders(video).OfType<CollectionFolder>())
        {
            var options = folder.GetLibraryOptions();
            if (options.SubtitleDownloadLanguages is not { Length: > 0 } || options.SkipSubtitlesIfAudioTrackMatches)
            {
                continue;
            }

            lock (Gate)
            {
                var file = Path.Combine(plugin.DataFolderPath, "subtitle-libraries.json");
                var done = new HashSet<string>(StringComparer.Ordinal);
                try
                {
                    if (File.Exists(file))
                    {
                        done.UnionWith(JsonSerializer.Deserialize<string[]>(File.ReadAllText(file)) ?? []);
                    }
                }
                catch (Exception)
                {
                    // bozuk dosya: yeniden yazilir
                }

                var key = folder.Id.ToString("N");
                if (!done.Add(key))
                {
                    continue;   // daha once acildi, kullanici kapatmis: dokunma
                }

                options.SkipSubtitlesIfAudioTrackMatches = true;
                folder.UpdateLibraryOptions(options);
                Directory.CreateDirectory(plugin.DataFolderPath);
                File.WriteAllText(file, JsonSerializer.Serialize(done));
                _logger.LogInformation("Xtream STRM: {Library} kutuphanesinde 'ses dili ayniysa altyazi indirme' acildi (dublajli icerige altyazi inmesin)", folder.Name);
            }
        }
    }
}
