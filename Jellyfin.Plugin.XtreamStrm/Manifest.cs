using System.Text.Json;

namespace Jellyfin.Plugin.XtreamStrm;

/// <summary>
/// Eklentinin olusturdugu dosya ve klasorlerin kaydi. Temizlik yalnizca burada
/// kayitli olanlara dokunur; kullanicinin kendi medya dosyalari asla silinmez.
/// </summary>
public class Manifest
{
    public List<string> Files { get; set; } = new();

    public List<string> Dirs { get; set; } = new();

    /// <summary>series_id -> last_modified (degismeyen diziler tekrar sorgulanmaz).</summary>
    public Dictionary<string, string> SeriesStamp { get; set; } = new();

    public Dictionary<string, List<string>> SeriesFiles { get; set; } = new();

    /// <summary>film stream_id ya da "series:dizi adi" -> Latin alfabeli ad (Latin disi adli film/dizilerin klasor adi; bir kez bulunur, sabit kalir).</summary>
    public Dictionary<string, string> LatinTitles { get; set; } = new();

    /// <summary>film stream_id -> "ad\ttmdb\tyil" (bitisik adli filmler icin get_vod_info'dan bir kez alinir).</summary>
    public Dictionary<string, string> FixedTitles { get; set; } = new();

    /// <summary>film stream_id ya da "series:dizi adi" -> "ad\ttmdb" (Latin disi adli icerigin TMDb'den alinan adi; bos = TMDb'de yok).</summary>
    public Dictionary<string, string> TmdbTitles { get; set; } = new();

    /// <summary>
    /// dizi adi ya da "movie:"+stream_id -> "saglayici tmdb\tkarar\ttarih" (TMDb eslesme denetimi; "=kimlik": Jellyfin eslesmesi dogru, klasor degismez). karar: emin olunan TMDb kimligi ya da bos
    /// (TMDb'de emin olunan eslesme yok; 30 gun sonra yeniden sorulur). Saglayici kimligi degisirse yeniden denetlenir.
    /// </summary>
    public Dictionary<string, string> SeriesMatches { get; set; } = new();

    /// <summary>.strm dosyasi (film) ya da dizi klasoru -> Jellyfin'de gorunecek ad (Latin disi adlar icin).</summary>
    public Dictionary<string, string> DisplayNames { get; set; } = new();

    public DateTime? LastRun { get; set; }

    public string LastMessage { get; set; } = string.Empty;

    public static Manifest Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path)) ?? new Manifest();
            }
        }
        catch (Exception)
        {
            // Bozuk kayit: bos baslanir, mevcut klasorler "kullaniciya ait" sayilip dokunulmaz.
        }

        return new Manifest();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this));
        File.Move(tmp, path, true);
    }
}
