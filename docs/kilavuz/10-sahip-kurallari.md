[İşleyiş Kılavuzu](../ISLEYIS-KILAVUZU.md) › Bölüm 10

# 10. Sahip Kuralları
_Son doğrulama: 9 Aralık 2026 (kodla denetlenebilen sayılar, adlar ve atıflar; sahibin kararlarının kendisi koddan çıkarılamaz, kayıt olarak durur)._

Sahibin verdiği ve sistemin uyduğu kararlar. Bir değişiklik bunlardan birine dokunuyorsa önce sahibe sorulur.

1. **Fatura asla kendiliğinden kesilmez.** Kesim yalnız Sahip ya da Yönetici önizlemede **Onayla ve Faturayı Kes** ya da fatura
   detayında **E-Faturam'a Gönder** dediğinde olur; fatura politikası `AutoSubmit=false` yazılır, Fatura Süresi Taraması fatura kesmez. Tür seçimi (e-Arşiv / e-Fatura)
   otomatiktir ama mükellef sorgusu başarısızsa fatura durur; son kontrolde sipariş değiştiyse yeniden onay istenir. Kendiliğinden
   olan yalnız kesilmiş faturanın **linkinin** iletimi ve yeniden denenmesidir (4.4; `InvoiceJobCommands.cs` › `RetryDeliveryAction`).
2. **Otomatik fiyat/stok yazması açık** (sahip, 30 Kas 2026, bütün bağlantılarda; 1 Kas – 30 Kas arası kapalıydı). Elle
   gönderim (Yayınla, Hızlı Güncelle, Platformlarda/Platformlara Güncelle) de çalışır. Zamanlanmış iki akış (Bekleyen Stok ve
   Fiyat Gönderimi ile Stok ve Fiyat Kontrolü) ilk kez gidecek fiyatı da onay beklemeden gönderir (sahip, 28 Ara 2026; bütün
   pazaryerlerinde): panel fiyatları ve stokları esastır. Değişmeyen sınırlar: saatlik turun stok farkı tavanı, fiyat koruması ve Özel Fiyat kuralı; boş, 0 ya da kurala uymayan fiyat gitmez.
   Fiyat koruması (sahip, 2 Ocak 2027): fiyat farkını, kaç tane olursa olsun, kontrol kendisi gönderir; yalnız pazaryerindekinin yarısından az ya da iki katından
   çok olan fiyatı kontrol göndermez ve uyarı verir; seçeneğin stoğu değişince giden istek geçerli fiyatı yine taşır (2.5; `ReconcilePriceGuard.cs` › `HoldPlanAsync`).
3. **İşleyiş ayarları veri değildir.** Stok kuralları, eşitleme kuralları, depo tanımları
   ile fatura kuralları **hiçbir sıfırlamada silinmez** ve Paneli Tamamen Sıfırla'nın Kalanlar listesinde
   de **anılmaz**. Yalnız silinmiş bir bağlantının ayarları bağlantıyla birlikte kalkar (7.2 d; `PanelFactoryResetInventory.cs`).
4. **Marka listesi çekimi tam listedir, ad araması yoktur.** Marka listesi Trendyol ve Pazarama'dan bütün olarak indirilir;
   hiçbir pazaryerinde ada göre marka aranmaz (sayfadaki arama indirilmiş listede çalışır). Eşleştirmeler › Marka Eşleme'de otomatik seçim ve öneri yoktur; elle eşlemeyi
   kullanıcı yapar (3.10; `brand-reference.tsx` › `brandReferencePath`). Ürün çekimi ve Excel için kural 5 geçerlidir.
5. **12 Kasım kararı — ürün çekiminde marka, kategori ve özellik gibi kendiliğinden kurulur**: önce bağlantıdaki eşleme,
   yoksa panelde aynı adlı marka, o da yoksa yeni panel markası; eşleme de yazılır (3.11; `ImportedBrandRule.cs` › `ImportedBrandRule`).
   Değişiklik 12 Kas 19:10Z'de canlıya çıktı. Aynı kural iki yolda tek kodla işler (`PanelBrandByName.cs`):
   Platformdan Ürün Çek ve Excel'in **Marka** sütunu markayı **ada göre** bulur ya da açar; bir ad
   her yolda aynı markaya iner, kapalı marka yeniden açılmaz (3.9, 3.11, 3.12).
