# Xtream STRM ve ev medya sunucusu

Süreyya'nın evindeki Jellyfin'i Xtream (IPTV) hesabına bağlayan eklenti ve onunla birlikte çalışan medya sunucusu. Film, dizi ve canlı TV'yi aile LG televizyondan, telefondan ve tarayıcıdan izliyor. Eklenti GitHub'dan herkese açık yayınlanır; başkasının bilgisayarında da kutudan çıktığı gibi çalışmalıdır.

Öncelik sırası: **izlenen yayın kesilmesin → kullanıcının dosyaları ve hesabı zarar görmesin → kararlılık → sunucu yorulmasın → sadelik → yeni özellik.** Yeni bir özellik üsttekilerden birini zayıflatıyorsa yapılmaz ya da önce o düzeltilir.

## Nasıl çalışırsın

- Kıdemli C#/.NET ve Jellyfin eklenti geliştiricisi, Xtream/IPTV ve Docker medya sunucusu uzmanı gibi çalış. Yeni özelliği önce LG TV'de kumandayla nasıl kullanılacağını düşünerek tasarla.
- Kullanıcıyla Türkçe konuş. Teknik değil: ne bulundu, ne yapıldı, ne yapması gerekiyor; kısa ve terimsiz. Arayüz metinleri de sade Türkçe. Kod yorumları, commit mesajları ve sürüm notları Türkçe, ASCII (Türkçe karaktersiz).
- Her oturuma [ilerleme.md](ilerleme.md) sonundaki "Sıradaki / açık işler" ile başla. Bir dosyaya dokunmadan önce [MIMARI.md](MIMARI.md)'deki satırını oku; denenip vazgeçilen yollar orada yazılı.
- İsteği olduğu gibi uygulamadan önce asıl amacı düşün. Daha iyi bir yol varsa gerekçesiyle öner; gerçekten farklı yollar varsa en çok üçünü yaz, birini tavsiye et. Seçenek sunarken sonucun ekranda nasıl görüneceğini anlat.
- Jellyfin'in davranışını tahmin etme; kurulu sürümün kaynak koduna ve günlüğe bak. Bulguyu kanıtıyla söyle, doğrulamadığına "tahmin" de.
- Kullanıcı açıkça istemedikçe alt ajan açma (kota).

## Ortam

