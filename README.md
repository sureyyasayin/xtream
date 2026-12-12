# Xtream STRM — Jellyfin eklentisi

Kendi Xtream hesabınızdaki film, dizi ve canlı TV kanallarını Jellyfin'e ekler. Filmler ve diziler, seçtiğiniz kategorilerden `.strm` kısayolları olarak medya klasörlerine yazılır. Dosyalar indirilmez; oynatınca doğrudan Xtream sunucusundan akar. Jellyfin bunları normal film/dizi gibi tanır (afiş, özet, izlenme durumu vb.). Canlı kanallar Jellyfin'in **Canlı TV** bölümüne yayın akışıyla (EPG) birlikte eklenir.

**Eklenti hiçbir kanal, film ya da içerik listesi içermez ve dağıtmaz.** Yalnızca sizin girdiğiniz Xtream hesabını Jellyfin'e bağlar; hesabın ve içeriğin kullanımından hesap sahibi sorumludur.

## Gereksinimler

- **Jellyfin 12.4** veya üzeri (Docker ya da doğrudan kurulum).
- Bir Xtream (Xtream Codes API) hesabı: sunucu adresi, kullanıcı adı ve şifre.

## Kurulum

1. Jellyfin → **Kontrol Paneli → Eklentiler → Depolar → +** ile şu adresi ekleyin:

   ```text
   https://raw.githubusercontent.com/sureyyasayin/xtream/main/manifest.json
   ```

2. **Katalog** sekmesinden **Xtream STRM** eklentisini kurun ve Jellyfin'i yeniden başlatın.

Yeni sürümler aynı depodan gelir; Jellyfin eklentiyi kendiliğinden günceller (yeniden başlatınca devreye girer).

## Kullanım