6. **Bağlantının Tam Sıfırlaması eşleme şablonlarını ve varsayılan özellik değerlerini (Platform Varsayılanları) de siler**
   (12 Kas 2026; `OperationalDataMaintenanceService.FullReset.cs` › `DeleteFullResetRecordsAsync`). Pencere metni de bunu söyler.
7. **Yeni promosyon ya da komisyon dosyası eskisini değiştirir.** Plus, Avantajlı Ürün Etiketi ve Flash dosyalarında önceki
   dosya koşulsuz silinir; Ürün Komisyon Tarifesi'nde günleri çakışan ve süresi geçmiş dosyalar silinir, yürürlükteki başka
   haftanın tarifesi bitene kadar kalır (5.4).
8. **13 Kasım 2026 kararları** (sahibin 14 soruya yanıtı):
   - **İade Edildi / İadede / Ödeme Bekleniyor / Doğrulanmadı sekmeleri gelmeyecek**; bu siparişler ve sayıları Tümü'dedir
     (4.2; `order-status-tabs.ts` › `orderStatusTabs`).
   - **Pasife Al** dış yazma açıksa Trendyol ve Shopify webhook'unu pazaryerinde kapatır, **Aktifleştir** yeniden açar; dış yazma
     kapalıysa kayıt olduğu gibi kalır. Aktifleştir aradaki siparişleri her durumda okur;
     Hepsiburada webhook'u elle kalır (2.6; `InstantNotificationService.cs` › `PauseForInactiveConnectionAsync`, `ResumeAfterActivationAsync`).
   - **Net Kâr**: maliyet kapsamı ≥ %95 ise gösterilir, eksik maliyet satış payına göre tahmin edilir ve "Tahmini" yazar; altında
     "Maliyet Eksik" (5.3.2; `ReportProfitRate.cs` › `MinimumCoverage`).
   - **Toplam Sipariş** (ana sayfa) değişmedi; Raporlar'daki Sipariş'ten ayrı kalır (5.2.5; `DashboardPage.tsx` › `periodFigures`).
   - **`CommissionTariffLookup` silindi**: siparişin komisyonu kendi kaydında (5.4).
   - **Kuyruk ve Kota** ekranı Admin Paneli › Sunucu'da, **Bildirimler** merkezi İşlem Takibi'ndedir; bildirimler 7 gün saklanır (6.10).
   - **Kullanıcı yönetimi** Sistem Ayarları › Kullanıcılar'dadır, yalnız Sahip ve Yönetici (7.5).
   - **CrowdSec**: panel beyaz listesi isteğin şekline göre kurulur; sahibin IP'si dinamik olduğu için IP izin listesi yok;
     21 Ara 2026'dan beri sahibin isteğiyle yürürlükte (`--enforce`; 6.8; `deploy/crowdsec`, `docs/CI-CD-DEPLOY.md`).
   - **Pazaryerinden aktarılan eksik alanlı ürün normal (taslak değil) kaydedilir**;
     **Toplu Satışa Aç eksikleri atlar ve bildirir** (3.2).
   - Kategori Eşleme'ye **"Yapıyı Pazaryerinden Çek" eklenmeyecek**; yapı ürün çekiminde gelir (6.4).
   - Yedek setlerinin silinmesi: sahip eskileri kendisi silmiş olabilir; konu kapandı (6.8).
   - **Fabrika sıfırlaması kendi izlerini saymaz** ve kiracısız giriş loglarını siler (7.2);
     Ayarlar › Veri'de "Geri alınamaz" notu sade metindir (7.2); Eşleştirmeler'de Panel ve Platform seçicileri
     aynı hizadadır (3.10).
