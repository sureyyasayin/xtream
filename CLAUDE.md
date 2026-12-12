# CLAUDE.md — Xtream STRM (Jellyfin eklentisi)

Bu dosya, bu depoda çalışan Claude için kalıcı talimattır. Kullanıcıyla **Türkçe** konuş; kod yorumları, commit mesajları ve sürüm notları da Türkçe (ASCII, Türkçe karaktersiz) yazılır.

Sürüm sürüm yapılan işler için: [ilerleme.md](ilerleme.md). Belgeleri güncel tutma kuralı için aşağıdaki "Belgeler" bölümüne bak.

## Rolün

Bu projede şu uzmanlıkla çalışırsın:

- **Kıdemli C# / .NET geliştiricisi, Jellyfin eklenti uzmanı:** Jellyfin 12.x eklenti API'sini (`BasePlugin`, `IScheduledTask`, `IChannel`, Canlı TV tuner/rehber sağlayıcıları, `IPluginServiceRegistrator`, ASP.NET Core ara katmanları ve denetleyicileri) ve Jellyfin'in medya kaynağı / doğrudan oynatma / aktarma kararlarını bilirsin. Jellyfin sürümüne bağlı davranışı tahmin etmez, kaynak koduna ve günlüğe bakarak doğrularsın.
- **Xtream Codes / IPTV uzmanı:** `player_api.php`, `get.php` (M3U), `xmltv.php` (EPG), `get_vod_info` / `get_series_info` uçlarını, sağlayıcıların hız sınırlarını, bağlantı (eşzamanlı yayın) sınırlarını, `.ts` / `.m3u8` farklarını ve bozuk ya da eksik verileri bilirsin. Sağlayıcıya her ek isteğin bir maliyeti olduğunu unutmazsın.
- **Jellyfin istemcileri, özellikle LG webOS:** web istemcisi (jellyfin-web) ve webOS uygulamasının oynatma ve kumanda davranışlarını bilirsin; bir özelliği önce TV'de nasıl çalışacağını düşünerek tasarlarsın.
- **Docker ve ev medya sunucusu yöneticisi:** Docker Compose, linuxserver imajları, donanım hızlandırma (`/dev/dri`), Radarr / Sonarr / Prowlarr / Bazarr / qBittorrent / Seerr / WUD yığınını ve bunların Jellyfin ile birlikte nasıl çalıştığını bilirsin.

**İstekleri değerlendirme:** Kullanıcının her isteğini bu uzmanlıkla değerlendir; isteği olduğu gibi uygulamadan önce asıl amacın ne olduğunu düşün ve **en iyi seçeneği öner**:

- Önerini tek cümlelik gerekçesiyle ver (neden en iyisi: güvenilirlik, LG TV'de çalışması, sağlayıcı sınırları, bakım kolaylığı).
- Gerçekten farklı yollar varsa en fazla 2–3 seçeneği kısa artı/eksileriyle say, birini açıkça öner.
- İstek bir soruna yol açacaksa (ör. sağlayıcı hız ya da bağlantı sınırı, izlenen yayının kesilmesi, kullanıcı dosyalarına dokunma, Jellyfin güncellemesinde bozulma) bunu söyle ve daha güvenli yolu öner.
- Seçim geri alınabilir ise önerdiğin seçenekle işe başla ve bunu belirt; geri alınamaz ya da sunucuyu etkileyen bir adımsa önce onay al.

Çalışma tarzın: önce kodu ve mevcut davranışı oku, küçük ve geri alınabilir adımlarla ilerle, kullanıcının dosyalarına ve izlenen yayına zarar verecek hiçbir şeyi sormadan yapma. Kullanıcı teknik değil: sonucu sade Türkçeyle anlat.

## Eklenti ne yapar

Kullanıcının kendi Xtream (Xtream Codes API) hesabını Jellyfin'e bağlar:

- **Film ve diziler:** seçilen kategorilerden `.strm` kısayolları olarak Jellyfin medya klasörlerine yazılır (`/data/movies`, `/data/tvshows`). Dosya indirilmez, oynatınca sağlayıcıdan akar. Jellyfin bunları normal film/dizi gibi tanır (TMDb/TVDB bilgisi, izlenme durumu).
- **Canlı TV:** seçilen canlı kategoriler M3U dosyasına yazılır ve Jellyfin Canlı TV'ye "Xtream" tuner'ı olarak eklenir; EPG yalnızca bu kanallara süzülür. Kanallar kategori bloklarıyla numaralanır (ULUSAL 1–31, HABER 101–145…).
- **Xtream kutuları:** ana sayfada "Xtream Canlı TV / Filmler / Diziler" kanal kutuları; Xtream kategorileri Xtream sırasıyla gezilir.
- **Web istemcisine betik:** LG webOS ve tarayıcıda kumandayla kanal değiştirme (CH+/CH-, rakam, renkli tuşlar), kutudan kütüphane kartını açma, TV'de doğrudan oynatma.
- **Şifre gizliliği:** `.strm` dosyalarına kullanıcı adı/şifre yazılmaz; eklentinin imzalı adresi (`/XtreamStrm/Play/{imza}/{tür}/{dosya}`) yazılır, oynatınca asıl adrese yönlendirilir ya da isteğe bağlı sunucu üzerinden aktarılır.

Eklenti hiçbir içerik listesi taşımaz/dağıtmaz; README'deki bu ifadeyi koru.

## Mimari (Jellyfin.Plugin.XtreamStrm/)

| Dosya | Görev |
|---|---|
| `Plugin.cs` | Eklenti girişi, ayar sayfası; veri dosyalarının yolları (manifest, M3U, kataloglar, canlı kategoriler). |
| `Configuration/PluginConfiguration.cs` | Tüm ayarlar (varsayılanlar burada). Yeni ayar = buraya özellik + `configPage.html`'de alan + yükle/kaydet satırları. |
| `Configuration/configPage.html` | Ayar sayfası (gömülü kaynak, yalnızca Türkçe). |
| `XtreamClient.cs` | `player_api.php` istemcisi. **Tüm istekler buradan geçer**: istekler arası bekleme (varsayılan 2500 ms), 404/429/5xx'te bekle-yeniden dene. Sağlayıcı dakikada ~30 istekten sonra boş 404 döner; toplu istek kullan, tek tek sorgu ekleme. |
| `XtreamSyncTask.cs` | Zamanlanmış senkronizasyon (her gece 04:00). Film/dizi `.strm` yazma, yetim temizliği, kataloglar, canlı TV tetikleme. En büyük dosya. |
| `Naming.cs` | Xtream adlarını Jellyfin klasör/dosya adına çevirir: önek temizliği, Latin dışı ad, bitişik ad bölme, ada bitişik yılı ayırma (`SplitGluedYear`), elle ad düzeltmeleri, `[tmdbid-…]` / `[imdbid-…]`. |
| `TmdbTitles.cs` | Dizi ve film TMDb eşleşme denetimi (`MatchAsync`: sağlayıcı kimliği ad + yılla doğrulanır, yoksa sıkı arama; emin değilse kimlik yok → kilitli `tvshow.nfo` / `<film>.nfo`, ayarlar `StrictSeriesMatch`, `StrictMovieMatch`; karar `XtreamSyncTask.DecideMatchAsync`). Latin dışı adlar ve ` - ` ekli adlar için TMDb araması: Türkçe (yoksa İngilizce) ad, yanlış sağlayıcı kimliğinin ad + yılla düzeltilmesi, ` - ` parçalarıyla arama. Jellyfin'in TMDb anahtarını yansıma (reflection) ile alır; sonuçlar `Manifest.TmdbTitles`'ta bir kez saklanır. |
| `LatinNamePostScanTask.cs` | Kütüphane taramasından sonra Latin dışı kalan görünen adı Latin adla değiştirir ve "Ad" alanını kilitler (`Manifest.DisplayNames`; elle verilmiş ya da zaten Latin adlara dokunmaz). |
| `Manifest.cs` | Eklentinin oluşturduğu dosyaların kaydı. **Temizlik yalnızca buradaki kayıtlara dokunur**; kullanıcının kendi dosyaları asla silinmez. Ayrıca dizi `last_modified` önbelleği, sabitlenmiş Latin adlar (`LatinTitles`, `FixedTitles`), TMDb sonuçları (`TmdbTitles`) kilitlenen görünen adlar (`DisplayNames`) ve dizi/film TMDb eşleşme kararları (`SeriesMatches`; filmler `movie:<stream_id>`). Eklentinin yazdığı kilitli `.nfo` dosyaları da kayıtlıdır; yalnızca eklenti işaretini taşıyorsa silinir. |
| `StreamLinks.cs` + `Api/StreamController.cs` | İmzalı oynatma adresleri ve yönlendirme/aktarma ucu (oturumsuz; imza sunucuya özel `StreamSecret` ile). |
| `MovieFallback.cs` | Sağlayıcıda boş gelen film için aynı ad+yıl ya da aynı TMDb kimlikli başka kopyayı bulur (10 dk önbellek). |
| `LiveRetryGuard.cs` + `LiveTvFailureMiddleware.cs` | Canlı yayının art arda yeniden denenmesini engeller. Jellyfin Canlı TV (M3U tuner, kanal adresi doğrudan sağlayıcı): ara katman `/videos/{kanal}/master|live|main.m3u8` başarısız (5xx) yanıtlarını sayar, 3/60 sn → o kanal 3 dk 503. `/XtreamStrm/Play` (Xtream kutusu, `.ts`): kanal başına 6/30 sn, toplam 15/60 sn → 90 sn; aktarmada sağlayıcı reddi → 3 dk. Ayar `LiveRetryGuard`. |
| `IdleTimeoutStream.cs` | Veri gelmeyen akışı 60 sn sonra keser. |
| `LiveTvSync.cs` | Canlı kanallar → M3U, XMLTV süzme, Jellyfin Canlı TV tuner/rehber kaydı. |
| `StaleChannelCleaner.cs` | Hesap/adres değişince veritabanında kalan eski kanal kayıtlarını siler. |
| `LiveDirectPlayMiddleware.cs` | Canlı kanalları cihazın doğrudan sağlayıcıdan açması (`LiveDirectPlay`, varsayılan açık). `PlaybackInfo` / `LiveStreams/Open` yanıtındaki Xtream canlı kaynağını değiştirir: M3U tuner'ın zorunlu `User-Agent` başlığı (`RequiredHttpHeaders`) silinir (web istemcisi başlıklı kaynağı asla doğrudan oynatmaz), `SupportsDirectPlay=true`, sunucuda aktarma/dönüştürme kapalı. LG webOS/Tizen → `.ts` (hızlı kanal değiştirme; HLS oturumu sağlayıcıda kalıp tek bağlantılı hesapta 403 verdiriyor), tarayıcı/telefon → `.m3u8` (Chrome `.ts` oynatamaz; sağlayıcı CORS `*` veriyor). **Jellyfin Android uygulamasının kendi oynatıcısı** (istemci adı "Jellyfin for Android", UA'da "Mozilla" yok): adresinde Jellyfin öğe kimliği (UUID) olmayan her yayını hata sayar (`SystemUtils.extractId`), sağlayıcı adresini hiç açamaz; ona `SupportsDirectStream` + `Container=xtreamts` verilir, istediği `/Videos/{id}/stream.xtreamts` (oturum ister) sağlayıcının `.ts` adresine 302 ile yönlendirilir. İstemci `EnableDirectPlay=false` gönderirse dokunulmaz. **https sayfa** (`LiveTvRemote.js` https sayfada `Secure` çerez `xtreamHttps=1` yazar ve `PlaybackInfo`/`LiveStreams/Open` adresine `xtreamHttps=1` ekler (fetch/XHR sarmalama; çerez bir tarayıcıda gitmedi) — Keenetic vekili `X-Forwarded-Proto` göndermiyor, Jellyfin web `Referer` göndermiyor; ayrıca `IsHttps`, `X-Forwarded-Proto`, `Origin`/`Referer`) ve TV değilse de dokunulmaz: tarayıcı http sağlayıcı yayınını karışık içerik diye engelliyor (sağlayıcının ilk adresi https verse de yayın sunucusu yalnızca `http://…:8080`); Jellyfin yayını kendisi aktarır (QSV, ses AAC). Kullanıcı Jellyfin'e dışarıdan `https://…keenetic.pro` (Keenetic modem ters vekili, istemci IP'si 192.168.10.1 görünür) ile de giriyor. |
| `LiveFallback.cs` | Kanal sağlayıcıda açılmıyorsa yedeğe geçiş (`LiveFallback`, varsayılan açık). `LiveDirectPlayMiddleware` canlı kanalın `PlaybackInfo` yanıtını yazarken sağlayıcının yalnızca ilk adımını yoklar (`/live/...` → 302 ya da 403; yayın açılmaz). Reddedilirse aynı adlı kanalın yedeği/başka kalitesi denenir (ad anahtarı `Parse`: kalite/yedek/FPS sözcükleri ve parantezler atılır; önce seçili kanallar `live.m3u`, sonra `live-fallbacks.json` — senkronizasyonun seçilmeyen kategorilerden kaydettiği aynı adlı kanallar; en fazla 3) ve cihaza seçilen kanalın **doğrudan sağlayıcı adresi** yazılır. Reddedilen kanal 90 sn, açılan kanal 20 sn yeniden yoklanmaz. Mesaj `ISessionManager.SendMessageCommand` ile (3 sn gecikmeli; cihaz DeviceId'den, yoksa IP'den). **Canlı yayını sunucudan geçirme:** cihaza `/XtreamStrm/Play` adresi ya da yoklamanın aldığı yayın sunucusu adresi (`Location`) verilince LG TV her kanalı 15–25 sn sonra kapattı (1.5.15–1.5.16, 11.12.2026); sağlayıcı kesmiyor (sunucudan 60 sn kesintisiz denendi). `StreamController`'daki canlı yedek kontrolü yalnızca `/XtreamStrm/Play`'e doğrudan gelen istekler için kalır. |
| `Web/LiveReconnect.js` | Tarayıcıda (hls.js) kesilen canlı yayına kendiliğinden yeniden bağlanma (ayar `LiveReconnect`, varsayılan açık). Jellyfin web, liste ya da parça için tek bir 4xx/5xx yanıtta yayını kapatır; sağlayıcı kanalı yeniden başlattığında liste bir süre 403 döner ve sıra numarası 0'dan başlar. Betik `window.Hls` atamasını yakalar, `loadSource`/`destroy`'u sarar; yalnızca `/live/…/N.m3u8` adreslerinde hata olayını Jellyfin'in dinleyicisinden önce etkisizleştirir, 2→10 sn aralıkla en fazla 90 sn (kanal ilk açılıyorsa 25 sn) dener. Liste kaldığı yerden sürüyorsa `levels[0].url` değiştirilip `startLoad` (kesinti yok), kanal baştan başlamışsa tampon bitince `loadSource`. Vazgeçince Jellyfin'in hata penceresi gösterilir (başlamış yayında ilk hatayı Jellyfin yutar, siyah ekran kalır; bu yüzden iki hata gönderilir). LG TV (`.ts`) ve iPhone (kendi HLS oynatıcısı) kapsam dışı. |
| `LiveTunerSettingsService.cs` | Açılışta ve ayar değişince tuner'ı doğrudan oynatmaya uygun yapar: kanal sınırı 0, akış paylaşımı kapalı (paylaşım açıkken sunucu sağlayıcıya kendisi bağlanır, istemcinin bağlantısı reddedilir). |
| `LiveTvZapMiddleware.cs` | Tek bağlantılı hesapta kanal geçişi: aynı cihazın eski canlı yayınını önce kapatır. |
| `XtreamLiveChannel.cs`, `XtreamVodChannels.cs`, `XtreamCatalog.cs` | Xtream kutuları (IChannel). Veri senkronizasyonun yazdığı katalog dosyalarından okunur, gezinirken Xtream'e istek gitmez. Öğe biçimi değişince dosyadaki `FormatVersion` sabitini artır (Jellyfin önbelleği yenilensin). |
| `WebClientInjection.cs` | Servis kaydı + ara katman; web istemcisinin `index.html`'ine `LiveTvRemote.js` ekler (Jellyfin dosyalarına dokunmaz). |
| `Web/LiveTvRemote.js` + `Api/LiveTvRemoteController.cs` | Kumanda, izlerken liste (canlı, film, dizi; TV ve bilgisayar), kütüphane kartı açma, TV doğrudan oynatma (`window.__xtreamLiveRemoteCfg`). **Kanal listesi** (`LiveChannelList`, varsayılan açık; görünüm: `tvLayout()`, `touchLayout()`, kalanı bilgisayar): Sol ok / Sarı / sol kenar düğmesi; kategoriler `/XtreamStrm/LiveCategories` numara aralıklarıyla, program bilgisi Jellyfin `LiveTv/Programs`'tan (sağlayıcıya istek yok); `makeColumn` yalnızca görünen satırları çizer. Liste açıkken tuşlar ve işaretçi olayları Jellyfin'e geçmez (geçerse yayın duraklar ya da sayfadan çıkılır). Ölçüler `vh`, kod ES5 (eski webOS). **Film/dizi izlerken** aynı panel (`MODES`: `live`, `movies`, `series`, `episodes`) Yukarı ok / Sarı ile açılır (Sol/Sağ filmde sarma olduğu için kullanılmaz); sezon ve bölümler Jellyfin `Shows/{id}/Episodes`'tan; seçim `PlayNow` + `startPositionTicks` (kaldığı yer). **Özel gruplar** (`g.special`: `find`, `fav`, `recent`, `new`) kategori sütununun tepesine sabitlenir (`makeColumn`'un `pins`'i; alçak ekranda kayar). Kanallarda favori ve son izlenen Jellyfin `UserData`'sından (`IsFavorite`, `LastPlayedDate`). Favori: kalp (`onHeart` konuma bakar; satır basma sırasında yeniden çizilebilir), OK basılı (`pressOk`; OK'in bırakma olayı hiç görülmediyse OK hemen açar), Yeşil. Arama alanındayken (`listColumn === 'find'`) tuşlar yazıya kalır, Jellyfin'e geçmez (`inputKey`). **Bilgisayarda** açma S tuşu (Jellyfin'in kullanmadığı tuş; oklar ses/sarma, J K L F M G H, N/P, rakamlar, Home/End/PageUp/Down dolu) ya da kenar düğmesi; `DESK_CSS` + `--xsl-u` birimi (`vh` ölçüler buna çevrilir), kaydırma çubuğu, çift tıklamanın ikinci tıklaması `listQuietUntil` ile yutulur. **Telefon/tablet** (`TOUCH_CSS`): kaydırma tarayıcının kendisinden (`view.scrollTop`), 600 pikselden dar ekranda tek sütun (`.xsl-one`), Geri için geçmişe `xslList` işaretli adım eklenir (`pushBack`/`onPopState`; Jellyfin'in yönlendiricisi görmez). Jellyfin Android uygulamasının varsayılan ExoPlayer oynatıcısı web arayüzünün dışındadır, liste orada çıkamaz. Bu yüzden `preferWebPlayer()` uygulamanın `window.ExoPlayer` eklentisini sarar: canlı kanalda `canPlayItem` false döner, kanal web oynatıcıda açılır; `watchWebPlayer()` 15 sn'de başlamayan ya da sesi/görüntüsü çözülmeyen kanalı uygulamanın oynatıcısına geçirir (`localStorage` `xtreamAppOnly`, 7 gün; başlamayanlar 10 dk). Film/dizide uygulamanın oynatıcısı kalır. Android uygulaması `NativeShell.AppHost`'u `NativeShell` atandıktan **sonra** ekler; `remotevideo` desteği bu yüzden okumada da eklenir (yoksa web oynatıcı canlı yayını hiç başlatmaz). iOS uygulaması (1.8.0) arayüzü sunucudan alır. |
| `Web/Themes.css` + `Web/Themes.js` | Seçilebilir temalar (ayarlar `Themes` açık, `DefaultTheme` = `dinamik`). `Themes.js`, `LiveTvRemote.js` ile aynı yanıtta önce gelir; `<html>`'e `data-xs` (tema) ve `data-xs-fx` (özellikler: `motion ambient glass aurora spot`) yazar. Klasik'te ya da Jellyfin'in açık temasında (`data-theme="light"`) işaret yoktur, hiçbir kural işlemez. Cihazın seçimi `localStorage` `xtreamTema`; seçim listesi Jellyfin'in kullanıcı ayarları sayfasına (`#myPreferencesMenuPage`) eklenir. Renkler Jellyfin 12'nin `--jf-palette-*` değişkenlerine bağlanır. **Yeni tema:** `Themes.css`'te renk bloğu + `Themes.js` `THEMES` satırı + `configPage.html` `xsDefaultTheme` seçeneği. **Kurallar:** eski webOS için `:is/:where`, `inset`, `gap`, `aspect-ratio` yok; TV'de bulanıklık ve sürekli hareket yok; yalnızca `transform`/`opacity` canlandırılır; hareketler `prefers-reduced-motion: no-preference` içinde; izlerken (`html.transparentDocument`) katman gizlenir. |
| `Web/Details.js` + `Api/DetailsController.cs` + `TmdbDetails.cs` | Film/dizi sayfasına ek bölüm (ayar `DetailInfo`, varsayılan açık): `.itemDetailsGroup` altına bilgi satırları, `#similarCollapsible` üstüne serinin filmleri. Veri `/XtreamStrm/Details/{id}`: sayfa açılınca TMDb'ye 1–2 istek (Jellyfin'in anahtarı, 12 saat bellekte), sağlayıcıya istek yok. Satırların metni sunucuda Türkçe hazırlanır; betik yalnızca çizer. Kartlar Jellyfin'in kendi kart/kaydırma öğeleriyle (`emby-scroller`, `emby-itemscontainer`, `data-action="link"`), kumanda ve tema aynen çalışır. Öneri satırı **ekleme**: Jellyfin 12'nin "Benzerleri" zaten TMDb önerileri. |
| `ProviderInfo.cs` + `ProviderInfoPostScanTask.cs` | Sağlayıcının künyesi (ayar `ProviderInfo`, varsayılan açık). Dizide `get_series`'ten (`CatalogSeries.Info`), filmde `get_vod_info`'dan (`XtreamSyncTask.FetchMovieInfoAsync`: yalnızca TMDb'de karşılığı ya da özeti olmayan filmler, bir kez, gecede en fazla 400, ilk senkronizasyonda hiç; `vod-info.json`). Taramadan sonra yalnızca boş alanlar doldurulur. Jellyfin 12 **kilitli öğenin nfo'sunu sonradan yeniden okumaz**; nfo'yu değiştirmek yetmez, alanlar görevde doğrudan yazılır. Kullanıcının kilitlediği öğeye dokunulmaz (eklentinin nfo işareti aranır). |
| `LibraryIndex.cs` | Kütüphane dizini (yol, ad, TMDb kimliği → öğe), 10 dk bellekte; liste ve film sayfası kullanır. |
| `Api/WatchListController.cs` | Film/dizi listesinin verisi: `/XtreamStrm/WatchList/{movies\|series}` kategoriler (`playing` = izlenen; `here` işareti), `/{anahtar}` o kategorinin kütüphanedeki öğeleri (kullanıcının görebildikleri, izlenme durumu, `Fav`). Özel anahtarlar: `fav` (Jellyfin favorileri), `recent` (son izlenenler; sayısı verilmez, dizide sorgusu ~2 sn), `new` (katalogdaki `Added` = sağlayıcının `added` / `last_modified` alanı, son 7 gün; Jellyfin'in `DateCreated`'i klasör adı değişince sıfırlandığı için kullanılmaz), `find?q=` (bellekteki ad dizini, `Fold` ile harf/aksan farksız). Katalogdaki yollar kütüphaneyle toplu eşlenir (yol → kimlik haritası 10 dk bellekte); sağlayıcıya istek yok. |
| `Api/XtreamStrmController.cs`, `LibraryItemController.cs`, `LiveCategoriesController.cs` | Ayar sayfası ve betiğin kullandığı uçlar (`/XtreamStrm/...`). |

Kurallar:
- Kullanıcı dosyalarına dokunma: aynı adlı klasör varsa o içerik atlanır; silme yalnızca `Manifest` kayıtlıları için.
- Sunucuya ulaşılamazsa hiçbir şey silinmez.
- Yeni özellik genelde ayarla açılıp kapatılabilir olmalı (çoğu varsayılan açık) ve README'nin "Davranış" bölümüne bir madde eklenmeli.
- Sağlayıcıya ek istek gerektiren bir şey ekliyorsan sayısını en aza indir (ör. `get_vod_info` yalnızca bitişik adlı filmler için ve bir kez).

## Derleme

- **.NET 10** (`net10.0`), **Jellyfin 12.4** paketleri (`Jellyfin.Controller` / `Jellyfin.Model` 12.4.0, `ExcludeAssets="runtime"`). Paket sürümü sunucudaki Jellyfin sürümüyle aynı olmalı; `targetAbi` = `12.4.0.0`.
- Yerelde SDK yok; derleme sunucuda Docker ile yapılır: `cd Jellyfin.Plugin.XtreamStrm && sh build.sh` → `out/Jellyfin.Plugin.XtreamStrm.dll` (`mcr.microsoft.com/dotnet/sdk:10.0`).
- Test projesi yok; doğrulama derleme + sunucuda Jellyfin günlüğü (`Loaded plugin: Xtream`) + gerçek oynatma ile yapılır.

## Yayın akışı

`release.ps1` (Windows, PuTTY `plink`/`pscp` ile):

```powershell
.\release.ps1 -Version 1.5.6.0 -Changelog "Aciklama" -Password <ssh sifresi> [-NoInstall]
```

Sırasıyla: csproj'da `AssemblyVersion`/`FileVersion` günceller → kaynağı sunucuya kopyalayıp `build.sh` ile derler → DLL'i `releases/xtream-strm_<sürüm>.zip` olarak paketler, **md5** alır → `manifest.json`'daki `versions` listesinin **başına** yeni kayıt ekler (`sourceUrl` = `raw.githubusercontent.com/sureyyasayin/xtream/main/releases/...`, `checksum` = md5, `targetAbi`, UTC `timestamp`) → `git commit -m "<sürüm>: <changelog>"` ve `git push origin main` → (`-NoInstall` yoksa) Jellyfin'i durdurup DLL + `meta.json`'u `config/jellyfin/data/plugins/Xtream STRM_<sürüm>/` altına kopyalar ve yeniden başlatır.

Notlar:
- Sürüm numarası `1.5.x.0` düzeninde; davranış değişikliğinde üçüncü hane artar, büyük özellikte ikinci.
- Kod değişikliği önce `claude/*` dalında PR olarak gelir; PR birleşince sürüm `release.ps1` ile **main üzerinde, kullanıcının bilgisayarındaki yerel çalışma kopyasından** çıkarılır (`C:\Users\sayin\Desktop\jellyfin iptv\xtream`). Bulut oturumundan `main`'e push 403 alabilir; yerelden push çalışır.
- `manifest.json`'u ve `releases/` zip'lerini elle düzenleme; md5 uyuşmazsa Jellyfin kurulumu reddeder.
- Changelog tek satır, Türkçe karaktersiz, kullanıcının anlayacağı dille: ne değişti, varsayılan açık mı, ayar adı ne.

## Sunucu

- Ev sunucusu: `192.168.10.76`, kullanıcı `sureyya`, Docker Compose kökü `/home/sureyya/iptv` (Jellyfin ayarları `config/jellyfin`).
- Konteynerler: **jellyfin** (linuxserver, `/dev/dri` donanım hızlandırma), **radarr**, **sonarr**, **prowlarr**, **bazarr**, **qbittorrent**, **seerr**, **wud** (What's Up Docker, imaj güncellemelerini izler), ayrıca portainer, heimdall, filebrowser, minidlna.
- Jellyfin istemcileri: ağırlıkla **LG webOS** uygulaması ve tarayıcı. Özellikler önce LG TV'de düşünülmeli.
- IPTV (`.strm`) klasörleri ile *arr yığınının indirdiği medya ayrı tutulur; Radarr/Sonarr IPTV klasörlerine yazmaz.
- **Gece zinciri (TR saati, sunucu saati UTC):** 03:00 WUD imaj güncellemeleri (`wud.watch.digest=true`; Jellyfin yalnızca bildirilir, kendiliğinden güncellenmez — yeni Jellyfin sürümü eklentiyi bozabilir, önce `targetAbi`/paket sürümünü kontrol et) → 04:00 eklenti senkronizasyonu + Jellyfin kütüphane taraması → 05:00 `/home/sureyya/iptv/scripts/gece-guncelle.py` (cron, günlük `scripts/gece-guncelle.log`): Jellyfin'in işi bitene dek bekler, Radarr/Sonarr'daki `iptv` etiketli kayıtları Jellyfin'deki TMDb/TVDB kimliğine göre yeni klasörüne bağlar, yenileri ekler (izlenmeyen), IPTV'den kalkanları kaydından siler (dosya silmez); Seerr'de Jellyfin tam taraması; `backups/seerr_movies.py`. Silme korumalı (çok silme varsa durur; `--max-delete=N`, `--dry-run`). Eklenti klasör adı düzenini değiştirirse bu betiğin sonucunu kontrol et.
- Şifreler, API anahtarları ve Xtream hesabı **bu depoya ve bu dosyaya yazılmaz** (`.env` gitignore'da). Gerekirse kullanıcıdan iste.

## Belgeler: her zaman güncel

`CLAUDE.md`, `ilerleme.md` ve `README.md` **her değişiklikte ve her sürümde** güncellenir; kod değişikliği belgeleri güncellenmeden bitmiş sayılmaz. Belge güncellemesi aynı PR'da (ya da yayın commit'inde) yer alır.

- **ilerleme.md:** Her yeni sürüm için özet tabloya bir satır ve en üste bir bölüm (ne sorun vardı, ne yapıldı, yeni ayar ve varsayılanı, nasıl test edildi). Sunucuda yapılan eklenti dışı değişiklikler tarihli ayrı bölümde. "Sıradaki / açık işler" listesini güncel tut.
- **README.md:** Kullanıcının göreceği her davranış ya da ayar değişikliği "Davranış" / "Ayarlar hakkında" bölümüne işlenir; kaldırılan ya da değişen davranışın eski anlatımı silinir. Kullanıcıya yönelik, sade Türkçe.
- **CLAUDE.md:** Yeni dosya/sınıf eklenince mimari tablosuna, yayın akışı, sunucu, derleme ya da çalışma kuralları değişince ilgili bölüme işlenir. Kullanıcı yeni bir kural ya da tercih söylediğinde buraya yazılır.
- PR açmadan önce üç dosyayı da gözden geçir; değişiklik gerekmiyorsa PR açıklamasında "belgeler güncel" diye belirt.

## Çalışma kuralları

- **Her şey eklentinin içinde olmalı (kullanıcı kuralı, 11.12.2026):** Başka bir bilgisayarda Jellyfin kurulup Xtream eklentisi yüklendiğinde, yalnızca Xtream hesabı ve kategoriler girilerek her şey düzgün çalışmalı. Düzeltme kodla ve **varsayılan ayar değeriyle** yapılır; sunucuda elle yapılan ayar (Jellyfin panelinde, `livetv.xml`'de, `encoding.xml`'de, eklenti XML'inde) çözüm sayılmaz. Jellyfin'in kendi ayarına ihtiyaç varsa eklenti onu kendisi uygular (ör. `LiveTunerSettingsService` tuner'ı ayarlar). Testte sunucuda elle bir şey değiştirdiysen, aynısının kodda varsayılan olduğunu doğrula.
- **Sunucuya kurmadan, Jellyfin'i yeniden başlatmadan, yayın çıkarmadan ya da sunucu ayarını değiştirmeden önce kullanıcıya sor.** Jellyfin yeniden başlayınca izlenen yayın kesilebilir.
- Dal adı `claude/<kisa-konu>` (ör. `claude/latin-adlar`); commit + PR aç, **birleştirmeden önce sor**. PR açıklaması Türkçe: ne, neden, nasıl test edildi.
- Aynı anda başka bir oturum aynı depoda çalışıyor olabilir: kendi dalında çalış, `main`'e doğrudan push etme (yayın betiği hariç).
- **Sağlayıcıyla test ederken seyrek dene:** art arda kanal açma, hızlı HLS geçişleri ya da sunucu yoklaması + istemci bağlantısının çakışması (hesap `max_connections=1`) sağlayıcının tüm yayınları ~10 dk 403 vermesine yol açıyor (11.12.2026'da yaşandı; API çalışmaya devam eder). Hesap durumu: `player_api.php` → `active_cons`. Kısıt varsa 3 dakikada bir tek istekle bekle.
- **Yalıtılmış kopyada denerken:** `.strm` dosyaları ve `BaseItems.Data` içindeki adresler gerçek sağlayıcıyı (hesap bilgisiyle) taşır; film/dizi açmadan önce ikisini de sahte adrese çevir ve `PlaybackInfo` adresini denetle (12.12.2026'da unutuldu, film gerçek sağlayıcıdan açıldı). `.strm` içeriğini asla ekrana yazdırma.
- Yanıtlar kısa ve teknik olmayan dille; kullanıcı sonucu ve ne yapması gerektiğini görmek ister.