1. **Kontrol Paneli → Eklentiler → Xtream STRM** sayfasını açın.
2. Xtream adresini (ör. `http://sunucu.com:8080`), kullanıcı adını ve şifreyi girip **Kaydet ve bağlantıyı test et**'e basın.
3. Açılan listelerden istediğiniz film, dizi ve canlı TV kategorilerini işaretleyin. Seçim yapılmayan türden içerik alınmaz.
4. Film ve dizi klasörlerinin, Jellyfin'deki film ve dizi kütüphanelerinizin klasörleri olduğunu kontrol edin. Varsayılanlar `/data/movies` ve `/data/tvshows`'dur; kütüphaneleriniz başka klasördeyse bunları değiştirin (Docker'da container içindeki yolu yazın).
5. **Kaydet ve şimdi senkronize et**'e basın. İlerleme **Zamanlanmış Görevler** altında görünür.

Senkronizasyon her gece 04:00'te kendiliğinden tekrarlanır; saat Zamanlanmış Görevler'den değiştirilebilir.

Bilgileriniz yalnızca kendi Jellyfin sunucunuzda saklanır. Eklenti yalnızca sizin girdiğiniz Xtream sunucusuyla konuşur, başka hiçbir yere veri göndermez.

## Şifre gizliliği

Xtream yayın adreslerinin içinde kullanıcı adı ve şifre bulunur. Eklenti varsayılan olarak bunları `.strm` dosyalarına yazmaz; dosyalara eklentinin imzalı adresi yazılır (`http://jellyfin-adresi/XtreamStrm/Play/...`). Böylece şifre dosyalarda, Jellyfin arayüzünde ve kütüphane bilgilerinde görünmez; hesap ya da adres değişince dosyaların yeniden yazılması da gerekmez.

- **Yönlendirme (varsayılan):** Oynatma başlarken eklenti asıl adrese yönlendirir; film doğrudan sağlayıcıdan akar, sunucuya ek yük binmez. Teknik bilgisi olan bir kütüphane kullanıcısı oynatma sırasında asıl adresi yine de görebilir.
- **Sunucu üzerinden aktarma (isteğe bağlı):** Ayarlardan açılırsa film ve diziler sunucu üzerinden aktarılır, şifre hiçbir cihaza ulaşmaz. Sunucuyu güvenmediğiniz kişilerle paylaşıyorsanız açın; dışarıdan izlerken sunucunuzun internet bağlantısını kullanır.
- **Jellyfin adresi:** Oynatıcıların Jellyfin'e ulaştığı adres gerekir. Ayarlarda boş bırakılırsa `JELLYFIN_PublishedServerUrl` kullanılır; ikisi de yoksa şifre gizlenemez ve senkronizasyon özeti bunu bildirir.
- Her adres sunucuya özel gizli bir anahtarla imzalıdır; imzasız ya da değiştirilmiş adres reddedilir.
- Canlı TV kanal listesi sunucuda ayrı bir dosyada durur ve kullanıcılara gösterilmez.

## Ayarlar hakkında

- **İstekler arası bekleme:** Çoğu Xtream sağlayıcısı kısa sürede çok istek gelince bir süre yanıt vermez. Varsayılan 2500 ms çoğu sağlayıcı için güvenlidir; sağlayıcınız izin veriyorsa düşürebilirsiniz.
- **Aynı anda izlenebilecek kanal sayısı:** Hesabınızın bağlantı sınırını girin (çoğu hesapta 1). 0 sınırsız demektir.
- **Aynı kanalın farklı kaliteleri:** Birçok sağlayıcı aynı kanalı HD, UHD, 4K gibi ayrı kategorilerde verir. Canlı TV'de her türün tek bir kalite kategorisini seçerseniz kanal listesi ve kumandayla kanal geçişi daha düzenli olur.

## Davranış

- Film: `Film Adı (Yıl) [tmdbid-123]/Film Adı (Yıl).strm`
- Dizi: `Dizi Adı (Yıl)/Season 01/Dizi Adı (Yıl) S01E01.strm`
- Canlı TV: seçilen kategorilerdeki kanallar Jellyfin'in **Canlı TV** bölümüne "Xtream" adlı tuner olarak eklenir; yayın akışı (EPG) yalnızca bu kanallara süzülerek bağlanır. Canlı TV kapatılırsa tuner kaldırılır.
- Canlı kanalları cihaz doğrudan Xtream'den açar (varsayılan açık; Canlı TV ve Xtream Canlı TV kutusu): LG TV kanalı `.ts`, tarayıcı ve telefon HLS (`.m3u8`) olarak sağlayıcıdan kendisi çeker. Sunucu yayına hiç dokunmaz: yayını tamponlamaz, yoklamaz, dönüştürmez (ffmpeg çalışmaz); 4K kanallar da cihazda çözülür. Kanal yarım saniyede açılmaya başlar (eskiden sunucu önce 3 sn bekleyip kanalı yokluyordu). Jellyfin kapansa ya da yeniden başlasa da izlenen kanal sürer. Bu açıkken kanal sayısı sınırı uygulanmaz ve aynı kanalı izleyen her cihaz sağlayıcıya ayrı bağlanır. Yeni kurulumda ek ayar gerekmez; Jellyfin'in Canlı TV tuner ayarlarını eklenti kendisi yapar. "Yayınları sunucu üzerinden aktar" açıksa çalışmaz. Ayar: **Canlı kanalları cihaz doğrudan Xtream'den açsın**.
- Kategoriler korunur: Jellyfin kanal kategorisi saklamadığı için kanallar Xtream kategorilerinin sırasıyla dizilir ve her kategori kendi numara bloğunu alır (ör. ULUSAL 1–31, HABER 101–145, SPOR 201–234). Jellyfin'in kanal listesi ve rehberi numaraya göre sıralandığından kategoriler bir arada görünür; numaradan da kategori anlaşılır.
- **Xtream kutuları:** Jellyfin'deki Filmler, Diziler ve Canlı TV olduğu gibi kalır; ana sayfada (Medyam) ayrıca **Xtream Canlı TV**, **Xtream Filmler** ve **Xtream Diziler** kutuları görünür. İçlerinde Xtream kategorileri Xtream'deki sırayla klasör olarak durur (diziler: kategori → dizi → sezon → bölüm). Veriler senkronizasyonun yazdığı katalogdan okunur, gezinirken Xtream'e istek gitmez. Her kutu ayarlardan ayrı ayrı açılıp kapatılabilir.
- Xtream Filmler / Diziler'de bir film, dizi ya da bölüme tıklanınca kütüphanedeki kartı açılır (afiş, özet, izlenme durumu ortak; LG webOS uygulaması ve tarayıcı). Bu da ayarlardan kapatılabilir; kapalıyken kutudaki kopya açılır ve izlenme durumu ayrı tutulur.
- Xtream hesabı ya da adresi değişince Jellyfin'de kalan eski (artık açılmayan) kanal kayıtları kendiliğinden temizlenir.
- LG TV'de doğrudan oynatma (varsayılan açık): LG webOS Jellyfin uygulaması Xtream film, dizi ve kanallarını normalde Jellyfin üzerinden çeker (panelde yine "Doğrudan oynatma" yazar), bu yüzden Jellyfin kapanınca oynatma durur. Eklentinin web arayüzüne eklediği betik uygulamaya uzak video desteğini açar; TV sağlayıcıya kendisi bağlanır ve Jellyfin kapansa da izlenen içerik sürer. Ayar değişince TV'de Jellyfin uygulamasını yeniden açın.
- **Kanal açılmazsa yedeğe geçer** (varsayılan açık; ayar: "Kanal açılmazsa aynı kanalın HD/yedek sürümünü aç ve ekranda bilgi ver"): sağlayıcı bir kanalı vermezse (ör. 403), aynı kanalın yedek ya da başka kalitedeki sürümü kendiliğinden açılır ve TV'de/tarayıcıda kısa bir mesaj çıkar (ör. "VIASAT HISTORY UHD şu an sağlayıcıda açılmıyor; yerine VIASAT HISTORY 4K açıldı."). Önce seçtiğiniz kanallardaki aynı kalite yedeği (UHD → 4K, UHD YEDEK), sonra seçmediğiniz kategorilerdeki HD gibi diğer sürümler denenir (en fazla 3). Hiçbiri açılmazsa nedeni mesajla söylenir; kısa sürede birden çok kanal reddedildiyse "1 dakika bekleyip tekrar deneyin" denir (çok hızlı kanal değiştirince sağlayıcı kısa süre kanal açmayı durdurabiliyor). Kanal açılırken sağlayıcıya yalnızca kanalın açılıp açılmayacağı sorulur; yayın sunucudan geçmez, cihaz kanalı (ya da yedeğini) doğrudan sağlayıcıdan açar. Diğer sürümlerin listesi her gece senkronizasyonda güncellenir. Her ayarda çalışır, elle ayar gerekmez. Not: Jellyfin'i bilgisayarda **http** adresiyle açınca, sesi MP2 olan bazı kanalları tarayıcı (Chrome, Firefox) çalamaz; bu kanallar TV uygulamasında ya da https adresle açılır.
- **https adresle açınca canlı TV sunucu üzerinden gelir:** Jellyfin'i tarayıcıda https adresle (ör. modemin verdiği `…keenetic.pro` adresi) açınca tarayıcı sağlayıcının http yayınını güvenlik nedeniyle engeller. Bu durumda canlı kanal Jellyfin üzerinden verilir: görüntü olduğu gibi kopyalanır, ses gerekirse tarayıcının çalabileceği biçime çevrilir (MP2 sesli kanallar da açılır). Biraz sunucu yükü olur (gerekirse donanım hızlandırma kullanılır). TV uygulaması ve http adresle açılan tarayıcı yine doğrudan sağlayıcıdan oynatır. Elle ayar gerekmez.
- Art arda yeniden deneme koruması (varsayılan açık): kanal açılamayınca oynatıcı saniyede birkaç kez yeniden dener; sağlayıcı (Cloudflare) bunu saldırı sayıp ev bağlantısını dakikalarca engelleyebilir. Jellyfin Canlı TV'de bir kanal 1 dakikada 3 kez açılamazsa o kanal 3 dakika yeniden denenmez (çalışan yayınlar etkilenmez). Xtream Canlı TV kutusundan açılan `.ts` kanallarda ayrıca bir kanal 30 saniyede 6'dan, tüm kanallar 1 dakikada 15'ten fazla açılmak istenirse 90 saniye sağlayıcıya bağlanılmaz; sunucu üzerinden aktarırken sağlayıcı reddederse (403, 429…) 3 dakika beklenir. Ayarlardan kapatılabilir.
- Kumandayla kanal değiştirme (LG webOS Jellyfin uygulaması ve tarayıcı): canlı kanal izlerken **CH+ / CH-** ve alt çubuk kapalıyken **Yukarı / Aşağı** sonraki / önceki kanala geçer; **rakam** tuşları kanal numarasına gider; **Yeşil** tuş bir önceki kanala döner; **Kırmızı / Mavi** önceki / sonraki kategorinin ilk kanalına atlar. Art arda basınca ekranda kanal adı ve kategorisi görünür, tuş bırakılınca son seçilen kanal açılır. Tek bağlantılı hesapta da çalışır: aynı cihaz yeni kanal isteyince önceki yayını kapatılır (başka cihazların yayınlarına dokunulmaz). Bu, "Xtream Canlı TV" kutusundan açılan kanallar için de geçerlidir. Eklenti bunun için Jellyfin web arayüzüne küçük bir betik ekler (Jellyfin dosyalarına dokunmaz); ayarlardan kapatılabilir. Samsung (Tizen), Android TV ve diğer yerel uygulamalar arayüzü kendi içinde taşıdığı için bu özellik orada çalışmaz; canlı TV'nin kendisi her uygulamada çalışır.
- **TV'de kanal listesi** (varsayılan açık; ayar: "İzlerken liste"): canlı kanal izlerken **Sol ok** (alt çubuk kapalıyken) ya da **Sarı** tuş ekranın solunda listeyi açar. Solda Xtream kategorileri, yanında seçili kategorinin kanalları (logo, numara, şu an oynayan program) görünür; yayın arkada oynamaya devam eder. Yukarı / Aşağı gezer, **OK** kanalı açar, **Sol** kategorilere döner, **Geri** kapatır; CH+ / CH- sayfa sayfa, Kırmızı / Mavi kategori kategori ilerler. LG kumandasını işaretçi olarak kullanırken sol kenarda çıkan "Kanallar" düğmesine tıklayıp kanala tıklayabilirsiniz. Liste 30 saniye dokunulmazsa kapanır.
- **Film ve dizi izlerken liste** (aynı ayar): film ya da dizi izlerken **Yukarı ok** (alt çubuk kapalıyken) ya da **Sarı** tuş listeyi açar; Sol / Sağ her zamanki gibi ileri-geri sarar, alt çubuk Aşağı ya da OK ile gelir. Filmde solda Xtream film kategorileri, yanında afişleriyle filmler; dizide solda sezonlar, yanında bölümler görünür. Dizide "Tüm diziler" (ya da sezonlardayken Sol) Xtream dizi kategorilerine götürür. Yarım kalan film ya da bölüm kaldığı yerden açılır. İzlenme durumu listede görünür.
- **Bilgisayarda izlerken liste** (aynı ayar): tarayıcıda canlı TV, film ya da dizi izlerken fareyi oynatınca sol kenarda çıkan düğme ("Kanallar", "Filmler", "Bölümler") ya da **S** tuşu aynı listeyi açar; canlı TV'de Sol ok da açar. Tıklanan kanal, film ya da bölüm açılır; tekerlek ve sağdaki çubuk kaydırır, oklar ve Enter da çalışır, **Esc** ya da boş alana tıklama kapatır. Jellyfin'in kendi kısayolları (oklarla ses ve sarma, F tam ekran, M ses kapatma) değişmez.
- **Telefon ve tablette izlerken liste** (aynı ayar): izlerken ekrana dokununca sol kenarda çıkan düğme listeyi açar. Parmakla kaydırılır; dik tutulan telefonda önce izlediğinizin bulunduğu liste gelir, ‹ kategorilere döner, ✕ ya da telefonun Geri tuşu yalnızca listeyi kapatır. iPhone/iPad'de resmi Jellyfin uygulamasında ve Safari'de, Android'de tarayıcıda çalışır. **Jellyfin Android uygulamasında** canlı kanallar, uygulamada ayar değiştirmeden listeli oynatıcıda açılır; o oynatıcının açamadığı (sesi ya da görüntüsü çözülemeyen) kanal kendiliğinden uygulamanın kendi oynatıcısına geçer, orada liste görünmez. Film ve dizilerde uygulama kendi oynatıcısını kullanır; listeyi orada da isterseniz uygulamanın istemci ayarlarında oynatıcı türünü "Web oynatıcı" yapın. Arayüzü sunucudan almayan uygulamalarda (Swiftfin, Findroid, Infuse gibi) liste yoktur.
- **Listenin başındaki özel bölümler** (aynı ayar; TV, bilgisayar, telefon ve tablet):
  - **Ara:** kanal adı ya da numarası, film ya da dizi adı yazılır; Türkçe harf ve büyük/küçük harf fark etmez, filmlerde özgün ad da aranır (ör. `inception` → Başlangıç).
  - **Favoriler:** satırdaki kalbe basınca, kumandada **OK** basılı tutulunca ya da **Yeşil** tuşla eklenir ve çıkarılır. Jellyfin hesabına yazılır, bütün cihazlarda aynıdır. Favori kanal varsa kanal listesi doğrudan Favoriler ile açılır; Sol ok kategorilere döner.
  - **Son izlenenler:** son açılan 20 kanal, 30 film ya da 30 dizi.
  - **Son eklenen filmler**, **Son eklenen diziler** ve **Yeni bölüm gelenler**: sağlayıcının verdiği bilgiye göre en yeni 100 içerik, yeniden eskiye; her gece senkronizasyonla yenilenir.
  - **Favorilerimden yeni bölümler** (dizi): favori dizilerinizden son 30 günde bölüm gelen ve o bölümü henüz izlemedikleriniz; yoksa görünmez.
- **Ana sayfada favori dizilerin yeni bölümleri** (varsayılan açık): Jellyfin'de kalple işaretlediğiniz dizilere son 30 günde gelen ve izlemediğiniz bölümler, ana sayfada "Sıradaki" satırının altında **Favorilerimden yeni bölümler** satırında görünür. Her dizi tek karttır: kart ilk izlenecek yeni bölümü açar, köşedeki sayı kaç yeni bölüm olduğunu, alttaki yazı ne zaman geldiğini söyler. İzlenince kart kalkar; yeni bölüm yoksa satır hiç görünmez. Her kullanıcı kendi favorilerini görür; kendi dosyalarınızdaki favori diziler de dahildir. Arayüzü sunucudan almayan uygulamalarda (Android TV, Swiftfin gibi) görünmez. Aynı diziye kendi eklediğiniz bölümler de sayılır (iki klasör aynı kütüphanedeyse).
- **Film ve dizi sayfası** (varsayılan açık; ayar: "Ek bilgiler ve serinin filmleri"): Jellyfin'in sayfasına TMDb'den durum, vizyon ve dijital yayın tarihleri, orijinal dil, yapım ülkesi, bütçe, hasılat, yapımcı, kurgu, müzik, dizide kanal, sonraki bölüm ve toplam sezon/bölüm sayısı, Türkiye'de yayınlandığı yerler (JustWatch) eklenir. Film bir serinin parçasıysa serinin bütün filmleri sırayla görünür; kütüphanede olmayanlar soluk, henüz çıkmamış olanlar "Yakında" yazılıdır.
- **Kesilen canlı yayına yeniden bağlanma** (varsayılan açık): tarayıcıda canlı kanal izlerken sağlayıcı yayını kısa süre keserse oynatıcı kapanmaz, arka planda en fazla 1,5 dakika yeniden bağlanmayı dener. Kısa kesintiler hiç fark edilmez, uzun olanlarda ekranda "Yayın kesildi, yeniden bağlanılıyor…" yazar. LG TV ve iPhone'un kendi oynatıcısında etkisi yoktur.
- **Sağlayıcının bilgileri** (varsayılan açık): TMDb'de bulunamayan ya da bilgisi eksik olan film ve dizilerde özet, tür, oyuncu, yönetmen, fragman, süre, afiş ve arka plan sağlayıcıdan alınır. Yalnızca boş alanlar dolar, elle girdiğiniz ya da kilitlediğiniz bilgiler değişmez. Film bilgileri sağlayıcıyı yormamak için gecede en fazla 400 film için alınır; ilk kurulumda birkaç gecede tamamlanır.
- **İngilizce kalan açıklamalar** (varsayılan açık): Jellyfin bir bilgiyi çekerken TMDb cevap vermezse ya da Türkçesi yoksa açıklamayı başka kaynaklardan İngilizce yazar ve sonra kendiliğinden düzeltmez. Eklenti her kütüphane taramasından sonra klasörlerindeki film, dizi ve bölümlerde İngilizce kalan açıklamaları kütüphanenin diline çevirir: önce TMDb'deki Türkçe metin, yoksa sağlayıcının özeti kullanılır. İkisinde de yoksa İngilizcesi kalır ve 30 gün sonra yeniden bakılır. Kilitlediğiniz içerik ve alanlara dokunulmaz. Sunucuyu yormamak için bir taramada en fazla 10 dakika çalışır, kalanı sonraki taramada sürer.
- **Temalar** (varsayılan açık; ayar: "Jellyfin arayüzüne seçilebilir temalar ekle"): Jellyfin'in görünümü için 10 hazır tema gelir. Seçmek için sağ üstteki **kullanıcı simgesi → Ayarlar → Tema**; seçim anında uygulanır ve yalnızca o cihazda geçerlidir (ör. TV'de Performans, bilgisayarda Görsel Şölen). Temalar: **Performans** (en hızlısı, TV ve eski cihazlar), **Dinamik** (arka plan seçilen afişin rengine bürünür), **Görsel Şölen** (gezen ışıklar, parlayan kartlar, buzlu cam), **Sinema** (siyah ve altın; seçilen afiş aydınlanır), **Buzlu Cam**, **Gece Mavisi**, **Zümrüt**, **Gün Batımı**, **Sade** (siyah beyaz) ve **Klasik** (Jellyfin'in kendi görünümü). Tema seçilmemiş cihazlarda eklenti ayarlarındaki "Varsayılan tema" kullanılır (Dinamik). Jellyfin'de "Açık" renk teması seçiliyse dokunulmaz; cihazda "hareketi azalt" ayarı açıksa hareketler kapanır.
- Bir film sağlayıcıda boş geliyorsa (dosyası bozuk ya da kaldırılmış), aynı adlı ve aynı yıllı başka bir kopyası (ör. 4K yerine HD kategorisindeki) kendiliğinden açılır.
- Sağlayıcıda adı Latin dışı bir alfabeyle (Kiril, Korece, Çince...) yazılmış film ve diziler, Jellyfin'in bulduğu Türkçe ya da İngilizce adlarıyla klasörlenir (ör. `Поводир (2014)` yerine `The Guide (2014)`). Ad doğrudan TMDb'den alınır (Türkçe, yoksa İngilizce; Jellyfin'in kendi TMDb anahtarıyla, her içerik için bir kez). Sağlayıcının TMDb kimliği yanlışsa (özgün adı tutmuyorsa) ad ve yılla aranır ve doğru kimlik klasör adına `[tmdbid-…]` olarak yazılır. TMDb'de bulunamazsa Jellyfin'in kütüphanedeki adı kullanılır. Kısmen Latin dışı adlar da (ör. `逃走中 Battle Royal`) kapsanır. Kütüphane taramasından sonra Jellyfin'de görünen ad da bu adla değiştirilir ve kilitlenir (TMDb'de Türkçe çeviri yoksa Jellyfin özgün adı gösteriyordu). Xtream'e ek istek gitmez. Eski klasördeki kısayollar normal temizlikle kaldırılır. Ayarlardan kapatılabilir.
- Adında ` - ` ile eklenmiş parça olan ve TMDb kimliği bilinmeyen filmler (ör. `Dune - Çöl Gezegeni - Bölüm Bir (2021)`, `Çılgın Sürücü - Stuber`) TMDb'de parça parça aranır (`A: B`, ilk parça, son parça…, yılla). Bulunan kimlik klasör adına `[tmdbid-…]` olarak yazılır, Jellyfin filmi doğru eşleştirir. Jellyfin'in zaten eşleştirdiği filmlere dokunulmaz; her film için bir kez sorulur. Ayarlardan kapatılabilir.
- Dizilerde yalnızca emin olunan TMDb eşleşmesi (varsayılan açık): sağlayıcının verdiği TMDb kimliği ad ve yılla denetlenir (TMDb kaydının Türkçe, özgün ya da başka bir adı sağlayıcı adıyla aynı ya da çok yakın, yıl en fazla 1 farklı olmalı). Tutmazsa dizi TMDb'de ad ve yılla aranır. Emin olunan bir kayıt bulunamazsa (çoğu kısa Çin/Kore dizisi TMDb'de yok) klasöre kimlik yazılmaz ve klasöre kilitli bir `tvshow.nfo` konur: Jellyfin internette arama yapmaz, dizi alakasız bir diziye bağlanmaz (ör. `Kalbinin Son Atışı` artık `Sons of Anarchy` olmaz); adı, yılı, açıklaması ve afişi sağlayıcıdan gelir. Her dizi bir kez denetlenir; eşleşmeyenler 30 günde bir yeniden aranır (TMDb'ye sonradan eklenirse bağlanır). Xtream'e ek istek gitmez. Ayar: **Dizileri yalnızca TMDb'de emin olunan kayda bağla**.
- Filmlerde de yalnızca emin olunan TMDb eşleşmesi (varsayılan açık): dizilerdeki kurallarla sağlayıcının TMDb kimliği ad ve yılla denetlenir, tutmazsa TMDb'de aranır. Emin olunan kayıt yoksa klasöre kimlik yazılmaz ve kısayolun yanına kilitli bir `.nfo` konur; Jellyfin filmi alakasız bir kayda bağlamaz (ör. `Ford ve Ferrari` artık `Alvin ve Sincaplar` olmaz). Sağlayıcı kimlik vermemişse ve Jellyfin filmi zaten doğru eşleştirmişse klasöre dokunulmaz. Her film bir kez denetlenir; bir senkronizasyonda en fazla 4000 içerik sorulur, kalanlar sonraki gecelere kalır. Ayar: **Filmleri yalnızca TMDb'de emin olunan kayda bağla**.
- Yılı ada bitişik yazılmış film adları ayrılır: `Rio2011` → `Rio (2011)`, `Up2009` → `Up (2009)`. Sağlayıcının yılı çok farklıysa (ör. ad bir sayıyla bitiyorsa) ayrılmaz. **Bitişik adları düzelt** ayarına bağlıdır.
- Sağlayıcıda boşluksuz bitişik yazılmış adlar (ör. `AfterTruthDisinformationandtheCostofFakeNews`) düzeltilir. Doğru ad ve TMDb kimliği Xtream film künyesinden (`get_vod_info`, yalnızca bu filmler için ve bir kez) alınır. Künyede de yoksa ad büyük harflerden bölünür. Jellyfin'in yine tanımadıkları için ayarlardaki **Elle ad düzeltmeleri** kutusuna `sağlayıcıdaki ad = Doğru Ad tt1234567` yazılır; IMDb/TMDb kimliği klasör adına eklenir (`[imdbid-tt1234567]`), Jellyfin bilgileri doğrudan bu kimlikle bulur.
- Aynı isimde bir klasör zaten varsa (kendi dosyalarınız) o içerik atlanır; mevcut dosyalarınıza dokunulmaz.
- Xtream listesinden kalkan ya da seçimi kaldırılan kategorilere ait kısayollar silinir (ayarlardan kapatılabilir). Yalnızca eklentinin kendi oluşturduğu dosyalar silinir.
- Sunucuya ulaşılamazsa hiçbir dosya silinmez.
- Değişmeyen dizilerin bölüm listesi tekrar indirilmez.

Ayar sayfası yalnızca Türkçedir.

## Derleme

Docker yeterlidir, .NET SDK kurmak gerekmez:

```sh
cd Jellyfin.Plugin.XtreamStrm
sh build.sh        # çıktı: out/Jellyfin.Plugin.XtreamStrm.dll
```

## Lisans

[MIT](LICENSE) — herkes ücretsiz kullanabilir, değiştirebilir ve paylaşabilir; telif satırı korunmalıdır. Yazılım olduğu gibi, hiçbir garanti verilmeden sunulur.
