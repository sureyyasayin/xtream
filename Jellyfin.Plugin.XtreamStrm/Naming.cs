using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>Xtream isimlerini Jellyfin'in tanidigi klasor/dosya adlarina cevirir.</summary>
public static partial class Naming
{
    [GeneratedRegex(@"^\s*(?:(?:\[[^\]]{1,12}\]|\([A-Z]{2,3}\)|[A-Z0-9]{2,4}\s*[:|])\s*)+")]
    private static partial Regex PrefixRegex();

    [GeneratedRegex(@"\((?:19|20)\d{2}\)")]
    private static partial Regex YearParenRegex();

    [GeneratedRegex(@"\s+[-–]\s*((?:19|20)\d{2})\s*$")]
    private static partial Regex YearTailRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex SpacesRegex();

    /// <returns>Base: "Film (2024)", Folder: "Film (2024) [tmdbid-123]"</returns>
    public static (string Base, string Folder) Build(string rawName, string? year, string? tmdbId, bool stripPrefixes, string? imdbId = null)
    {
        var n = rawName.Trim();
        if (stripPrefixes)
        {
            var stripped = PrefixRegex().Replace(n, string.Empty).Trim();
            if (stripped.Length > 0)
            {
                n = stripped;
            }
        }

        if (!YearParenRegex().IsMatch(n))
        {
            var m = YearTailRegex().Match(n);
            if (m.Success && m.Index > 0)
            {
                n = n[..m.Index].TrimEnd() + " (" + m.Groups[1].Value + ")";
            }
            else
            {
                var y = NormalizeYear(year);
                if (y != null)
                {
                    n += " (" + y + ")";
                }
            }
        }

        var baseName = Sanitize(n);
        if (baseName.Length == 0)
        {
            baseName = "Adsiz";
        }

        var folder = baseName;
        if (long.TryParse(tmdbId, out var id) && id > 0)
        {
            folder += " [tmdbid-" + id + "]";
        }
        else if (imdbId != null && ImdbRegex().IsMatch(imdbId))
        {
            folder += " [imdbid-" + imdbId + "]";
        }

        return (baseName, folder);
    }

    [GeneratedRegex(@"^(.*\p{L})((?:19|20)\d{2})$")]
    private static partial Regex GluedYearRegex();

    /// <summary>
    /// Yili ada bitisik yazilmis adi ayirir: "Rio2011" -> ("Rio", "2011"). Saglayici yili varsa en fazla 1 farkli
    /// olmali (or. "Blade2049" yil 2017 ise ayrilmaz); gelecekteki yillar ayrilmaz.
    /// </summary>
    public static (string Name, string? Year) SplitGluedYear(string name, string? year)
    {
        var m = GluedYearRegex().Match(name.Trim());
        if (!m.Success || !int.TryParse(m.Groups[2].Value, out var y) || y > DateTime.UtcNow.Year + 1)
        {
            return (name, year);
        }

        if (NormalizeYear(year) is { } known && int.TryParse(known, out var k) && Math.Abs(k - y) > 1)
        {
            return (name, year);
        }

        var title = m.Groups[1].Value.TrimEnd();
        return title.Count(char.IsLetter) < 2 ? (name, year) : (title, NormalizeYear(year) ?? m.Groups[2].Value);
    }

    [GeneratedRegex(@"^tt\d{6,10}$")]
    private static partial Regex ImdbRegex();

    [GeneratedRegex(@"[A-Za-z0-9'&]{16,}")]
    private static partial Regex GluedRunRegex();

    [GeneratedRegex(@"[a-z][A-Z]")]
    private static partial Regex CamelRegex();

    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|(?<=[A-Za-z])(?=\d)|(?<=\d)(?=[A-Za-z])")]
    private static partial Regex SplitRegex();