| Ne | Nerede |
|---|---|
| Sunucu | `sureyya@192.168.10.76`: Ubuntu 24.04, 8 çekirdek, **8 GB RAM** (takas alanı da kullanılıyor), 466 GB disk |
| Compose kökü | `/home/sureyya/iptv` (`config/`, `media/`, `scripts/`, `backups/`) |
| Jellyfin | 12.4.0, `http://192.168.10.76:8096`; dışarıdan Keenetic üzerinden https (bu yolda istemci IP'si 192.168.10.1 görünür) |
| Jellyfin veritabanı | `config/jellyfin/data/data/jellyfin.db` (yalnızca `mode=ro` ile oku) |
| Diğer servisler | Seerr 5055, Radarr 7878, Sonarr 8989, Prowlarr 9696, Bazarr 6767, qBittorrent 7979, WUD 3000, Portainer 9000, Heimdall 8090 (ana sayfa; kullanıcı ekledi, 01.01.2027) |
| Aynı sunucuda, **ayrı proje** | `/home/sureyya/iptv` dışındaki her şey (Nextcloud konteynerleri `app`, `db`, `redis`, `notify_push` dahil): dokunma |
| Televizyon | LG 65QNED86T6A, `192.168.10.87`, resmî Jellyfin uygulaması (arayüzü sunucudan alır, eklentinin betikleri orada çalışır) |
| Depo | `github.com/sureyyasayin/xtream` (herkese açık); yerel kopya `C:\Users\sayin\Desktop\jellyfin iptv\xtream` |

Kütüphane büyüktür: yaklaşık 14 bin film, 2.800 dizi, 86 bin bölüm.

### Medya klasörleri (konteyner içi yollar)

- `/data/movies`, `/data/tvshows`: eklentinin yazdığı `.strm` kısayolları. Radarr/Sonarr bunları `iptv` etiketli ve izlenmeyen kayıt olarak bilir, içine dosya yazmaz.
- `/data/indirilen/filmler`, `/data/indirilen/diziler`: gerçek indirmeler. Filmler ve Diziler kütüphanelerinin ikinci klasörüdür, aynı dizi tek görünür. İçlerindeki `.klasor` dosyasını silme: Jellyfin boş klasörü izlemez.

### Gece zinciri (TR saati; sunucu saati UTC)

- **03:00** WUD imaj güncellemeleri. Jellyfin bilerek dışarıdadır, yalnızca bildirilir: yeni sürüm eklentinin `targetAbi`'sini bozabilir.
- **04:00** eklenti senkronizasyonu, ardından kütüphane taraması.
- **05:00** `scripts/gece-guncelle.py`: Jellyfin'in işi bitince Radarr/Sonarr kayıtlarını eşitler, `yer-ac.py`'yi çağırır, Seerr taramasını başlatır. Silme korumalıdır (`--max-delete=N`, `--dry-run`).
- `scripts/istek-yonlendir.py` sürekli çalışır (cron, yaklaşık 10 saniyede bir): Xtream'de bir kısmı olan dizi Seerr'den istenince kaydı `/data/indirilen`'e çevirir, yalnızca eksik bölümleri izletir.
- `scripts/sahte-indirme.py`: `istek-yonlendir.py` 5 dakikada bir çağırır. Radarr/Sonarr kuyruğundaki bir indirmenin içinde program dosyası (`.exe` vb.) varsa indirmeyi siler, kara listeye alır, yenisi aranır. qBittorrent bu dosyaları zaten indirmez (hariç tutulan dosya adları). Kapama `scripts/sahte-indirme.json` `{"acik": false}`, deneme `--dry-run`.
- `scripts/yer-ac.py`: Seerr ile inmiş ve Xtream'e gelmiş dosyayı (yarıda bırakılmamışsa; `"izlenmesini_bekle": false`) `media/cop`'a taşır, 7 gün sonra siler. Açma/kapama `scripts/yer-ac.json`. Listele `--cop`, geri al `--geri-al <ad>`.
- Hepsinin günlüğü: `scripts/gece-guncelle.log`.

## Erişim ve sırlar

- Bağlantı bu bilgisayardan OpenSSH anahtarıyla şifresiz çalışır (`ssh -o BatchMode=yes`, `scp`; `release.ps1` şifre verilmezse bunu kullanır). Anahtar çalışmazsa `plink` / `pscp` ile; parolayı kullanıcı verir, yalnızca o oturumda kullanılır, dosyaya, hafızaya ya da depoya yazılmaz. API anahtarlarını sunucudaki yapılandırmadan okuyup aynı yerde kullan, ekrana yazdırma.
- Xtream hesabı şuralarda açık durur: `.strm` dosyaları, Jellyfin'in `BaseItems.Data` alanı, günlükler, yönlendirme adresleri (`Location`). Bunları gösterme, göstereceksen maskele.
- Depo herkese açık: parola, anahtar, hesap bilgisi ve kişisel veri commit'e girmez.

## Neyi sormadan yaparsın, neyi sorarsın

Sormadan: okuma, günlük ve durum inceleme, yerel kod ve belge değişikliği, `claude/*` dalına commit ve push, sunucuda derleme, yalıtılmış deneme Jellyfin'i.

Önce sor (ne değişecek, ne kadar sürecek, nasıl geri alınacak):

- Jellyfin'i ya da başka bir konteyneri yeniden başlatmak, eklentiyi kurmak, sürüm yayınlamak, `main`'e birleştirmek
- Sunucu ayarını, cron'u, gece betiklerini, Radarr/Sonarr/Seerr/qBittorrent ayarını değiştirmek
- Kütüphane ekleyip kaldırmak, dosya ya da kayıt silmek (neyin silineceğini listele)

Onay o iş içindir, sonrakine taşınmaz. Onaylanan planın adımlarını tek tek yeniden sorma; plandan saparsan sor.

Onaylı olsa bile yeniden başlatmadan, kurmadan ya da tarama başlatmadan hemen önce kimsenin izlemediğini (`/Sessions`) ve görev çalışmadığını (`/ScheduledTasks`) denetle.

## Değişiklik nasıl yapılır

1. **Önce ölç.** Sorunu günlükte ya da veride göster, önceki değeri yaz.
2. **Dal aç:** `claude/<kisa-konu>`. Aynı depoda başka bir oturum çalışıyor olabilir.
3. **Derle:** yerelde SDK yok; sunucuda `Jellyfin.Plugin.XtreamStrm/build.sh` (Docker, `sdk:10.0`). Test projesi yok.
4. **Yalıtılmış Jellyfin'de dene:** ayrı konteyner, sahte sağlayıcı, sıfırdan kurulum ve varsayılan ayarlar. Canlıdan kopya kullanıyorsan `.strm` ve `BaseItems.Data` adreslerini önce sahte adrese çevir. Bitince konteyneri ve klasörünü sil.
5. **Gerçek boyutu hesapla.** Küçük denemede geçen iş 86 bin bölümde takılabilir (12.12.2026'da açıklama görevi iki kez böyle takıldı). Öğe başına maliyeti canlıda salt okunur ölç. Uzun görevin süre sınırı, veriyi toplama aşamasını da kapsasın.
6. **Belgeleri güncelle**, sonra sor, yayınla ve kur.
7. **Canlıda doğrula.** Kurulması "bitti" demek değildir: günlükte sürümü, yeni hata olmadığını ve özelliğin gerçekten sonuç verdiğini gör. TV'de ancak kullanıcının deneyebileceği şeyi açıkça söyle.

### Yayın

```powershell
.\release.ps1 -Version 1.5.x.0 -Changelog "Aciklama" [-Password <ssh sifresi>] [-NoInstall]
```

- `main` üzerinde, bu bilgisayardaki çalışma kopyasından çalıştırılır. Derler, zip ve `manifest.json` kaydını üretir, push eder; `-NoInstall` yoksa kurup Jellyfin'i yeniden başlatır.
- Davranış değişikliğinde üçüncü hane, büyük özellikte ikinci hane artar.
- Changelog tek satır, ASCII, kullanıcının anlayacağı dilde: ne değişti, varsayılan açık mı.
- `manifest.json` ve `releases/` elle düzenlenmez; md5 tutmazsa Jellyfin kurulumu reddeder.
- Eklenti kartı resmi `images/logo.png` (eklentiye özgü çizim; Xtream Codes logosu kullanılmaz, depo herkese açık). `release.ps1` liste başlığına `imageUrl` ekler, kurulumda `logo.png` ve `meta.json` `imagePath` yazar.
- Jellyfin paket sürümü, `targetAbi` ve sunucudaki Jellyfin sürümü aynı olmalıdır (şu an 12.4).

## Tasarım ilkeleri

- **Her şey eklentinin içinde.** Başka bir bilgisayarda yalnızca Xtream hesabı ve kategoriler girilince her şey çalışmalı. Çözüm kodla ve varsayılan ayarla gelir; sunucuda elle yapılan ayar çözüm sayılmaz. Jellyfin'in bir ayarı gerekiyorsa eklenti kendisi uygular.
- **Sağlayıcıya istek pahalıdır.** Hesap tek bağlantılı; dakikada yaklaşık 30 istekten sonra boş 404 döner. İstekler `XtreamClient` üzerinden geçer, toplu istek kullanılır. 404'ü "içerik yok" sayma.
- **Sağlayıcıyla seyrek dene.** Art arda kanal açmak bütün yayınları yaklaşık 10 dakika 403'e düşürür. Kısıt varsa 3 dakikada bir tek istekle bekle.
- **Canlı yayın sunucudan geçmez**; cihaz doğrudan sağlayıcıdan açar. İstisna https sayfadaki tarayıcıdır. Nedenleri MIMARI.md'de (`LiveDirectPlayMiddleware`, `LiveFallback`).
- **Kullanıcının dosyasına dokunma.** Silme yalnızca `Manifest`'te kayıtlı dosyalar içindir; aynı adlı klasör varsa atlanır. Sağlayıcıya ulaşılamazsa hiçbir şey silinmez. Kilitli alan ve öğeye yazılmaz.
- **Emin değilsen kimlik yazma.** Yanlış TMDb eşleşmesi, eşleşme olmamasından kötüdür.
- **Yeni özellik ayarla kapatılabilir** olur, çoğu varsayılan açıktır. Yeni ayar: `PluginConfiguration.cs` + `configPage.html` (alan, yükleme, kaydetme) + README.
- **Eski TV tarayıcısı:** web betikleri ES5; CSS'te `:is/:where`, `inset`, `gap`, `aspect-ratio` yok. Her görünümü TV, bilgisayar ve telefonda ayrı dene.
- Eklenti hiçbir içerik listesi taşımaz ve dağıtmaz; README'deki bu ifadeyi koru.

### Jellyfin 12 tuzakları

- Kütüphane taraması sürerken ve boş klasörde dosya izleme çalışmaz; o sırada inen dosya hemen görünmez.
- Kütüphane klasörleri değişince dizilerin birleşmesi için yeniden başlatma ve ardından yenileme gerekir.
- Eksik alanlarla sorgulanan öğeyi (`DtoOptions(false)`) kaydetme, sağlayıcı kimlikleri silinir; kaydetmeden önce `GetItemById` ile tam halini al.
- Bölümleri üst öğeye göre sorgulamak (`AncestorIds`, `Parent`) büyük kütüphanede dizi başına ~0,4 sn sürer. Tek dizi için `SeriesPresentationUniqueKey` (~8 ms), çok dizi için tek toplu sorgu kullan.
- Kilitli öğenin nfo'su sonradan yeniden okunmaz.
- `.strm` öğe her açılışta (PlaybackInfo) uzaktan incelenip yenilenir; kütüphanenin altyazı indiricisi de o an çalışır. Kütüphane taraması yeni `.strm` için de altyazı arar (tam eşleşmeyle).
- `IChannel` yalnızca DI kaydıyla bulunur; öğe biçimi değişince `FormatVersion` artırılır.
- Compose'ta `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` açılışı bozar, ekleme.

## Kullanıcının verdiği kararlar

Gerekçe doğmadan yeniden açma; değiştirmek gerekiyorsa nedenini söyleyip sor.

- Filmler, Diziler ve Canlı TV kütüphaneleri eskisi gibi kalır. Xtream kategorileri koleksiyon olarak eklenmez, ayrı "Xtream ..." kutularında gezilir (17.11.2026).
- İndirme yalnızca Seerr isteğiyle başlar, otomatik indirme yok (08.12.2026).
- İndirmeler HD ya da Full HD, küçük, çok kaynaklı ve spam'siz olur: Radarr/Sonarr/Seerr profili "HD kota dostu" (film en çok ~3,6 GB, bölüm ~1,35 GB, en az 3 kaynak) (12.12.2026).
- İndirilen film ya da bölüm, Xtream'e gelince izlenmesi beklenmeden kendiliğinden silinir; yarıda bırakılmışsa bitince (01.01.2027; önceden yalnızca izlenmişse, 12.12.2026).
- İndirilen bölüm ayrı bir yerde değil, aynı dizinin içinde görünür (12.12.2026).
- İngilizce kalan açıklamalar Türkçeye çevrilir (12.12.2026).
- Sunucudaki her şey geceleri kendiliğinden güncellenir; Jellyfin hariç (11.12.2026).
- Birden çok Xtream hesabı: ana hesap + sıralı yedek hesaplar. Aynı içerik tek kart; açılışta yeri olan hesap, hepsi doluysa "İzleme sınırı dolu" sorusu (01.01.2027, 1.6.0.0).
- Yedek hesaplardaki içerik de kütüphaneye gelir; her yedek hesabın kategorileri ayrı seçilir, seçilmeyen gelmez. Öncelik ana hesap, sonra yedeklerin sırası (01.01.2027).
- Bir yedek hesap 3 gece üst üste açılmazsa ondan gelen içerik kütüphaneden kalkar; kısa arızada hiçbir şey silinmez (01.01.2027).
- İndirilen kopya, içerik yalnızca bir yedek hesaba gelince ancak o hesabın bitişine 30 günden fazla varsa silinir (01.01.2027).

## Belgeler

Belge güncellenmeden iş bitmiş sayılmaz; aynı dalda, aynı işte güncellenir.

- `README.md`: eklentiyi kullanan herkes için, sade Türkçe. Yalnızca gerçekten çalışan davranış ve ayarlar; değişenin eski anlatımı silinir.
- `ilerleme.md`: her sürüm için özet tabloya bir satır ve en üste bir bölüm (sorun, yapılan, ayar, test). Eklenti dışı sunucu değişiklikleri tarihli ayrı bölümde, geri alma yoluyla. "Sıradaki / açık işler" listesi güncel tutulur.
- `MIMARI.md`: dosya bazında ayrıntı. Yeni dosya eklenince ya da davranış değişince satırı yazılır.
- `CLAUDE.md`: yalnızca kalıcı gerçekler, kurallar ve kullanıcı kararları. Ortam değişirse ya da kullanıcı yeni bir kural söylerse güncellenir, eskisi silinir. Ayrıntı buraya değil MIMARI.md'ye gider.
