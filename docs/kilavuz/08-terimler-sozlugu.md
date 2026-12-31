[İşleyiş Kılavuzu](../ISLEYIS-KILAVUZU.md) › Bölüm 8

# 8. Terimler Sözlüğü
_Son doğrulama: 9 Aralık 2026 (Raporlar ve para satırlarının formülleri 5.3'te doğrulanmıştır)._

Ekranda geçen ad kalın yazılıdır. "Kaçınılacak" sütunu, aynı şey için gevşek ya da yanlış kullanılan adları verir. Birden
çok ekran adı olan terimlerde hepsi yazılmıştır; 12 Kas'taki ad birleştirmelerinden sonra çoğu terimin tek adı vardır.

**Panel, bağlantı, eşitleme**

| Terim | Anlamı | Kaçınılacak |
|---|---|---|
| **Bağlantı** | Bir platform + ortam + mağaza kaydı | "entegrasyon" (sayfanın adı), "hesap", tek başına "mağaza" |
| Pazaryeri | Trendyol, Hepsiburada, N11, Pazarama, PttAVM, Shopify | E-Faturam'a "pazaryeri" demek (o fatura sağlayıcısı) |
| **Canlı / Test Ortamı** | Gerçek mağaza / pazaryerinin deneme ortamı (Trendyol Stage, Hepsiburada SIT) | "prod", "sandbox" |
| **API Bilgisi Bekleniyor** / **Deneniyor** / **Henüz Açılmadı** / **Açılıyor** | Yeni ya da anahtarı değişmiş mağaza; panel kendisi dener ve açar | "Test Gerekli", "Doğrulama bekliyor" |
| **Bağlı ve Aktif** / **Bağlı, Aktifleştirilmedi** / **Pasif** / **Test Edilmedi** | Okur ve yazar / okur ama yazmaz / kapatılmış, hiçbir şey yapmaz / hiç test edilmemiş ya da kimliği değişmiş, okumaz | "Devre Dışı" demek (eski ad kalktı) |
| **Bağlantıyı Test Et** | Yazmayan okuma denemesi (menü, kart ve sekmede aynı ad) | "Bağlantıyı Kontrol Et", "Test Et" |
| **Verileri Çek** | Elle ilk çekim planı: referans listeleri + sipariş geçmişi + iadeler (ürün yok) | "ürünleri çek", "senkronize et" |
| **Akış** | Bir okuma işini ne sıklıkla üreteceğini söyleyen bağlantı ayarı (Veri Eşitleme sekmesi) | "iş" (akış iş üretir), "cron" |
| **Kontrol Sıklığı** | Akışın temel aralığı | "çalışma aralığı", "senkron süresi" |
| **Tekrar Payı** | Okuma penceresinin geriye taşması (kaçan kayıt güvenliği) | "örtüşme", "tolerans" |
| **Seyrekleşme** / **Seyrek Sıklık** | Sessizken aralığın büyümesi ve üst sınırı | "uyku modu", "durdurma" |
| İmleç | Bir okumanın kaldığı yer | "cursor" (ekranda "İmleç Durumu") |
| **Kontrol** (akış ve iş adı) | Bir pencereyi baştan okuyup panelle karşılaştırma. Akış adı "Güncel Sipariş Kontrolü" / "Geniş Sipariş Kontrolü" (Orta kademe 3 Ara 2026'da kalktı), ürettiği işin adı "Sipariş Kontrolü" (eski "Uzlaştırma" ve "Mutabakat" adları kalktı). | Hakedişle karıştırmak |
| **Bekleyen Stok ve Fiyat Gönderimi** | 15 dakikada bir, gönderilemeyen ya da sonucu belirsiz kalan stok ve fiyatı yeniden gönderen akış; pazaryerinden okumaz, ilk kez gidecek fiyatı da gönderir (eski Kısa / Orta / Günlük Stok Uzlaştırması) | "Stok Uzlaştırması" (eski ad) |
| **Stok ve Fiyat Kontrolü (gece turu)** (ve **Turu**) | Bağlantının bütün tekliflerinin stoğunu geçerli fiyatla, imlere bakmadan gönderen çalışma (elle ya da gece); her turu bir iş | Bekleyen Stok ve Fiyat Gönderimi ile karıştırmak |
| **Sipariş Geçmişi Taraması** | Kaçan siparişleri arayan okuma | "recovery" |
| Webhook (anlık bildirim) | Pazaryerinin panele anında attığı bildirim; doğruluk kaynağı yine okumadır | "anlık senkron"; zildeki bildirimle karıştırmak |
| **Alıcı Reddetti** | E-Faturam 105: ticari fatura kesilmiş, alıcı reddetmiş; yenisi yalnız Sahip ya da Yönetici'nin manuel belgesiyle (4.4) | "Fatura Oluşturulamadı" |
| **Dış Yazma Ana Anahtarı** | Bağlantı başına her türlü pazaryeri yazmasının ana kapısı | sunucu genel yazma bayrağıyla karıştırmak; "otomatik gönderim" |
| **Otomatik Dış Yazmalar** (Fiyat Gönderimleri + Stok Gönderimleri) | Panel değişince kendiliğinden fiyat/stok gönderimi; **açık** (30 Kas 2026) | "stok senkronu" |
| **Manuel Dış Yazmalar** | Panelden başlatılan kargo/etiket ve iade kararı izni (PttAVM'de fiyat-stok ve ürün gönderimi izni) | "elle senkron" |
| Vitrin | Trendyol'un ülke vitrini (TR, DE, SA…) | "mağaza", "kanal" |
| Yurt dışı vitrin siparişi | TR dışı vitrinin siparişi; adres İstanbul ihracat deposu, ülkesi vitrin | "İstanbul siparişi" |
| **Mikro İhracat** | Trendyol'un `micro=true` işaretli siparişi | Her yurt dışı vitrin siparişine demek |
| Referans listeleri (**Kategori ve Marka Listeleri**) | Pazaryerinin kategori, özellik, değer, marka listeleri | "katalog" (ürün kataloğuyla karışır) |

**Sıfırlama ve silme**

| Terim | Anlamı | Kaçınılacak |
|---|---|---|
| **Verileri Sıfırla** | Entegrasyonlar'da bağlantı menüsündeki silme penceresi (seçmeli ya da Tam Sıfırla) | Sistem Ayarları › Veri ile aynı sanmak |
| **Tam Sıfırlama** | Bir pazaryeri bağlantısının bütün kayıtlarını silen, ayarlarını koruyan iş (`CONNECTION_FULL_RESET`) | "Paneli Tamamen Sıfırla" yerine kullanmak; "Bağlantıyı Sil" ile eş saymak |
| **Bağlantıyı Sil** | Bağlantının verisini, ardından ayarlarını, anahtarlarını ve satırını kaldırır; kesilmiş mali fatura varsa reddedilir | "sıfırla" |
| **Veritabanı Temizliği** | Sistem Ayarları › Veri'deki kategori bazlı silme | "veri sıfırlama" |
| **Paneli Tamamen Sıfırla** | 19 kategorinin hepsini silen tek iş (`PANEL_FACTORY_RESET`) | "fabrika ayarı", "Tam Sıfırlama" |
| İşleyiş ayarı | Stok kuralları, depo tanımları, eşitleme kuralları, fatura kuralları; hiçbir sıfırlamada silinmez | "veri" demek; Kalanlar listesinde aramak |

**Katalog**

| Terim | Anlamı | Kaçınılacak |
|---|---|---|
| Model | Aynı marka + model kodundaki renk kartlarının tümü; sekiz ortak alanın tek kaynağı (`catalog.product_models`) | "ürün grubu", "ana ürün" |
| Renk kartı (ürün kartı) | Modelin bir rengi; sunucuda ve pazaryerinde ayrı ürün | renk kartına "varyant" demek |
| Varyant | Renk kartının bir bedeni/satış satırı | satıra "ürün" demek |
| Ortak alan (model alanı) | Ad, açıklama, KDV, desi, teslimat, garanti, marka, kategori (ve kategori özellikleri); modelde tutulur, her renk ve varyant modelden alır | "genel bilgi" |
| **Taslak** | Pazaryerine gitmeyen, stok sayımına girmeyen eksik kart | "pasif ürün", "Satışa Kapalı" |
| **Satışa Kapalı** | Arşivlenmiş kart | "taslak", "silinmiş" |
| **Stok Kodu** | Varyantın hesap içinde benzersiz kodu (SKU) | "ürün kodu", "model kodu" |
| **Model Kodu** | Modeli tanımlayan kod; yeni kartta benzersiz | "stok kodu", "ana barkod" |
| **Panel Kategorisi** | Panelin kendi etkin yaprak kategorisi | "Trendyol kategorisi" |
| **Kategori Eşleme** / **Marka Eşleme** | Eşleştirmeler sayfasının iki sekmesi | "Seçenek Eşitleme", "Eşleştirme Ayarları", "Markalar sekmesi" |
| **Kategori Özellikleri** (pencere) | Alan ve değer eşlemesinin yapıldığı yer | "Özellik Eşleme sekmesi" |
| **Platform Varsayılanları** | Alan boşsa gidecek bağlantı geneli sabit değer. Veri temizliğinde kategori adı **Varsayılan Özellik Değerleri**. | — (iki ad aynı şey) |
| Eşleme şablonu (**Şablon** rozeti) | Bağlantı geneli alan/değer kararı; yeni kategorileri doldurur, eşlemeyi ezmez | "otomatik eşleme" |
| Beden tablosu | Kartın daima son görseli olan ölçü görseli | — |
| **Tam Katalog Taraması** / **Yeni Ürünleri Çek** / **Mevcut Ürünleri Güncelle** / **Ürün Eşleme** | Platformdan Ürün Çek modları | "full sync" |
| **Mevcut Ürün Bilgilerini Güncelle** | Mevcut ürünün içeriğini pazaryerinden (yerel değişiklikleri de ezerek) yazan kutu | "Mevcut Ürünleri Güncelle" (o mod adı) |
| **Yayınla** | Yeni ilan açan gönderim (fiyat/stok dahil) | "güncelle" |
| **Hızlı Güncelle** | Kayıtlı ayarla, pencere açmadan gönderim; ayar yoksa fiyat + stok; ayar hesap başına sunucuda | "otomatik güncelleme" |
| **Platformlarda Güncelle** (düzenleyici) / **Platformlara Güncelle** (liste) | Yayındaki ilana seçili bilgileri gönderir; elle yazma sayılır | "senkronize et" |
| **İçe / Dışa Aktar** (Excel) | Varyant satırlı dosya; yeni ürün açmaz | "Excel'den ürün oluşturma" |
| **Ürün Hareketleri** | İşlem Takibi › Loglar'daki stok/fiyat/durum/iade logu | "ürün geçmişi" (maliyet, ad vb. burada yok) |

**Sipariş, iade, fatura, stok**

| Terim | Anlamı | Kaçınılacak |
|---|---|---|
| Sipariş | Müşteri siparişi; bir ya da birden çok paket taşır | paketle eş anlamlı (kartlar "N Paket" sayar) |
| Paket | Kargoya giden birim; durumu siparişin durumunu belirler | "gönderi", "kargo" |
| **Bekleyen Siparişler** / **Bekleyen İşler** | Depo kuyruğu: NEW, PROCESSING, READY_TO_SHIP, PARTIALLY_CANCELLED, MANUAL_REVIEW | "Askıda" demek (o ayrı durum), "açık sipariş" (SHIPPED dahil değil) |
| **Geciken** | Kargoya verme süresi **geçmiş** bekleyen sipariş | Süresine 24 saatten az kalmış sipariş (o satırın uyarısı **Süre Doluyor**) |
| **Askıda** (sekme, halka, dışa aktarma; eski "Askıdaki" / "Beklemede" adları kalktı) | Pazaryerinin askıya aldığı paket (`ON_HOLD`) | Ödeme bekleyen siparişe demek |
| **Ödeme Bekleniyor** (halka; ayrı sekmesi yok) | Trendyol ödeme onaylanmadan işlenemez | "Askıda" |
| **İnceleme Gerekli** (sekme ve halka aynı ad; iş durumundaki "İnceleme Bekliyor" ayrı bir durumdur) | Paket durumu okunamadı ya da tanınmadı | Fatura süzgecindeki "İnceleme Gerekli" ile karıştırmak |
| **Yeniden Gönderim** | Trendyol'un yeniden gönderim paketi + sahibin elle girdiği hatırlatıcı sayı | "Başka Kargo Firması İle Gönder" |
| **İşleme Al** | Pazaryerine "Picking" gönderir (Trendyol, N11, Pazarama); Hepsiburada'da paket oluşturur; PttAVM ve Shopify'da düğme yok | "Onayla" |
| **Kısmi İptal** | Sipariş tamamen iptal edilmemiş, bazı adetleri iptal | "kısmi iade" |
| **Kısmen Onaylandı** | **İade talebinin** bir kısmı onaylanmış | Fatura durumu sanmak |
| Fatura kesimi | E-Faturam'da mali belge oluşturmak; her zaman sahip onayıyla | "fatura gönderimi" |
| Fatura iletimi | Kesilmiş faturanın **linkini** pazaryerine bildirmek (Trendyol, Hepsiburada, Shopify: E-Faturam'ın kalıcı linki; N11, Pazarama, PttAVM: panel linki); otomatik ve yeniden denenir | "fatura kesimi", "dosya yükleme" |
| **Tekrar Gönder** | Yalnız iletimi yeniden dener; yeni fatura kesmez | "faturayı yeniden kes" |
| e-Arşiv / e-Fatura | Mükellef sorgusuyla seçilir; sorgu başarısızsa fatura durur | "varsayılan e-Arşiv" |
| **Faturası Yüklendi** | Sahibin elle işareti; panel fatura kesmez | "fatura kesildi" |
| Bilinmiyor (pazaryeri fatura durumu) | N11, PttAVM, Pazarama faturayı göremiyor | "Fatura Kesilmedi" |
| İade faturası | Panelde kesilmez; E-Faturam portalında düzenlenir | — |
| Eldeki stok | Paneldeki fiziksel stok; sipariş okununca düşer | "rezerve stok" (rezervasyon yok) |
| Eksik adet | Stoğun karşılayamadığı adet; yalnız bilgi, sonradan düşülmez | "stok gelince düşülecek adet" |
| **Güvenlik Stoğu** | Pazaryerine gönderilen stoktan düşülen pay (teklif başına) | depo stoğu |
| Ana depo (`MAIN`) | Tek kullanılan depo konumu | çoklu depo |
| **Stoğa Ekle** (iade) | Onay kesinleşince ya da "Satılabilir" kararıyla eldeki stoğu artırır | "otomatik stok iadesi" |

**Raporlar ve para**

| Terim | Anlamı | Kaçınılacak |
|---|---|---|
| **Satış** (ana sayfa) = **Toplam Ciro** (Raporlar) = **Satış Tutarı** (Kâr Hesabı) | İptal edilmemiş siparişlerin satış tutarı; iadeler **düşülmemiş** | tek başına "ciro", "brüt satış", "hakediş" |
| **Net Ciro** | Toplam Ciro − İade Edilen Tutar | "kâr" |
| **İade Edilen Tutar** | Sayılan iadelerin müşterinin ödediği tutarı | "masraf", "iade bedeli" |
| **Maliyeti Olan Ciro** | Maliyeti girili satırların müşteride kalan adetlerinin satış tutarı; Net Ciro gibi iadeler **düşülmüş** | "net ciro" |
| **Ürün Maliyeti** | Maliyet × müşteride kalan adet; maliyet KDV dahil varsayılır | "alış fiyatı toplamı" |
| **Masraflar Sonrası** | Toplam Ciro − iade − komisyon − kargo − kesintiler | "Brüt Kâr", "hakediş" |
| **Net Kâr** / **Tahmini Net Kâr** / **Net Zarar** / **Tahmini Zarar** | Masraflar Sonrası − Net KDV − Ürün Maliyeti − Reklam ve Diğer Kesintiler | "kesin kâr" |
| Brüt Kâr | Ekranda karşılığı yok (kart kaldırıldı) | Raporlardan "Brüt Kâr" okumak |
| **Kâr Marjı** (Raporlar Genel Bakış) = **Net Kâr / Satış Fiyatı Oranı** | Net Kâr ÷ Net Ciro | Sipariş Kârlılığı'ndaki **Sipariş Kâr Marjı** ile aynı sanmak |
| **Maliyete Göre Kâr** = **Net Kâr / Ürün Maliyeti Oranı**; tarifede **Kâr Oranı** | Kâr ÷ ürün maliyeti | "marj" |
| **Toplam Sipariş** (ana sayfa) / **Sipariş** (Raporlar) | Ana sayfa yalnız tutarı > 0 ve ana para birimindeki; Raporlar hepsini sayar | ikisini aynı sanmak |
| **Ortalama Sepet** | Ciro ÷ tutarı olan sipariş, iadeler dahil | "net sepet" |
| **Yaklaşan** (Faturalar kartı) / **Süresi Yaklaşanlar** | Teslimden 4 gün geçmiş, faturası kesilmemiş (Fatura Takibi kapalı mağaza sayılmaz) | "5 gün", "vadesi geçmiş" |
| **Düşük Stok** | Bir renk grubunda varyantların en az yarısı stoksuz olan ürün | "stoğu X adedin altında" |
| **Hakediş** | Pazaryerinin ödeyeceği/ödediği para | "kâr", "ciro" |
| **Toplam Güncel Bakiye** | Ödenmemiş tüm hakediş kayıtlarının neti | "gelecek ödeme" |
| **Sıradaki Ödeme** | İlk pozitif ödeme gününün tahmini tutarı | "kesin ödeme" |
| **Vadesi Geçti** / **Vadesi Geçmiş Bekleyen** | Vadesi geçmiş, henüz bir ödemeye bağlanmamış | "ödenmedi", "batık" |
| **Teslim Bekleyen Sipariş** (Hakediş) | NEW, PROCESSING, READY_TO_SHIP, SHIPPED; TRY net tutar | Bekleyen Siparişler ile aynı sanmak |
| **Ödeme Özeti** | Hakediş sekmesindeki ödeme listesi | ayrı sekme sanmak |
| **Komisyon** (gerçek / tahmini / bilinmiyor) | Pazaryeri kaydında gerçek; yoksa oran tahmini; ikisi de yoksa bilinmiyor | bilinmeyeni 0 saymak |
| **Kesintiler** | Hizmet Bedeli, Ödeme Komisyonu, Stopaj (siparişe bağlı) | reklam/cezayı bunun içinde saymak |
| **Reklam ve Diğer Kesintiler** | Siparişe bağlı olmayan Reklam, Ceza, Erken Ödeme Kesintisi, Diğer Kesinti | — |
| **Trendyol Reklamı** / **Reklam Raporu** | Cari hesaptaki reklam bedeli (dönem) / yüklenen kampanya raporu (kampanya başından) | ikisini toplamak |
| **Ürün Komisyon Tarifesi** (sekme) = **Komisyon Tarifeleri** (bölüm) | Trendyol'un haftalık fiyat bandı–komisyon dosyası | — |
| **Flash Ürünler** | Trendyol flaş teklif dosyası sekmesi | "Flaş Ürünler" |
| **Excel İndir** | Tarife seçimlerini Trendyol dosyasına yazar; satıcı kendisi yükler | "Trendyol'a gönder" |

**İşler, altyapı, ayarlar**

| Terim | Anlamı | Kaçınılacak |
|---|---|---|
| **İşlem Takibi** | Menüdeki `/jobs` sayfası; Ayarlar › Veri'deki kategori ve Verileri Sıfırla'daki "İşlem Takibi Kayıtları" da bu adı taşır | sayfaya "İş Takibi" ya da "İşler ekranı" demek |
| **İşler** | İşlem Takibi'nin ilk sekmesi (iş listesi) | sayfanın adı sanmak |
| İş | Arka planda çalışan tek görev (kuyrukta bir satır) | "senkron", "süreç" |
| Rozet ve süzgeç: **Bekliyor**, **Çalışıyor**, **Yeniden Denenecek**, **Engellendi**, **İnceleme Bekliyor**, **Başarılı**, **Deneme Limiti Doldu**, **İptal Edildi** | İş durumları; her yerde aynı ad (6.3) | "dead letter kuyruğu" (ayrı kuyruk yok), "Ölen İş" |
| Deneme | Bir işin bir kez çalıştırılması (ilki de denemedir) | "retry" |
| Erteleme | Kilit/kota yüzünden hak yemeden ileri atma | "hata" |
| Kira | Bir işin 2 dk'lık sahiplenilmesi | "kilit" |
| Kilit grubu | Bir bağlantıda aynı anda tek iş çalışan grup | "kuyruk" |
| Şerit | Worker'ın belirli işleri alan yuva kümesi | "kuyruk" (tek kuyruk var) |
| Kota | Pazaryerinin istek sınırı; paylaşılan kovalarla sayılır | "hız sınırı" (o panelin kendi giriş sınırları) |
| Bağlantı geri çekilmesi | 429/kimlik reddi sonrası bağlantı + grubun beklemesi | "ban" |
| **Bildirim geçmişi** (zil) | Tarayıcıda tutulan, her türde en çok 20 kayıt + sunucunun dikkat bildirimleri | "sunucu bildirimi"; operasyonel sorunla karıştırmak |
| Operasyonel sorun | Sunucuda kayıtlı sorun; zil yalnız açıldığında bir kez haber verir | "zil bildirimi", "alarm" |
| **Alarm Bildirimleri** | Bir firmanın alarmlarının Gmail ile gönderimi; sunucununki Admin Paneli › Sunucu › **Alarm E-postası** | "Bildirimler" (o zil ya da Görünüm önizlemesi) |
| **Uygulama Şifresi** | Google'ın 16 harflik uygulama şifresi | "Gmail şifresi" |
| **Claude API Anahtarı** / **Varsayılan Model** / Beceri | Hesabın Anthropic anahtarı / bütün yapay zekâ özelliklerinin tek modeli / Claude'a yüklenen talimat paketi | "yapay zekâ şifresi", "eklenti" |
| **Sistem Ayarları** | `/settings` sayfası (üst yol etiketi "Ayarlar") | menüde "Ayarlar" demek |
| **Hızlı Arama** | Ctrl+K ile açılan sayfa listesi | "arama" (kayıt aramaz) |
| Sahip / Yönetici | `OWNER` / `ADMINISTRATOR`; ayarlar, sıfırlama, fatura kesme yetkisi | tek başına "admin" |
| Validate / Deploy / Canlı | GitHub doğrulama iş akışı / sunucuya kurulum / api, worker ve caddy aynı sha'da | "main'e itildi" = canlı sanmak |
| Geri yükleme tatbikatı / şema göçü provası | Aylık yedekten açma denemesi / deploy'da göçün yedek kopyada denenmesi | ikisini karıştırmak |
| CrowdSec yürürlükte / simülasyon modu | Kararlar IP'yi engeller (canlı, 21 Ara 2026'dan beri) / uyarı kaydeder, engellemez | simülasyondayken "CrowdSec koruyor" demek |