    [GeneratedRegex(@"\[[^\]]*\]|\((?:19|20)\d{2}\)")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\btt\d{6,10}\b")]
    private static partial Regex ImdbInTextRegex();

    [GeneratedRegex(@"\btmdb(?:id)?\s*[:=-]?\s*(\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TmdbInTextRegex();

    /// <summary>
    /// Saglayici adi bosluksuz bitisik mi yazilmis (or. "AfterTruthDisinformationandtheCostofFakeNews").
    /// Jellyfin bu adla TMDb'de film/dizi bulamaz.
    /// </summary>
    public static bool IsGlued(string name)
    {
        var n = PrefixRegex().Replace(TagRegex().Replace(name, " "), string.Empty);
        foreach (Match m in GluedRunRegex().Matches(n))
        {
            if (CamelRegex().Matches(m.Value).Count >= 2 || m.Length >= 25)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Bitisik adi buyuk harf ve rakam sinirlarindan boler: "AfterTruthCostofFakeNews" -> "After Truth Costof Fake News".</summary>
    public static string SplitGlued(string name)
    {
        var parts = name.Split(' ');
        for (var i = 0; i < parts.Length; i++)
        {
            if (GluedRunRegex().IsMatch(parts[i]))
            {
                parts[i] = SplitRegex().Replace(parts[i], " ");
            }
        }

        return SpacesRegex().Replace(string.Join(' ', parts), " ").Trim();
    }

    /// <summary>Ulke/kaynak on ekini atar ("TR: ", "TR | ", "[TR] ", "(TR) "); geriye bir sey kalmazsa adin kendisi.</summary>
    public static string StripPrefix(string name)
    {
        var stripped = PrefixRegex().Replace(name, string.Empty).Trim();
        return stripped.Length > 0 ? stripped : name.Trim();
    }

    /// <summary>Karsilastirma anahtari: on ek, yil ve [..] etiketleri atilir, yalnizca harf/rakam kalir, kucuk harf.</summary>
    public static string Key(string name)
    {
        var n = TagRegex().Replace(name, " ");
        var stripped = PrefixRegex().Replace(n, string.Empty);
        if (stripped.Trim().Length > 0)
        {
            n = stripped;
        }

        var sb = new StringBuilder(n.Length);
        foreach (var c in n)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }

    /// <summary>Elle ad duzeltmesi: saglayicidaki ad -> dogru ad ve/veya IMDb / TMDb kimligi.</summary>
    public sealed record TitleFix(string? Title, string? Imdb, string? Tmdb);

    /// <summary>
    /// Ayar sayfasindaki duzeltme listesini okur. Her satir: "saglayicidaki ad = Dogru Ad tt1234567".
    /// Sagdaki "tt..." IMDb, "tmdb:123" TMDb kimligidir; ikisi de istege baglidir.
    /// </summary>
    public static Dictionary<string, TitleFix> ParseFixes(string? text)
    {
        var result = new Dictionary<string, TitleFix>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (line.Length == 0 || line.StartsWith('#') || eq <= 0)
            {
                continue;
            }

            var key = Key(line[..eq]);
            var right = line[(eq + 1)..];
            string? imdb = null, tmdb = null;
            var im = ImdbInTextRegex().Match(right);
            if (im.Success)
            {
                imdb = im.Value;
                right = right.Remove(im.Index, im.Length);
            }

            var tm = TmdbInTextRegex().Match(right);
            if (tm.Success)
            {
                tmdb = tm.Groups[1].Value;
                right = right.Remove(tm.Index, tm.Length);
            }

            var title = SpacesRegex().Replace(right.Replace("[]", string.Empty, StringComparison.Ordinal), " ").Trim().Trim('-', ',', ';').Trim();
            if (key.Length > 0 && (title.Length > 0 || imdb != null || tmdb != null))
            {
                result[key] = new TitleFix(title.Length > 0 ? title : null, imdb, tmdb);
            }
        }

        return result;
    }

    /// <summary>
    /// Ad cogunlukla Latin disi bir alfabeyle mi yazilmis (Kiril, Hangul, Cin, Arap...).
    /// Latin harfleri Turkce karakterleri de kapsar (U+0000-U+024F, U+1E00-U+1EFF).
    /// </summary>
    public static bool IsNonLatin(string name)
    {
        int latin = 0, other = 0;
        foreach (var c in name)
        {
            if (!char.IsLetter(c))
            {
                continue;
            }

            if (c <= '\u024F' || (c >= '\u1E00' && c <= '\u1EFF'))
            {
                latin++;
            }
            else
            {
                other++;
            }
        }

        return other > latin;
    }

    /// <summary>
    /// Adda Latin disi alfabeyle yazilmis kisim var mi (or. "逃走中 Battle Royal"). Tek tuk harf
    /// (or. bir Yunan harfi) sayilmaz; birlesik isaretler (Aşk Alevi̇) harf olmadigi icin sayilmaz.
    /// </summary>
    public static bool HasNonLatin(string name)
    {
        int latin = 0, other = 0;
        foreach (var c in name)
        {
            if (!char.IsLetter(c))
            {
                continue;
            }

            if (c <= '\u024F' || (c >= '\u1E00' && c <= '\u1EFF'))
            {
                latin++;
            }
            else
            {
                other++;
            }
        }

        return other >= 2 || other > latin;
    }

    /// <summary>"2024" veya "2024-05-01" gibi degerlerden yili cikarir.</summary>
    public static string? NormalizeYear(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < 4)
        {
            return null;
        }

        var y = value.Trim()[..4];
        return int.TryParse(y, out var num) && num >= 1900 && num <= DateTime.UtcNow.Year + 1 ? y : null;
    }

    public static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            switch (c)
            {
                case ':':
                    sb.Append(" -");
                    break;
                case '/':
                case '\\':
                    sb.Append('-');
                    break;
                case '*':
                case '?':
                case '"':
                case '<':
                case '>':
                case '|':
                    break;
                default:
                    if (!char.IsControl(c))
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        // Bastaki nokta da atilir: Jellyfin noktayla baslayan klasor ve dosyayi gizli sayip taramaz ("... Adina",
        // ".45" kutuphaneye hic girmemisti, yalnizca Xtream kutusunda gorunuyordu; 02.01.2027).
        var s = SpacesRegex().Replace(sb.ToString(), " ").Trim().Trim('.', ' ');
        if (s.Length > 180)
        {
            s = s[..180].TrimEnd('.', ' ');
        }

        return s;
    }
}
