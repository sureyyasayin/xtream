using System.Globalization;
using System.Text;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Kutuphanedeki filmlerin ya da dizilerin dizini: yol -> kimlik, aranacak adlar, TMDb kimligi -> kimlik.
/// Binlerce ogede tek tek sorulmasin diye 10 dakika (ya da katalog yenilenene dek) bellekte tutulur.
/// </summary>
internal sealed record LibraryIndex(
    DateTime At,
    DateTime Stamp,
    Dictionary<string, Guid> Map,
    List<(Guid Id, string Name, string Text)> Names,
    Dictionary<string, List<Guid>> Tmdb)
{
    private static readonly Dictionary<BaseItemKind, LibraryIndex> Indexes = new();
    private static readonly object IndexLock = new();
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    public static LibraryIndex Get(ILibraryManager libraryManager, BaseItemKind type)
    {
        var stamp = CatalogStore.Stamp(type == BaseItemKind.Series ? Plugin.Instance!.SeriesCatalogPath : Plugin.Instance!.VodCatalogPath);
        lock (IndexLock)
        {
            if (Indexes.TryGetValue(type, out var c) && c.Stamp == stamp && DateTime.UtcNow - c.At < MaxAge)
            {
                return c;
            }

            var map = new Dictionary<string, Guid>(StringComparer.Ordinal);
            var names = new List<(Guid Id, string Name, string Text)>();
            var tmdb = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
            foreach (var item in libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { type },
                Recursive = true,
                DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false, Fields = new[] { ItemFields.ProviderIds } }
            }))
            {
                if (!string.IsNullOrEmpty(item.Path))
                {
                    map[item.Path] = item.Id;
                }

                var name = Fold(item.Name);
                var original = Fold(item.OriginalTitle);
                names.Add((item.Id, name, original.Length == 0 || original == name ? name : name + " " + original));

                if (item.GetProviderId(MetadataProvider.Tmdb) is { Length: > 0 } id)
                {
                    if (!tmdb.TryGetValue(id, out var list))
                    {
                        tmdb[id] = list = new List<Guid>();
                    }

                    list.Add(item.Id);
                }
            }

            return Indexes[type] = new LibraryIndex(DateTime.UtcNow, stamp, map, names, tmdb);
        }
    }

    /// <summary>Buyuk/kucuk harf, Turkce harf ve aksan farki olmadan karsilastirmak icin sade metin.</summary>
    public static string Fold(string? value)
    {
        var sb = new StringBuilder();
        foreach (var c in (value ?? string.Empty).Replace('İ', 'i').Replace('I', 'i').Replace('ı', 'i').ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}
