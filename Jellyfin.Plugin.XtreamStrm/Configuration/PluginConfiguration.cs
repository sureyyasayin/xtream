using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.XtreamStrm.Configuration;

/// <summary>Eklenti ayarlari (Jellyfin panelinden duzenlenir).</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Xtream sunucu adresi, ornek: http://sunucu.com:8080</summary>
    public string BaseUrl { get; set; } = string.Empty;

    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    /// <summary>Ana hesabin ekranda gorunen adi (bos ise "ana hesap").</summary>
    public string AccountName { get; set; } = string.Empty;

    /// <summary>Ana hesapta ayni anda izleme sayisi; 0 = saglayicinin bildirdigi sayi.</summary>
    public int MaxConnections { get; set; }

    /// <summary>
    /// Izleme siniri doluyken Xtream icerigi acilinca "su an ... izleniyor, durdurup acalim mi" diye sorulur
    /// (Web betigi; soru ekrandayken saglayiciya baglanilmaz).
    /// </summary>
    public bool AskWhenFull { get; set; } = true;

    /// <summary>
    /// Yedek hesaba ya da yedek kanala gecince, kanal acilmayinca ekranda kisa bilgi (TV, tarayici, telefon).
    /// </summary>
    public bool ShowSwitchMessages { get; set; } = true;

    /// <summary>
    /// Yedek Xtream hesaplari (ayni filmler/diziler/kanallar baska hesapta). Ana hesapta acilmayan icerik
    /// sirayla bunlardan acilir; kutuphane ve dosyalar degismez.
    /// </summary>
    public BackupAccount[] BackupAccounts { get; set; } = Array.Empty<BackupAccount>();

    /// <summary>Yedek hesaplar kullanilsin (hesap girilmemisse etkisi yok).</summary>
    public bool UseBackupAccounts { get; set; } = true;

    /// <summary>
    /// Ek M3U listeleri (Xtream olmayan, ornegin ucretsiz kanallar). Secilen gruplarin acilan kanallari Canli TV'ye
    /// Xtream kanallarinin arkasina eklenir (ExtraPlaylists). Bos: ek kanal yok.
    /// </summary>
    public ExtraM3u[] ExtraM3us { get; set; } = Array.Empty<ExtraM3u>();

    /// <summary>Film .strm dosyalarinin yazilacagi klasor (container icindeki yol).</summary>
    public string MoviesPath { get; set; } = "/data/movies";

    /// <summary>Dizi .strm dosyalarinin yazilacagi klasor (container icindeki yol).</summary>
    public string SeriesPath { get; set; } = "/data/tvshows";

    public bool SyncMovies { get; set; } = true;

    public bool SyncSeries { get; set; } = true;

    /// <summary>Senkronize edilecek film kategorileri. Bos ise hicbir film alinmaz.</summary>
    public string[] MovieCategoryIds { get; set; } = Array.Empty<string>();

    /// <summary>Senkronize edilecek dizi kategorileri. Bos ise hicbir dizi alinmaz.</summary>
    public string[] SeriesCategoryIds { get; set; } = Array.Empty<string>();

    /// <summary>Canli TV kanallarini Jellyfin Canli TV'ye ekle.</summary>
    public bool SyncLive { get; set; } = true;

    /// <summary>Alinacak canli TV kategorileri. Bos ise hicbir kanal alinmaz.</summary>
    public string[] LiveCategoryIds { get; set; } = Array.Empty<string>();

    /// <summary>Xtream yayin akisini (EPG) kullan.</summary>
    public bool LiveUseEpg { get; set; } = true;

    /// <summary>Kanal yayin bicimi: ts veya m3u8.</summary>
    public string LiveFormat { get; set; } = "ts";

    /// <summary>Ayni anda acilabilecek yayin sayisi (0 = sinirsiz).</summary>
    public int LiveTunerCount { get; set; }

    /// <summary>
    /// Canli kanallari cihaz dogrudan Xtream'den acsin: TV .ts, tarayici/telefon HLS; sunucu yayina
    /// dokunmaz (LiveDirectPlayMiddleware). Jellyfin akis paylasimi kapanir ve kanal sayisi siniri
    /// uygulanmaz (LiveTunerSettingsService); ayni kanali izleyen her cihaz saglayiciya ayri baglanir.
    /// </summary>
    public bool LiveDirectPlay { get; set; } = true;

    /// <summary>
    /// Canli yayin kisa surede cok sik acilmak istenirse (yayin acilamayip oynatici art arda yeniden
    /// denediginde) bir sure saglayiciya istek gonderme. Saglayici ev IP'sini engellemesin diye.
    /// </summary>
    public bool LiveRetryGuard { get; set; } = true;

    /// <summary>
    /// Tarayicida canli yayin izlerken kesilirse (saglayici kanali yeniden baslatirsa) hata gosterip
    /// kapatmak yerine arka planda yeniden baglan (Web/LiveReconnect.js).
    /// </summary>
    public bool LiveReconnect { get; set; } = true;

    /// <summary>
    /// Canli kanal saglayicida acilmiyorsa (403 vb.) ayni kanalin yedek ya da baska kalitedeki
    /// surumune gec (TARIH TV UHD -> TARIH TV HD) ve izleyen cihaza mesaj goster.
    /// </summary>
    public bool LiveFallback { get; set; } = true;

    /// <summary>"Xtream Canli TV" kutusu (canli kanallar Xtream kategorilerine gore).</summary>
    public bool ShowLiveChannel { get; set; } = true;

    /// <summary>"Xtream Filmler" kutusu (filmler Xtream kategorilerine gore).</summary>
    public bool ShowVodChannel { get; set; } = true;

    /// <summary>"Xtream Diziler" kutusu (diziler Xtream kategorilerine gore).</summary>
    public bool ShowSeriesChannel { get; set; } = true;

    /// <summary>Xtream Filmler / Diziler kutusunda bir ogeye tiklaninca kutuphanedeki kartini ac.</summary>
    public bool OpenLibraryCard { get; set; } = true;

    /// <summary>Web istemcisine (LG webOS, tarayici) kumandayla kanal degistirme ekle.</summary>
    public bool LiveRemoteControl { get; set; } = true;

    /// <summary>Kanal degistirmede CH+/CH- disinda Yukari/Asagi oklari da kullanilsin.</summary>
    public bool LiveRemoteArrows { get; set; } = true;

    /// <summary>TV'de, bilgisayarda, telefon ve tablette izlerken sol kenarda acilan liste: kategoriler ve kanallar/filmler, dizide sezonlar ve bolumler.</summary>
    public bool LiveChannelList { get; set; } = true;

    /// <summary>Jellyfin web arayuzune secilebilir temalar ekle (kullanici ayarlari sayfasindan cihaz basina secilir).</summary>
    public bool Themes { get; set; } = true;

    /// <summary>Film ve dizi sayfasina ek bilgiler (durum, tarihler, butce, ulke, yayin yeri...) ve serinin filmlerini ekle.</summary>
    public bool DetailInfo { get; set; } = true;

    /// <summary>Film ve dizi sayfasindaki yayin yerleri "Platformda ac" dugmesi olsun (Netflix, Disney+ ve Apple TV'de filmin kendi sayfasi; adresler Wikidata'dan). LG TV'de servisin TV uygulamasini acar.</summary>
    public bool WatchButtons { get; set; } = true;

    /// <summary>Ana sayfada kullanicinin favori dizilerine son gelen, izlenmemis bolumler.</summary>
    public bool FavoriteEpisodes { get; set; } = true;

    /// <summary>Cihazinda tema secmemis kullanicilar icin tema (anahtarlar Web/Themes.js'te; "klasik" = Jellyfin'in gorunumu).</summary>
    public string DefaultTheme { get; set; } = "dinamik";

    /// <summary>
    /// TV uygulamalari (LG webOS) Xtream film, dizi ve kanallari Jellyfin uzerinden degil,
    /// dogrudan saglayicidan acsin. webOS uygulamasi kendini "uzak video oynatamaz" diye
    /// tanittigi icin Jellyfin bu ogeleri sunucu uzerinden aktarir (panelde yine "Dogrudan
    /// oynatma" yazar); Jellyfin kapaninca yayin da kesilir. Web istemcisine eklenen betik
    /// bu ozelligi acar.
    /// </summary>
    public bool TvDirectPlay { get; set; } = true;

    /// <summary>
    /// Xtream istekleri arasindaki bekleme (ms). Cogu saglayici dakikada ~30 istekten
    /// sonra gecici olarak 404 dondurur; 2500 ms dakikada 24 istek eder.
    /// </summary>
    public int RequestDelayMs { get; set; } = 2500;

    /// <summary>.strm dosyalarina Xtream kullanici adi/sifresi yerine eklentinin imzali adresini yaz.</summary>
    public bool HideCredentials { get; set; } = true;

    /// <summary>Oynaticilarin ulastigi Jellyfin adresi (bos ise JELLYFIN_PublishedServerUrl kullanilir).</summary>
    public string ServerUrl { get; set; } = string.Empty;

    /// <summary>Yayinlari yonlendirmek yerine sunucu uzerinden aktar (sifre hicbir cihaza ulasmaz).</summary>
    public bool ProxyStreams { get; set; }

    /// <summary>Imzali adresler icin sunucuya ozel gizli anahtar (ilk senkronizasyonda uretilir).</summary>
    public string StreamSecret { get; set; } = string.Empty;

    /// <summary>Xtream listesinden kalkan icerigin .strm dosyalarini sil.</summary>
    public bool RemoveOrphans { get; set; } = true;

    /// <summary>"TR: ", "[4K] " gibi on ekleri isimden temizle.</summary>
    public bool StripPrefixes { get; set; } = true;

    /// <summary>
    /// Saglayicidaki adi Latin disi alfabeyle yazilmis film ve dizilerin (or. "Поводир", "혼숨") klasorunu
    /// TMDb'deki Turkce ya da Ingilizce adla adlandir (TMDb'de yoksa Jellyfin'in buldugu adla); taramadan
    /// sonra Jellyfin'de gorunen adi da bu adla degistir.
    /// </summary>
    public bool PreferLatinTitles { get; set; } = true;

    /// <summary>
    /// Adinda " - " ile eklenmis parca olan ve TMDb kimligi bilinmeyen filmleri (or. "Dune - Çöl Gezegeni - Bölüm Bir")
    /// TMDb'de parca parca ara; bulunan kimlik klasor adina [tmdbid-...] olarak yazilir, Jellyfin dogru eslestirir.
    /// Jellyfin'in zaten eslestirdigi filmlere dokunulmaz.
    /// </summary>
    public bool SplitTitleSearch { get; set; } = true;

    /// <summary>
    /// Dizilerde yalnizca emin olunan TMDb eslesmesi: saglayicinin TMDb kimligi ad + yille denetlenir, tutmazsa TMDb'de
    /// aranir. Emin olunan eslesme yoksa klasore kimlik yazilmaz ve tvshow.nfo ile Jellyfin'in kendi aramasi kapatilir
    /// (dizi saglayicinin adi, aciklamasi ve afisiyle gorunur; alakasiz bir diziye baglanmaz).
    /// </summary>
    public bool StrictSeriesMatch { get; set; } = true;

    /// <summary>
    /// Filmlerde yalnizca emin olunan TMDb eslesmesi (dizilerdeki gibi): saglayici kimligi ad + yille denetlenir, tutmazsa
    /// TMDb'de aranir; emin olunan eslesme yoksa kimlik yazilmaz ve film.nfo ile Jellyfin'in kendi aramasi kapatilir.
    /// </summary>
    public bool StrictMovieMatch { get; set; } = true;

    /// <summary>
    /// Jellyfin'in (TMDb'nin) bilgi bulamadigi film ve dizilerde saglayicinin verdigi ozet, tur, oyuncu, yonetmen, fragman,
    /// sure ve resimleri kullan. Film kunyeleri gecede en fazla 400 tane, film basina bir kez alinir.
    /// </summary>
    public bool ProviderInfo { get; set; } = true;

    /// <summary>
    /// Ingilizce kalan aciklamalari her taramadan sonra kutuphanenin diliyle degistir (TMDb'deki ceviri, yoksa saglayicinin ozeti).
    /// </summary>
    public bool LocalizeTexts { get; set; } = true;

    /// <summary>
    /// Oynatilan Xtream film/bolumunde kutuphanenin altyazi dilinde (Kutuphane > Altyazilar) altyazi yoksa,
    /// oynatma baslamadan en uygun altyaziyi indir. Turkce ses ya da gomulu Turkce altyazi varsa inmez.
    /// Bir altyazi eklentisi (or. Open Subtitles) kurulu olmali.
    /// </summary>
    public bool AutoSubtitles { get; set; } = true;

    /// <summary>
    /// Saglayicida bosluksuz bitisik yazilmis adlari (or. "AfterTruthDisinformationandtheCostofFakeNews") duzelt:
    /// dogru ad ve TMDb kimligi Xtream film kunyesinden alinir, alinamazsa ad buyuk harflerden bolunur.
    /// </summary>
    public bool FixGluedTitles { get; set; } = true;

    /// <summary>Elle ad duzeltmeleri; her satir "saglayicidaki ad = Dogru Ad tt1234567".</summary>
    public string TitleFixes { get; set; } = string.Empty;

    /// <summary>Senkronizasyon bitince kutuphane taramasi baslat.</summary>
    public bool ScanLibraryAfterSync { get; set; } = true;
}

/// <summary>Ek M3U listesi: adres ve secilen gruplar (group-title; ornegin ulkeler).</summary>
public class ExtraM3u
{
    /// <summary>Ekranda gorunen ad (bos ise "M3U 1", "M3U 2"...).</summary>
    public string Name { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    /// <summary>Secilen gruplar; bos ise listeden kanal gelmez.</summary>
    public string[] Groups { get; set; } = Array.Empty<string>();

    public bool Enabled { get; set; } = true;
}

/// <summary>Yedek Xtream hesabi.</summary>
public class BackupAccount
{
    /// <summary>Ekranda gorunen ad (bos ise "Yedek 1", "Yedek 2"...).</summary>
    public string Name { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = string.Empty;

    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    /// <summary>Ayni anda izleme sayisi; 0 = saglayicinin bildirdigi sayi.</summary>
    public int MaxConnections { get; set; }

    public bool Enabled { get; set; } = true;
}