9. Diğer yürürlükteki kararlar (ilgili bölümde ayrıntılı):
   - Rezervasyon tutulmaz; sipariş okununca stok düşer, eksik adet yalnız bilgi amaçlıdır (30 Eki; 4.5).
   - İade faturası panelde kesilmez; kısmi iade faturayı yerinde bırakır, tam iade düzeltme bekletir (6 Kas; 4.4).
     "Fatura Düzeltme Gerekli" ve "İade Belgesi Gerekli" sorunları iş bitene kadar açık kalır (24 Ara; 7.4).
   - Fatura kesilmeden iade ya da iptal edilen ürün faturaya girmez, ama kesmeden önce sorulur ("Çıkar" seçili, "Dahil Et"); tutarı
     kesin bilinmeyen seçim sunulmaz (27 Ara; 4.4).
   - Kesilen fatura Çalışanlar'da izlenir, bitince zile sunucunun tek bildirimi düşer (27 Ara; 6.10).
   - Fatura kesme, iptal ve iletim yalnız Sahip ve Yönetici (6 Kas; 7.5).
   - Hepsiburada iadesinde Para İadesi / Değişim seçimi zorunlu; değişimde aynı link yeniden iletilir (4.3).
   - Bilinmeyen bilinmeyen kalır: eksik alan durum çıkarmaz (fatura linki yok ≠ faturasız) (2.4).
   - Yurt dışı vitrin siparişleri vitrinin ülkesinde sayılır, İstanbul'da değil (2.8).
   - Maliyet 0 = maliyeti siler; Excel yeni ürün açmaz (3.12).
   - 11 zorunlu alan; fiyatlar 0'dan büyük; taslak eksik olabilir, satıştaki kartın eksikli kaydı durur (10–11 Kas; 3.2).
     Bu kural artık **sunucuda** da tutulur (düzenleyici, Toplu Değer Ata, Excel ve API aynı kuralı görür); **desi** her yolda
     0'dan büyük ve en çok **9.999**'dur (12 Kas; `ProductRequiredFields.cs`, `ProductDesi.cs`).
   - Maliyet kapsamı %95'in altındaysa **Net Kâr gösterilmez** ("Maliyet Eksik"): yanlış rakam eksik rakamdan kötüdür; maliyet
     KDV dahil kabul edilir ve ekran bunu yazar (12 Kas; eşik 13 Kas'ta %95 oldu; 5.3.2).
   - Raporlar dönem düğmeleri ve ana sayfa aynı **İstanbul günüyle** çalışır (12 Kas; 5.2.5).
   - **Bağlantıyı Sil** Trendyol ve Shopify webhook kaydını pazaryerinde de kapatır; olmazsa nota yazar (12 Kas; 2.6). Pasife Al için kural 8.
   - Ayarlar › Veri'de **bütün veri türleri** seçilirse bu Paneli Tamamen Sıfırla sayılır ve **PANELİ SIFIRLA** ister; sayfa
     yalnız Sahip ve Yönetici'ye açıktır (12 Kas; 7.2).
   - **Hızlı Güncelle** seçimi hesap başına sunucuda tutulur (12 Kas; 3.13).
   - Kimlik yenilenince eski anahtar hemen silinir; silinen bağlantının ayarları ve satırı kökten kaldırılır (12 Kas; 2.1, 2.7).
   - Sayfa değişince sayfa en üstten açılır (12 Kas; 1.3).
   - Zil penceresinde sorunlar üstte toplanmaz ve renkle ayrılmaz: tek akış, dört sekme (Tümü, Sorunlar, Siparişler, Bilgiler), sekmeler her
     genişlikte üstte, pazaryeri süzgeci yok; okunmamış bildirim temizlikle kaybolmaz (27 Ara; 7.4).
   - Var olan hesap çalışma alanına eklenmez, davet edilir; kabul edene kadar yetki almaz (16 Kas; 7.5).
   - Hepsiburada'da `11111111111` tek başına bireysel değildir; belirsiz alıcı türünde fatura durur (16 Kas; 4.2).
   - **Model = marka + model kodu**; ad, açıklama, KDV, desi, teslimat, garanti, marka ve kategori modelindir, her renk
     modelden alır. Yeni model ilk getirilen karttan değer alır; çekim var olan modeli değiştirmez, yalnız KDV farkı uyarı
     açar; otomatik yollar bu alanları yazmaz (17 Kas; 3.1).
   - Pazaryerine giden KDV her zaman modelin KDV'sidir. KDV bilinmiyorsa %0 yazılmaz: KDV isteyen gönderim durur, stok gitmeye
     devam eder (23 Ara; 3.1).
   - Fatura linki: Trendyol, Hepsiburada ve Shopify'a E-Faturam'ın kalıcı linki, N11, Pazarama ve PttAVM'ye panel linki; E-Faturam
     linki yoksa iletim durur, panel linkine geçilmez (17 Kas; 4.4).
