[İşleyiş Kılavuzu](../ISLEYIS-KILAVUZU.md) › Bölüm 5

# 5. Genel Bakış, Raporlar, Hakediş ve Promosyon

Sık geçen dosyalar: `DashboardReadService.cs` (ana sayfa), `ReportsService.cs`, `ReportBuilder.cs`, `ReportCosts.cs`,
`PayoutsService.cs` (Hakediş), `DashboardPage.tsx`, `ReportsPage.tsx` (+ `reports-page/`).

## 5.1 Ortak kurallar (Genel Bakış ve Raporlar)

_Son doğrulama: 9 Aralık 2026._

| Kural | Ayrıntı | Kaynak |
|---|---|---|
| Gün sınırı | Hesabın saat diliminde gece yarısından gece yarısına. Sipariş **sipariş zamanına** göre güne düşer; kargo, teslim, ödeme tarihi değil. | `DashboardReadService.cs` › `PerformanceOrders`; `ReportsService.cs` › `PeriodOrders` |
| Dönem ve önceki dönem | Seçilen günler + hemen önceki **aynı sayıda tam gün**. Tek gün seçilir ve gün bitmediyse ("Bugün") önceki dönem dün **aynı saate kadar**. Çok günlü dönem bugünü içeriyorsa bugün tam gün sayılır. | `DashboardReadService.cs` › `DashboardPerformancePeriod.Resolve` |
| Sınırlar | En çok 366 gün; gelecekte başlayan dönem reddedilir; bitiş bugüne çekilir. | `DashboardReadService.cs` › `DashboardPerformancePeriod.MaximumDays` |
| Hangi mağazalar | Silinmemiş, gizlenmemiş **ve** canlı ortamdaki bağlantılar. Pasif ya da kimlik bekleyen mağazanın geçmiş satışı sayılmaya devam eder. Test mağazaları hiç sayılmaz. | `DashboardReadService.cs` › `ExcludedConnectionStatuses`; `ReportsService.cs` › `SalesViewAsync` |
| İptal | İptal edilen sipariş ciroya ve sipariş sayısına girmez; iptal edilmiş paketler tutardan düşülür, pazaryeri indirimi iptal edilmeyen adetler üzerinden hesaplanır. | `DashboardReadService.cs` › `PerformanceOrders`; `DashboardReadService.cs` › `OrderRevenueQuery.Packages` |
| Satış tutarı | İptal edilmemiş güncel paketlerin müşteri ödediği tutarı (paketlerde tutar yoksa siparişin tutarı) **+ pazaryerinin kendi indirimi** (pazaryeri satıcıya öder). Liste fiyatını aşamaz. Satıcının kendi indirimi düşülmüş kalır. | `DashboardReadService.cs` › `OrderRevenueQuery.Figures`; `ReportsService.cs` › `OrderRows` |
| İade tutarı | Geri gönderilen paketlerin tutarı ile satırlardan hesaplanan iade payının (iade adedi ya da **kabul edilmiş** iade talebi adedi) **büyüğü**; sipariş durumu "iade edildi" ise tamamı. **Değişim talebi yalnız para iade edilince** sayılır (kapanışını bildirmeyen Trendyol değişim talebi hariç: o iade sayılır). | `DashboardReadService.cs` › `PerformanceOrders`; `AcceptedReturnPolicy.cs` › `CountsAsReturnInDatabase` |
| Yurt dışı iade istisnası | Trendyol TR dışı vitrin siparişinin iadesi, Trendyol cari hesabında "İade" kaydı yoksa **hiç düşülmez** (Trendyol bunun yerine haftalık yurt dışı iade bedeli keser). | `DashboardReadService.cs` › `OrdersWithUnbookedReturn` |
| Para birimi | Raporlar yalnız TRY siparişleri tutara katar (diğerleri ayrı sayılır). Ana sayfa TRY varsa TRY'yi, yoksa en büyük para birimini toplar; diğerlerini "Diğer para birimleri" notunda ayrı gösterir. | `ReportBuilder.cs` › `Facts`; `dashboard-performance.ts` › `primaryCurrency`; `dashboard-performance.ts` › `otherCurrencies` |

## 5.2 Genel Bakış (ana sayfa)

_Son doğrulama: 9 Aralık 2026._

Başlık "Genel Bakış", üst satırda "Operasyon Merkezi". Açılış dönemi **Bugün** (saat saat) (`DashboardPage.tsx` › `DashboardPage`).

**5.2.1 Hangi kısım nereden gelir**

| Kısım | Kaynak | Yenilenme |
|---|---|---|
| Bekleyen Siparişler | **Canlı sorgu** (Siparişler › Bekleyen İşler ve menü rozetiyle aynı) | Sekme ekrandayken: gerçek zamanlı kanal kapalıysa 15 sn'de bir; açıkken sipariş değişince hemen, yedek olarak 2 dk'da bir (`order-navigation-count.ts` › `pendingOrdersQuery`). |
| Geciken Siparişler, Entegrasyon Durumu'ndaki "Son 24 saatte N iş" sayısı | **Pano özet tablosu** (`dashboard.snapshot`) | Worker 15 sn'de bir bakar; değişiklikten en erken 30 sn sonra, değişiklik olmasa da 5 dk'da bir yeniden kurar; panel 60 sn'de bir okur (`DashboardSnapshotRefresher.cs` › `Tick`; `DashboardSnapshotRefresher.cs` › `DashboardSnapshotRefreshPolicy`) |
| Bekleyen İadeler, Tamamlanamayan ve Karar Bekleyen iş sayıları | Canlı: özet tablodan değil, istek anında sayılır (`DashboardReadService.cs` › `BootstrapAsync`) | 60 sn |
| Faturalar | Canlı (fatura çalışma alanı özeti) | 60 sn |
| İptal | Canlı (bugünün iptalleri) | 60 sn |
| Düşük Stok, Aktif Ürün | Canlı (ürün özeti) | 60 sn |
| Performans (Satış, Toplam Sipariş, Ortalama Sepet, grafik, Kanallara Göre Ciro) | **Canlı sorgu**, özet tablo değil | 60 sn; diğer hazır dönemler düğmesine basılınca, ya da sayfaya 5 sn dokunulmayınca sırayla okunur (`dashboard-performance.ts` › `whenPageQuiet`) |

Performans sorgusu yanıt vermezse Satış, Toplam Sipariş ve Ortalama Sepet "—" gösterir (0 değil); grafik yerinde
"Gelir Verisi Okunamadı", Kanallara Göre Ciro yerinde "Kanal Dağılımı Okunamadı" yazar (`DashboardPage.tsx` › `unreadFigures`).

**5.2.2 Operasyon kartları** (üzerine gelince — dokunmatikte "?" ile — mağaza dökümü; bilinmeyen değer "—", asla 0 değil):

| Kart | Sayı | Kural |
|---|---|---|
| **Bekleyen Siparişler** · "N Paket \| M Adet Ürün" | Depoda hazırlanacak/gönderilecek siparişler | NEW, PROCESSING, READY_TO_SHIP, PARTIALLY_CANCELLED, MANUAL_REVIEW; etkin bağlantılar. Hepsiburada'da bir aydan eski, paketsiz ve hâlâ açık görünen sipariş düşülür. Adet = sipariş − iptal (iade düşülmez). (`DashboardModels.cs` › `PendingOrderStatuses`; `DashboardReadService.cs` › `PendingOrderMetricsQuery`) |
| **Geciken Siparişler** | Bekleyenlerden kargoya verme son zamanı geçmiş olanlar | Son zaman boşsa gecikmiş sayılmaz (`DashboardReadService.cs` › `LateOrderMetricsQuery`) |
| **Bekleyen İadeler** | Satıcı kararı bekleyen iade talepleri | Yalnız Aksiyon Bekliyor; talep edildi/kargoda olanlar dahil değil |
| **Faturalar** · "N Bekleyen \| M Yaklaşan" | N: faturası kesilmemiş; M: teslimden **4 gün** geçmiş ve hâlâ fatura bekleyen; Fatura Takibi kapalı mağaza ikisine de girmez (4.4) | `DashboardModels.cs` › `InvoiceReminderStartDays`; `InvoiceWorkspaceReader.cs` › `WorkspaceSummaryCacheEntry` |
| **İptal** · "N Sipariş \| K Kısmi İptal" | **Bugün** (İstanbul) iptal edilen siparişler | Satırın iptal zamanı bugünse (yoksa panelde görüldüğü zaman). Sipariş bir kez sayılır. İptal zamanı bilinmeyenler dökümde "Zamanı Bilinmiyor" satırında, karttaki sayıya girmez (`DashboardReadService.cs` › `CancellationsAsync`). Kart İptal sekmesini bugünün iptal tarihiyle açar, yalnız kısmi iptal varsa Kısmi İptal'i; "K Kısmi İptal" yazısı hep Kısmi İptal'i açar. Dökümdeki mağaza satırı aynı kuralla, pazaryerine süzülmüş açılır (`dashboard-operational-links.ts` › `dayCancellationsLink`) |
| **Gelecek Hakediş**, ödeme gününde **Bugünkü Hakediş** | En yakın ödeme gününün tutarı; o gün bugünse günün tamamı (ödenen + bekleyen), İstanbul'da gün bitene kadar | Hakediş sekmesinin Sıradaki Ödeme'si, bugün yapılmış ödemeler eklenerek (`next-payout.ts` › `nearestPayout`). Dökümde Trendyol'un her bölgesi kendi satırındadır (Trendyol Türkiye, Körfez; Trendyol Avrupa; Trendyol Azerbaycan); satırların toplamı karttaki tutardır. Bölgelerin toplamı Trendyol'un tutarını vermezse tek "Trendyol" satırı kalır (`next-payout.ts` › `pendingParts`). Ayın 4. pazartesisi Avrupa ödemesi de aynı güne düşer, tutar bu yüzden yüksek olur. Kart Hakediş sekmesini açar |
| **Düşük Stok** (ayrı kart değil; Aktif Ürün kartının altında "Düşük stok N") | Ürün sayısı | Bir renk grubunda **varyantların en az yarısının** (yukarı yuvarlanır) stoğu ≤ 0 olan ürün. Adet eşiği yok (`ProductStockPolicy.cs` › `IsLowStock`) |

**5.2.3 Performans paneli.** Dönemler: Bugün, Dün, Bu Hafta (pazartesiden), Bu Ay, Geçen Ay, Son 30 Gün, Bu Yıl, Özel.
"Kanallara Göre Ciro"dan bir mağaza seçilirse tüm panel o mağazaya süzülür (`dashboard-performance.ts` › `inChannel`).

| Kart | Formül |
|---|---|
| **Satış** | Dönemde satılan her şey: **iadeler dahil, iptaller hariç**. Raporlar'daki **Toplam Ciro** ile aynı tutar olması amaçlanır (`DashboardReadService.cs` › `RevenueGroup`). |
| **Toplam Sipariş** · "Sipariş \| N Net Adet" | Tutarı > 0 olan iptal edilmemiş siparişler, **iade edilenler dahil**. Adet = sipariş − iptal − iade adetleri (`DashboardReadService.cs` › `RevenueQuery`; `DashboardReadService.cs` › `UnitQuery`). |
| **Ortalama Sepet** | Satış ÷ Toplam Sipariş (ikisi de iadeler dahil). |
| **Aktif Ürün** | Katalogdaki aktif ürün; dönemden ve mağazadan bağımsız. Altında "Stoksuz ürün", "Düşük stok", "Toplam". |

- **Günlük / Saatlik Ortalama** = dönem toplamı ÷ seride gün (saat) sayısı; süren gün/saat de böler ("Bu Ay" ayın 12'sinde
  12'ye, "Bugün" 14:20'de 15 saate).
- **Aralık çubuğu** (min – max ve nokta): en zayıf ve en güçlü **bitmiş** gün/saat; süren gün çubuğa girmez. Ortalama ise
  süren günü içerir; ikisi farklı küme üzerindedir.
- **Yüzde değişim** önceki döneme göre, bir ondalık; önceki dönem 0 ise "— önceki dönemde veri yok".
- Grafik: tek günlük dönem saat saat (önceki günün aynı saatiyle), çok günlük gün gün. İpucu: Sipariş, Ürün (Adet), Kargo
  (Paket), Ciro ve "Ciroya Dahil İade".
- **Kanallara Göre Ciro**: mağaza başına Satış; aynı pazaryerinin iki mağazası iki satırdır; kaldırılmış mağaza "Kaldırılmış
  mağaza" adıyla görünür.
- Notlar: "Diğer para birimleri: …" (ana para birimine eklenmez); "N siparişte okunamayan ürün satırı var…" (adet, PttAVM'de
  tutar da eksik olabilir).
- **Raporu İndir**: ekrandaki dönem ve mağaza için gün × para birimi satırlı **CSV** (noktalı virgül, UTF-8 BOM). Sütunlar:
  Tarih, Para Birimi, Ciro (İadeler Dahil), Sipariş (İadeler Dahil), Ürün Adedi, Paket, İade Tutarı, İade Sipariş.

**5.2.4 Entegrasyon Durumu.** Mağaza başına son 7 günün Sipariş, Ürün, Stok, Fiyat, İade, Fatura akışı (Güncel / Gecikiyor /
Hata Var / İşlem Yok) ve Webhook. Alt satır: "Son 24 saatte N iş, Açıkta kalan: N tamamlanamayan, N karar bekleyen iş".
İki sayı İşlem Takibi'ni kendi süzgeciyle ve Görülenleri Gizle açık açar: görülen iş sayıya girmediği için listeye de girmez (`IntegrationStatusPanel.tsx` › `openJobsLink`).
Performans kartı yanıt verdikten sonra, bölüm ekrana 300 px yaklaşınca okunur (geniş masaüstünde açılışta, telefonda
kaydırınca), sonra 5 dk'da bir (`IntegrationStatusPanel.tsx` › `useIntegrationHealth`,
`use-near-viewport.ts`); İşlem Takibi › API Sağlık aynı bölümü hemen okur. Bağlantı listesi okunamazsa başlıktaki rozet
"Bağlantılar okunamadı", tablo "Pazar yeri bağlantıları okunamadı." yazar; "Aktif pazar yeri bağlantısı bulunmuyor." yalnız liste
okunup boş geldiğinde görünür (`IntegrationStatusPanel.tsx` › `matrixUnread`).
Bir hücrenin son başarısı, mağaza × iş türü başına başarılı işlerin en yeni `CompletedAt`'ıdır (yoksa `CreatedAt`; birleştirilen okuma
`SYNC_COALESCED` ve sahibin tek tık işleri sayılmaz). Her çift `IX_jobs_succeeded_flow` indeksinden tek okumayla
bulunur (`DashboardIntegrationMatrix.cs` › `SuccessQuery`).

**5.2.5 Genel Bakış ile Raporlar neden farklı sayı gösterebilir**

1. **Toplam Sipariş (ana sayfa) ≠ Sipariş (Raporlar)**: ana sayfa yalnız tutarı > 0 ve ana para birimindeki siparişleri sayar;
   Raporlar tutarsız ve döviz siparişler dahil hepsini (`ReportBuilder.cs` › `Summary`). İki ekranın ipucu da bunu söyler
   (`DashboardPage.tsx` Toplam Sipariş; `OverviewTab.tsx` Sipariş). Sayılar bilerek
   ayrıdır (sahip kararı, 13 Kas 2026).
2. **Satış = Toplam Ciro** yalnız şu durumda kesin tutar: aynı dönem, Raporlar'da platform süzgeci yok, ana sayfada mağaza
   seçili değil, TRY dışı satış yok. Ana sayfa başlık tutarı 0 olan siparişi almaz; Raporlar alır. Satış kartının ipucu bu
   üç koşulu yazar.
3. **Dönem düğmeleri aynı günle hesaplanır**: ana sayfa da Raporlar da İstanbul günüyle (`report-format.ts` › `periodPresets`;
   `date-range.ts` ortak aralıklar); tarayıcının saat dilimi sonucu değiştirmez.
4. Varsayılan dönem: ana sayfa **Bugün**, Raporlar **Son 30 Gün** (`ReportsPage.tsx` › `lastThirtyDays`).

## 5.3 Raporlar

_Son doğrulama: 9 Aralık 2026._

Sekmeler: Genel Bakış, Kârlılık (yanında kâr marjı %), Hakediş, Sipariş Kârlılığı, Ürünler, Stok, Operasyon (yanında
"İptal %"), Müşteriler, Coğrafya. Dönem ve Platform süzgeci tüm sekmelere uygulanır; **Hakediş dönemden bağımsızdır**.
Kartlardaki **CSV** düğmesinin dosya adı dönemi taşır (`rapor-en-cok-satanlar-2026-11-01-2026-11-30.csv`; `report-parts.tsx` › `CsvButton`).
Tablolar sütun başlığına basınca sıralanır; değeri bilinmeyen ("—") satır her iki yönde de altta kalır (`report-format.ts` › `sortRows`).
Önbellek: bugüne değen dönem 60 sn, kapanmış dönem 1 saate kadar (o günlerin kaydı değişirse hemen düşer)
(`ReportCache.cs` › `OpenLifetime`; `ReportCache.cs` › `ClosedLifetime`).
Dönem, süzgeç ya da sayfa değişince yeni yanıt gelene kadar önceki rakamlar soluk durur (`stale.ts` › `staleArea`).
Sipariş Kârlılığı ve Hakediş'te önceki satırlar açılmaz, sayfa düğmeleri iş görmez; Stok'ta ve satış raporundan çizilen
sekmelerde (Genel Bakış, Kârlılık, Ürünler, Operasyon, Müşteriler, Coğrafya) soluk alanın tamamı tıklanamaz, CSV de
alınamaz. Aynı dönem ve süzgecin arka planda yeniden okunması soluklaştırmaz. Açık bir Sipariş Analizi penceresi aynı
siparişin listedeki güncel rakamlarını gösterir; sipariş listeden düşerse son rakamlarla açık kalır. Hakediş'te Pazaryeri
"Hiçbiri" seçiliyken önceki seçimin hiçbir tutarı gösterilmez; okunan mağazalar satırı yine yazar.

**5.3.1 Raporlar › Genel Bakış (6 kart)**

| Kart | Formül |
|---|---|
| **Net Ciro** | Toplam Ciro − İade Edilen Tutar (TRY); iptaller yok, **iadeler düşülmüş** (sahip, 14 Kas 2026). Alt satır "Toplam … · İade …" (`OverviewTab.tsx`) |
| **Net Kâr** / **Tahmini Net Kâr** / **Net Zarar** / **Tahmini Zarar** | 5.3.2'deki Net Kâr; "Sipariş başına" = Net Kâr ÷ tutarı olan sipariş. Maliyet hiç girilmemişse "Maliyet girilmemiş", müşteride kalan adetlerin %95'inden azının maliyeti girili ise **"Maliyet Eksik"**, bir Shopify mağazasının sipariş masrafları girilmemişse **"Sipariş Masrafı Eksik"**; %95 ve üstünde kâr gösterilir. Adı her kartta, Kâr Köprüsü'nde ve Kâr Hesabı'nda aynıdır (sahip kararı, 24 Ara 2026): her maliyet ve kesinti gerçek rakamsa **Net Kâr**; bir ürünün maliyeti ya da bir kesinti eksik ya da tahminse **Tahmini Net Kâr** (kargo, faturası ya da pazaryeri kaydı gelene kadar tahmindir; PttAVM ve Shopify'da hep tahmindir). Kartın ipucu tahminleri ("Tahmin: Kargo.") ve eksikleri ("Düşülemeyen: Komisyon (bir kısmı), Kargo (3 sipariş).") ayrı sayar. Net KDV öteki rakamlardan hesaplanır, tek başına tahmin sayılmaz; yalnız ülkesi okunamayan sipariş varsa tahmindir ("Tahmin: Net KDV."). Satışların bir kısmında komisyon oranı bilinmiyorsa, gerçek komisyon kaydı gelmiş olsa bile ad temkinli kalır: **Tahmini** ("Komisyon (bir kısmı)"). Zararda da aynı kural: **Net Zarar** ya da **Tahmini Zarar** (`profit-name.ts` › `profitLabel`; `report-parts.tsx` › `moneyBreakdown`; `report-parts.tsx` › `profitReason`) |
| **Kâr Marjı** | Net Kâr ÷ Net Ciro; alt satır "Reklam öncesi" = (Net Kâr + Trendyol reklamının KDV'siz tutarı) ÷ Net Ciro |
| **Maliyete Göre Kâr** | Net Kâr ÷ Ürün Maliyeti |
| **Sipariş** | İptal edilmemiş sipariş sayısı (tutarsızlar dahil); alt satır iptal sayısı · sepet |
| **Satılan Adet** | Sipariş − iptal adedi (iade düşülmez); alt satır "Net" = müşteride kalan; iade adedi |

Oranlar: **iptal oranı** = iptal adedi ÷ (satılan + iptal adedi) (Trendyol'un satış raporu gibi); **iade oranı** = iade adedi ÷
satılan adet (iptaller hariç), özette, her platform, mağaza, il, marka, kategori ve üründe aynı formül (`ReportBuilder.ReturnRate`). İptal uyarı eşiği %2.

**5.3.2 Kârlılık sekmesi.** Üstte **beş kart**: Net Ciro, Maliyeti Olan Ciro, Net Kâr, Net Kâr / Satış Fiyatı Oranı, Net
Kâr / Ürün Maliyeti Oranı. Altında Kâr Hesabı, Komisyon ve Trendyol Kargo, Platformlara Göre Net Ciro, Reklam ve Diğer
Kesintiler, platform tablosu. **Brüt Kâr kartı yoktur**; döküm yalnız Net Kâr'ı gösterir (`ProfitBridge.tsx` › `ProfitLedger`).

| Ekrandaki ad | Tanım | İade | Kaynak |
|---|---|---|---|
| **Toplam Ciro** = Kâr Hesabı'nda **Satış Tutarı** | Satıcı indirimi düşülmüş, pazaryeri indirimi eklenmiş satış tutarı (TRY) | dahil | `ReportBuilder.cs` › `Summary` |
| **İade Edilen Tutar** | 5.1'deki iade tutarı | — | `ReportBuilder.cs` › `Facts` |
| **Net Ciro** | Toplam Ciro − İade Edilen Tutar | düşülmüş | `ReportBuilder.cs` › `Summary` |
| **Maliyeti Olan Ciro** | Maliyeti girili (>0) satırların müşteride kalan adetlerinin satış tutarı, Net Ciro gibi (iadeler düşülmüş; `CostedRevenue`, sahip 14 Kas 2026) | düşülmüş | `ReportBuilder.cs` › `CostView` |
| **Ürün Maliyeti** | Σ maliyet × **müşteride kalan adet**; yalnız maliyeti girili satırlar | iade adedi hariç | `ReportBuilder.cs` › `CostView` |
| **Komisyon** | Trendyol: hesap kesiminde gerçek, kesinleşmeyende satırdaki orandan tahmin. HB, N11, Pazarama: finans kaydı okunan siparişte gerçek, diğerlerinde tahmin. Oran yoksa mağazanın girdiği komisyon yüzdesi; o yoksa mağazanın dönem ortalaması; o da yoksa **bilinmiyor** (0 sayılmaz, "N siparişin komisyonu bilinmiyor"). Kabul edilen iadede, pazaryerinin iade kaydı gelene kadar en çok 30 gün, gerçek komisyonun yalnız satılı kalan payı sayılır ve tahmin olarak gösterilir; kayıt gelince ya da 30 gün dolunca kayıtlar olduğu gibi sayılır. Shopify: komisyon yok. | kalan adet üzerinden | `ReportBuilder.cs` › `Facts`; `ReportCosts.cs` › `LineCommission`; `OwnStoreCosts.cs` › `Commission`; `ReportCommissionRefunds.cs` › `Awaiting` |
| **Kargo** | Trendyol: kargo faturası gelende gerçek; gelmeyende mağazanın girdiği tutar; o yoksa mağazanın güncel tarifesi (kargo faturalarının son 30 gününde, o aralıkta fatura yoksa son 60 gününde en sık faturalanan tutar); o da yoksa **bilinmiyor** (sayısı yazılır, kargo eksik kalır); hiç kargo faturası gelmemiş yeni mağazada 100 TL başlangıç tahmini; iadede dönüş kargosu da. Hepsiburada, N11, Pazarama: finans kaydı okunan siparişte pazaryerinin kestiği tutar. Kaydı olmayanlar, PttAVM: mağazanın girdiği tutar, yoksa 2026 sözleşme tarifeleri, tahmin (desi ve kargo firmasına göre, KDV dahil; desi yoksa 1 desi; iadesi olan siparişte, kısmi iadede de, iki yön; gidişi faturalanmış siparişte kayıt kalır, yalnız dönüş tahmin edilir). Shopify: mağazanın sipariş masrafları (kargo, kart, Shopify kesintisi; `StoreOrderCosts.cs` › `StoreOrderCosts.ForAsync`). Kurulumun kendi mağazasında sipariş başı 120 TL; masrafı girilmemiş başka mağazanın siparişinde kargo ve kart kesintisi **bilinmiyor**: sayısı yazılır, o dönemin kârı hesaplanmaz, Sipariş Başına Kargo yalnız kargosu bilinen siparişlerden bulunur. | dönüş kargosu eklenir; mağaza iade kargosunu ödemediğini yazdıysa ve TR dışı vitrinin siparişinde tahminde eklenmez (Trendyol orada dönüş paketi faturalamaz; faturaladıysa sayılır); Trendyol'da müşteriye teslim edilemeden geri gelen siparişte de eklenmez (`ReportCosts.cs` › `OwesReturnCargo`) | `OwnStoreCosts.cs` › `TrendyolCargo`; `ReportCosts.cs` › `ReportCargoSample`; `ReportsService.cs` › `CargoTariffAsync`; `ReportMarketplaceCharges.cs` › `ByOrder`; `ReportPlatformCosts.cs` › `ReportPlatformCosts.For` |
| **Kesintiler** (Hizmet Bedeli, Ödeme Komisyonu, Stopaj) | Trendyol: ödeme günü faturası siparişlere paylaştırılır; yoksa tahmin — hizmet bedeli mağazanın girdiği tutar (her pakete), girilmemişse 13,19 TL, aynı gün kargoya verilen "Bugün Kargoda" siparişinde 5,99 TL (Azerbaycan 10,99 KDV'siz), yurt dışında +%6 uluslararası hizmet bedeli, stopaj yurt içinde KDV'siz satışın, yurt dışında satışın tamamının %1'i (Azerbaycan'da yok). HB, N11 ve Pazarama'da hizmet bedeli ile stopaj finans kaydı okunan siparişte gerçek; kaydı olmayanda tahmin: mağazanın girdiği hizmet bedeli, yoksa HB'de mağazanın son 60 gündeki iadesiz siparişlerinden (en az 5) öğrenilen ortalama oran × müşterinin ödediği tutar, yeterli kayıt yoksa 10,99+KDV; N11 %1,67+KDV; Pazarama 6,90+KDV; PttAVM %1,5; Shopify'da kartlı siparişte mağazanın kart ve Shopify kesintisi (kurulumun kendi mağazasında %4,29+0,25 TL ve %2), havale ve kapıda ödemede kesinti yok (`StoreOrderCosts.cs` › `StoreOrderCosts.PaymentFee`; ödeme yolu yazmayan sipariş kartlı sayılır). | — | `OwnStoreCosts.cs` › `FeeOf`; `TrendyolPlatformFee.cs` › `PerPackage`; `ReportCosts.cs` › `PlatformServiceFeePerOrder`; `ReportPlatformCosts.cs` › `ServiceFee`; `ReportLearnedFees.cs` › `Learn` |
| **Masraflar Sonrası** | Toplam Ciro − (İade + Komisyon + Kargo + Kesintiler) | — | `report-parts.tsx` › `moneyBreakdown` |
| **Maliyet Öncesi Kalan** (Kâr Köprüsü, maliyet girilmemişken) | Masraflar Sonrası − Net KDV − Reklam ve Diğer Kesintiler; ürün maliyeti düşülmeden. "Masraflar Sonrası" adı yalnız KDV öncesi tutardır (iki farklı tutar aynı adı taşımaz). | — | `ProfitBridge.tsx` › `ProfitLedger` |
| **Net KDV** | Yurt içi satışların (ülkesi okunamayanlar dahil) KDV'si − ürün maliyetinin KDV'si − pazaryeri giderlerinin ve reklamın %20 KDV'si; eksiyse devreden KDV'dir, kârı artırır | kalan satış | `ReportCosts.cs` › `ReportCosts.Build` |
| **Reklam ve Diğer Kesintiler** | Siparişe bağlı olmayan Trendyol kesintileri: Reklam, Ceza, Erken Ödeme Kesintisi, Diğer Kesinti; işlem tarihine göre | — | `report-parts.tsx` › `unlinkedTitle` |
| **Net Kâr** (bir maliyet ya da kesinti eksik ya da tahminse **Tahmini Net Kâr**) | Masraflar Sonrası − Net KDV − Ürün Maliyeti − Reklam ve Diğer Kesintiler. **Müşteride kalan adetlerin en az %95'inin maliyeti girili değilse Net Kâr gösterilmez** ("Maliyet Eksik"; hiçbiri girili değilse "Maliyet girilmemiş"), masrafları girilmemiş bir Shopify mağazasının siparişi varken de gösterilmez ("Sipariş Masrafı Eksik"); **%95 ve üstünde** kâr gösterilir, eksik adetlerin maliyeti satış payına göre tahmin edilir ve ad **Tahmini Net Kâr** olur. Aynı koşul Kâr Köprüsü'nde Ürün Maliyeti adımını ve Stok'taki aylık kâr oranını da kapatır. Eksiyse ad aynı kuralla **Net Zarar** ya da **Tahmini Zarar**. | — | `report-parts.tsx` › `moneyBreakdown`; `report-parts.tsx` › `profitReason`; `profit-name.ts` › `profitLabel`; `ReportProfitRate.cs` › `ReportProfitCost`; `ReportProfitRate.cs` › `ReportProfitRate.Of` |
| **Net Kâr / Satış Fiyatı Oranı** = Genel Bakış'taki **Kâr Marjı** | Net Kâr ÷ Net Ciro | — | `report-parts.tsx` › `moneyBreakdown` |
| **Net Kâr / Ürün Maliyeti Oranı** = **Maliyete Göre Kâr** | Net Kâr ÷ Ürün Maliyeti | — | `OverviewTab.tsx` › `onCost` |

- **Mağazanın girdiği tutarlar** (2. bölümdeki **Masraflar**) yalnız pazaryerinin kaydı olmayan yerde kullanılır. Sıra komisyonda finans kaydı,
  satırdaki oran, girilen yüzde, dönem ortalaması, bilinmiyor; kargoda siparişin kendi kaydı ya da faturası, girilen tutar, öğrenilen tutar ya da tarife;
  hizmet bedelinde kayıt, girilen tutar, Hepsiburada'da mağazanın kayıtlarından öğrenilen oran, panelin sabiti; iade kargosunda kayıt, mağazanın yazdığı ödeyen, panelin kuralı (`OwnStoreCosts.cs` ›
  `OwnStoreCosts`). Girilen komisyon KDV dahildir, Hepsiburada'da üstüne KDV eklenmez. Açıklamalar gerçekten kullanılan tutarı "mağazanın girdiği tutar"
  diye yazar. Gerçek bir faturanın siparişlere paylaştırılması, stopaj ve KDV oranları bu tutarlardan etkilenmez. Hiçbir tutar girilmemişse hesap panelin
  tahminleriyle yapılır.
- Trendyol mağazasına **hiç** kargo faturası gelmemişse ve kargo tutarı girilmemişse kargo sipariş başına **100 TL** sayılır (`OwnStoreCosts.cs` ›
  `StartingTrendyolCargo`). Bir kez kargo faturası gelmiş mağazada bu tutar hiçbir dönemde kullanılmaz: dönem sonundan önceki 60 günde fatura yoksa
  kargo bilinmiyor kalır (`OwnStoreCosts.cs` › `NeverBilledCargoAsync`).
- Trendyol cari hesabı okunana kadar mağazanın girdiği tutarlar da 100 TL de raporlarda kullanılmaz: satış raporu o mağazanın masraflarını hiç
  saymaz, Sipariş Kârlılığı da aynı koşula uyar (`ReportCosts.cs` › `StoreRead`).
- Girilen **0** da tahmindir: kaydı bekleyen sipariş varken ad **Tahmini Net Kâr** kalır (`report-parts.tsx` › `guessedDeductions`).
- Tahmini hizmet bedeli, stopaj, ödeme komisyonu ve kargo her siparişte ayrı ayrı kuruşa yuvarlanır, sonra toplanır (Hepsiburada'da
  hizmet bedeli 882,50 TL ödenen siparişte %0,87 oranla 7,68 TL): kesintilerin toplamı ile Sipariş Kârlılığı'ndaki siparişlerin toplamı aynıdır (`ReportCosts.cs` › `CostCargo`).
- Trendyol platform hizmet bedelinin paket kuralı tek yerdedir (`TrendyolPlatformFee.cs` › `PerPackage`); Hakediş tahmini, Kârlılık tahmini
  ve fatura paylaştırması aynı kuralı kullanır. **5,99 TL** yalnız Türkiye vitrininde Trendyol'un açıkça "Bugün Kargoda" işaretlediği **ve** sipariş günü (İstanbul
  takvim günü) kargoya verilen pakettir; işaretli ama sonraki gün verilen paket **13,19 TL** öder. Kargoya veriliş günü bilinmiyorsa 13,19 TL
  sayılır, satırda "Tahmini" rozeti ve "Kargo günü belli değil…" açıklaması durur; fatura geldiyse
  açıklama payın 10,99 ₺ + KDV üzerinden paylaştırıldığını söyler. Yurt dışı vitrinlerde 5,99 TL yoktur.
- Birden çok pakete bölünen sipariş her paketi için ayrı bedel öder; Hakediş ve Kârlılık paketleri aynı satış kayıtlarından sayar
  (`TrendyolPlatformFee.cs` › `SalePackages`). İşaret yalnız kendi paketinindir, öteki paket 13,19 TL sayılır.
- Trendyol faturada sipariş yazmaz: gerçek olan yalnız fatura toplamıdır. Sipariş Kârlılığı'nda Hizmet Bedeli ve Stopaj'ın altında
  "Trendyol faturasının bu siparişe hesaplanan payı" yazar. Hizmet bedelinde her paket kendi tarifesi oranında pay alır, payların
  toplamı faturaya kuruşu kuruşuna eşittir; tarifenin açıklamadığı fark (ör. siparişi başka ödemede olan ikinci gönderi) aynı oranla
  ödemenin bütün paketlerine dağılır (`ReportFeeAllocation.cs` › `SplitAll`).
- Trendyol cari hesabı hiç okunamadıysa hesap daraltılır: yalnız İade + "Tahmini Komisyon" düşülür; kargo, hizmet bedeli,
  stopaj, reklam, ceza düşülmez ve açıklamada yazılır.
- Masraf Kalemleri (halka) ile Kâr Köprüsü aynı rakamları kullanır; her kategori bir kez sayılır.
- İki dönemden biri Trendyol cari hesabını okumuş, diğeri okumamışsa kârlar karşılaştırılmaz ("—").
- Bu dönemin ya da önceki dönemin bir rakamı bilinmiyorsa (ör. önceki dönemde maliyet eksik) değişim rozeti "—" yazar; "%0" yalnız gerçekten
  değişmeyen rakamdadır (`report-format.ts` › `change`). Bilinmeyen önceki kâr "Önceki dönem: —" yazılır, ₺0 değil (`report-parts.tsx` › `previousProfit`).
- Önceki dönem seçili mağazaların ilk siparişinden önce başlıyorsa hiçbir kart karşılaştırma yapmaz, "—" yazar; Satış Haritası'nın dört
  rakamı, il listesi ve il ayrıntısı da aynı kurala uyar (`SalesMap.tsx` › `useChange`). Harita çizimi inmezse "Harita Yüklenemedi", Sipariş
  Kârlılığı'nda aranan bulunamazsa "Sonuç Yok" yazar; ikisi "Sipariş Yok" ile karışmaz.
- Satış Haritası'nın altında iki sekmede de "N siparişin ülkesi okunamadı; haritada yok.", Türkiye sekmesinde ayrıca ili okunamayan ve yurt dışına giden
  sipariş sayısı yazar (`SalesMap.tsx`).
- **Net Kâr maliyet kapsamına bağlıdır** (sahip kararı, 13 Kas 2026):
  kesintiler tüm satışlardan düşüldüğü için maliyetin küçük bir kısmıyla hesaplanan kâr olduğundan yüksek çıkardı. Müşteride kalan
  adetlerin **en az %95'inin maliyeti girili** ise kâr hesaplanır; **eksik adetlerin maliyeti satış payına göre tahmin edilir**
  (girili maliyetin, o adetlerin cirosuna oranı × maliyetsiz adetlerin cirosu; ciro bilgisi yoksa adet başına ortalama maliyet) ve
  kart, ipucu ve Ürün Maliyeti satırı **"Tahmini"** yazar, kaç adedin eksik olduğunu söyler. **%95'in altında** kart **"Maliyet
  Eksik"** yazar ve kâr gösterilmez (`ReportProfitRate.cs` › `ReportProfitCost`; aynı kural ekranda `report-format.ts` › `profitCost`;
  `report-parts.tsx` › `profitReason`; `report-parts.tsx` › `moneyBreakdown`). Sunucuda kâr oranı da aynı kuralı kullanır (`ReportProfitRate.cs` › `ReportProfitRate.Of`).
- **Maliyet KDV dahil kabul edilir**: Net KDV maliyetin içindeki KDV'yi düşer. Maliyet KDV hariç girilirse Net Kâr
  olduğundan yüksek çıkar; Ürün Maliyeti, Net KDV ve Promosyon ipuçları bu varsayımı yazar (`ReportCosts.cs` › `Vat`;
  `report-parts.tsx` › `costMeaning`; `PromotionOffersPanel.tsx` › `PromotionOffersPanel`).
- **Sipariş Başına Kargo** (Genel Bakış) ortalamadır: toplam kargo ÷ sipariş. Kârlılık'taki **En Sık Kargo Tutarı** ise faturalarda en çok görülen
  tutardır; tahminler onu kullanır (`SalesTables.tsx` › `averagePerOrder`). Kâr Köprüsü'nde Ürün Maliyeti penceresi maliyeti girilmeyen adetlerin
  tahminle düşüldüğünü, tutarıyla yazar. **En Sık Neden** oranı bütün kayıtlara göredir, nedeni bilinmeyenler de sayılır.
- **Masrafların KDV'si** komisyon, kargo, hizmet bedeli ve reklamındır. Reklam KDV dahil tutardır (sahip kararı, 23 Ara 2026): 10.000 TL reklamın
  içindeki 1.666,67 TL KDV Net KDV'den düşülür (`ReportCosts.cs` › `View`). Stopaj, ceza ve diğer kesintilerden KDV düşülmez.
- **Pazaryeri kaydı** (`ReportMarketplaceCharges.cs` › `ByOrder`): her kalem ayrı bakılır, kaydı eksik olan kalem tahmin kalır. Hepsiburada'da siparişin
  bütün paketleri faturalanmış olmalı. İadesi olan siparişte (kısmi iade de) dönüş kargosu kesilmemişse kargo, hizmet bedeli ya da stopaj geri
  verilmemişse o kalem tahmin kalır; gidiş kargosu kayıtlıysa kayıttaki tutara yalnız dönüşün tahmini eklenir (`ReportPlatformOrderCost.cs` › `Of`).
  Hepsiburada'nın stopaj tahmini, Hepsiburada'nın kendi indirimi çıkarılmış, müşterinin ödediği tutarın KDV'sizinin %1'idir. Hepsiburada kargoyu ürün satırı başına, dönüşü ayrı paket numarasıyla
  yazdığından kayıt değil farklı paket numarası sayılır. N11'de siparişin bütün
  kalemleri hakedişte olmalı; N11 kargoyu tek satıra yazar, hepsi 0 ise kargo tahmindir. N11'in stopajı satırın KDV'sinden bulunur ve kesinti
  toplamını tutmalı; ihracat bedeli (`exportSalesFee`) ya da iade varsa hizmet bedeli ve stopaj tahmindir. Pazarama'da tutarlar ödeneği
  tutmalı; iadesi olan siparişin kargosu tahmindir.
- **Trendyol Cari Hesap Kalemleri** yalnız Trendyol'un payını gösterir; öteki pazaryerlerinin kargo, hizmet bedeli ve stopajı tabloya girmez
  (`ReportCosts.cs` › `TrendyolPart`). Faturası gelmemiş kargo ve kesinleşmemiş komisyon "Tahmini" sütunundadır; kâra ayrıca eklenmez. Hepsiburada, N11 ve
  Pazarama için tablo yoktur; kart, kesintilerinin kâr hesabına kendi kayıtlarından, kaydı yoksa tahminle girdiğini söyler.
  Shopify ve PttAVM'nin cari hesabı okunmaz, kesintileri hep tahmindir (`SalesTables.tsx` › `StatementLines`).
- **Shopify siparişinin ülkesi** adresteki ülke adından ya da kodundan okunur; adreste ülke yoksa Türkiye sayılır, tanınmayan ad "Bilinmiyor"
  olur (`ReportBuilder.cs` › `NamedCountry`). Ülkesi bilinmeyen siparişin satış KDV'si Türkiye'deki gibi sayılır, hiçbir zaman %0 değil; kâr
  "Tahmini" olur ve notlarda "N siparişin ülkesi okunamadı" yazar.
- **Stok** sekmesinin Kategori ve Fiyat Bandı tablolarında Marj, yalnız satırdaki bütün adetlerin hem fiyatı hem maliyeti girili ise
  yazılır, yoksa "—"; hiçbir adedinin maliyeti girili değilse Sermaye de "—" olur (`StockReport.tsx` › `stockMargin`; `ReportStock.cs` › `Group`).
  Geçmiş ayların kâr oranı okunamazsa Tahmini Kâr kartı "Okunamadı" yazar; "Hesaplanamadı" yalnız maliyet eksikliğindedir.
- İade edilen ürünün maliyeti düşülmez (stoğa döndüğü varsayılır); hasarlı iade için ayrı kalem yok.
- **Sipariş Kârlılığı** sekmesindeki kart **Sipariş Kâr Marjı** adını taşır: yalnız kârı bilinen siparişlerin kârı ÷ onların
  tutarı, reklam ve cezalar hariç; ipucu Genel Bakış'taki Kâr Marjı'ndan farkını yazar: o, Net Kâr'ı Net Ciro'ya böler (`OrderProfitability.tsx` › `summaryKpis`).

**5.3.3 Maliyetin kaynağı**

- Tek kaynak: ürün kartında varyantın **Maliyet** alanı. 0 ya da boş = **girilmemiş** (0 TL maliyet değil)
  (`OrderLineCostSnapshot.cs` › `Entered`).
- Sipariş satırı varyanta ilk bağlandığında o anki maliyeti ve desiyi satıra **dondurur**; sonradan değişen maliyet geçmiş
  satışı değiştirmez. Satırda değer yoksa varyantın **güncel** maliyeti kullanılır; yani maliyeti hiç girilmemiş eski satış,
  maliyet bugün girilince geriye dönük o maliyetle kâra girer.
- Promosyon ve komisyon tarifesi kârları dondurulmuş değil, **güncel** maliyeti kullanır.

**5.3.4 Hakediş sekmesi (Ödeme Özeti dahil)**

_Son doğrulama: 9 Aralık 2026; her formül ve kural kodla satır satır karşılaştırıldı._

Kapsam: **Trendyol, Hepsiburada, N11, Pazarama**; PttAVM ve Shopify "desteklenmez" olarak listelenir. Kaynak: pazaryerlerinin
muhasebe kayıtları ve ödeme emirleri. Dönem süzgecine bağlı değildir; geçmiş ödemeler ve Erken Ödeme son **90 gün**
(`PayoutsService.cs` › `Platforms`; `PayoutsService.cs` › `DaysBack`). "Bugün" hesabın saat dilimindeki gündür (canlı
Europe/Istanbul); kayıtların vade ve ödeme günleri her zaman İstanbul günüdür (`PayoutsService.cs` › `PayoutBuilder.Day`).

**Bir kaydın tutarı** (`PayoutsService.cs` › `Net`): Trendyol satış, iade, indirim ve kupon satırında **satıcı geliri**
(komisyon düşülmüş; işareti alacak − borçtan); Pazarama'da hareketin **ödeneği** (Allowance: tutar − komisyon − stopaj −
entegrasyon bedeli − gidiş kargosu); n11'de satırın **settlementAmount**'u (paymentAmount − deductionAmount − cargoPrice;
deductionAmount komisyon, reklam ve hizmet bedelleri ile KDV'leri, stopaj ve satıcı indirimini içerir); diğer her kayıtta
(Trendyol kesinti faturaları, stopaj, virman; Hepsiburada'nın tüm kayıtları) **alacak − borç**.

**Sayılmayan kayıtlar** (`PayoutsService.cs` › `Counts`): Trendyol **komisyon faturaları** (komisyon satış satırının satıcı
gelirinden zaten düşülü; sayılsa iki kez düşerdi); para hareketleri (ödeme emri; yalnız iki
bölge bakiyesi arasındaki **Virman Ödemesi** sayılır, her zaman sıfırlanan bir çifttir); Hepsiburada'nın **TotalPayment**
kaydı (haftalık ödemenin kendi toplamı, bir kayıt daha değil; `PayoutBuilder.cs` › `IsHepsiburadaTotal`); Pazarama'nın
son tam cevabının artık listelemediği hareket (NOT_LISTED; `PayoutBuilder.cs` › `IsPazaramaNotListed`).

| Kart | Formül |
|---|---|
| **Toplam Güncel Bakiye** | Ödenmemiş (Tahmini ya da Vadesi Geçti) ve sayılan **tüm** TL kayıtların tutar toplamı, vadesi geçmişler ve tarihsizler dahil. Ödenmiş ama kayıtları henüz okunmamış son Trendyol ödemesinin satış ve iade satırları bakiyeden çıkar, ipucunda ayrıca yazılır (`PayoutsService.cs` › `AwaitsRead`; `PayoutsService.cs` › `PaidUnread`). Henüz kesilmemiş kesinti faturaları (aşağıdaki tahminler) dahil değil; Pazarama'nın tahmini iade kargo borcu dahil (`PayoutsService.cs` › `PayoutBuilder.Build`). |
| **Teslim Bekleyen Sipariş** | NEW, PROCESSING, READY_TO_SHIP, SHIPPED durumundaki **TRY** siparişlerin net tutarı (`PayoutsService.cs` › `PendingDeliveryStatuses`); bakiyede yok, teslimden sonra girer. Kısmi iptal ve inceleme durumları dahil değil; bir aydan eski, paketsiz, hâlâ açık görünen Hepsiburada siparişi Genel Bakış'taki gibi girmez (`PayoutsService.cs` › `ExcludeStaleUnpackaged`). |
| **Sıradaki Ödeme** | Vadesi geçmemiş açık kayıtların ödeme günlerinden ödeyeceği tutar > 0 olan **ilk gün**. Günler mağaza ve bölge başına sırayla yürür: toplamı sıfır ya da eksi olan gün ödeme yapmaz, eksisi aynı mağazanın aynı bölgedeki **sonraki gününden düşülür** ("devreden kesinti", ipucunda yazılır; `PayoutBuilder.cs` › `Carry`). Trendyol ödeme gününde tutar, kayıtlar eksi tahmini kesintilerdir. Vadesi geçmiş ve tarihsiz kayıtlar girmez. |
| **Son Ödeme** | Son 90 gündeki en yeni, tutarı > 0 ödeme (yoksa en yenisi). Trendyol'da ödeme emrinin kendi tutarı; Hepsiburada'da o salının TotalPayment tutarı; n11 ve Pazarama'da o gün ödendi sayılan kayıtların toplamı: Pazarama ayrı bir ödeme tutarı vermez, n11'in gönderdiği gün toplamını ise panel kullanmaz (`PayoutsService.cs` › `PayoutBuilder.Build`). Bölge seçiliyken o bölgenin son pozitif ödemesi (`payouts.ts` › `lastPayout`). |
| **Vadesi Geçmiş Bekleyen** | Vadesi geçmiş ama bir ödemeye bağlanmamış bakiye; eksiyse bekleyen kesinti. "Ödenmeyecek" demek değil. Bir kayıt tek yerde sayılır: vadesi geçen kayıt gün satırından çıkar, yalnız burada görünür (sahip kararı, 13 Kas 2026). Vade geçti = kaydın ödenmesi gereken son gün geçti (`PayoutBuilder.cs` › `PaidOn`): Hepsiburada'da vadeden sonraki ödeme salısı, Trendyol Avrupa'da vadeden sonraki ayın 4. pazartesisi, diğerlerinde vade günü. Ayrıca son okunan Türkiye-Körfez ya da Azerbaycan ödemesi kendi gününe düşen bir kesintiyi almadıysa o kesinti burada bekler; Türkiye-Körfez kesintisi, mağaza Avrupa'dan da ödeme almışsa Avrupa ödemesine gider (`PayoutBuilder.cs` › `PayDay`). |
| **Erken Ödeme** | Son 90 günde alınan erken ödemelerin (Trendyol para hareketi `CashAdvance`) tutar toplamı. |

Para birimi: tutarlar yalnız TL kayıtlardan toplanır; başka para birimindeki kayıt (ör. Hepsiburada USD) TL'ye eklenmez, Toplam Güncel Bakiye ipucunda kendi para birimiyle ayrı yazılır ve kayıt listesinde kendi simgesiyle görünür (`PayoutsService.cs` › `IsLira`).

Kayıt durumu (`PayoutsService.cs` › `Status`; etiketler `payouts.ts` › `statusLabels`): **Ödendi**, **Tahmini** (vadesi
gelmemiş), **Vadesi Geçti** (ödeme henüz okunmamış olabilir); liste süzgecinde ayrıca **Bekleyen Kesinti** (eksi tutarlı,
ödeme günü gelmemiş grup; `payouts.ts` › `payoutState`). Pazarama'nın ödenmiş gününde satırdaki "Tahmini" rozeti başka bir şey söyler: ödeme
yapılmıştır, tutarı kayıtların toplamıdır. Durum süzgeci o günü "Ödendi" sayar; "Tahmini" seçilince gelmez (`payouts.ts` › `filterGroups`). Pazaryerine göre:
- Trendyol: kayıtta ödeme numarası var ve o ödeme listelenmişse Ödendi. Trendyol numarayı ödemeyi listelemeden yarım gün önce
  kesintilere yazar; numarası olup ödemesi listelenmemiş kayıtlar o **gelecek ödemede** toplanır, günü kayıtların kendi ödeme
  günlerinin en geçi (geçmiş gün değil), bölgesi çoğunluğun bölgesidir (`PayoutsService.cs` › `Stage`).
- Hepsiburada: durum `Paid` ise Ödendi, `WillBePaid` ise ödeme salısına kadar Tahmini, sonra Vadesi Geçti.
- n11: yalnız n11 ödendiğini söylerse Ödendi (kelimenin tamamı "ödendi", "ödeme yapıldı" ya da "paid"; "success" ve "başarılı" ödeme günü geçince). Başka her kelimede ("başarısız", "unpaid" dahil; havale bekleyen
  gün için yazdığı `Wait_Remittance` gibi) ödeme gününe (aşağıdaki tablo) kadar Tahmini, sonra **Vadesi Geçti**; n11 onaylayınca Ödendi olur
  (`PayoutBuilder.cs` › `Status`).
- Pazarama: "Ödeme Yapıldı" Ödendi, "…bekliyor" Tahmini; "İade - Tahsil edildi" kapanmış iadedir: Ödendi sayılır; bakiyeye,
  günün Geçmiş Ödemeler tutarına ve Son Ödeme'ye girmez, o günün kayıtlarında "Tahsil Edilen İade" satırı olarak toplamın dışında durur (`PayoutBuilder.cs` › `IsPazaramaCollected`); "Satış" ve "İade" vadesi gelmemişse Tahmini, geçmişse Vadesi Geçti.

**Ödeme günü kuralı** (`PayoutBuilder.cs` › `PayDay`; `PayoutBuilder.cs` › `ExpectDay`):

| Pazaryeri | Kural |
|---|---|
| Trendyol Türkiye-Körfez ve Azerbaycan | **Pazartesi** ödemesi o haftanın Pzt–Çar vadelerini, **perşembe** ödemesi Per–Paz vadelerini öder: satış kaydı vadesindeki ya da önceki ilk Pzt/Per'e, kesinti o gün ya da sonraki ilk Pzt/Per'e düşer (`PayoutBuilder.cs` › `PayoutDayOnOrBefore`; `PayoutBuilder.cs` › `PayoutDayOnOrAfter`). Ödeme günü geçmiş ama vadesi gelmemiş satış sonraki ödeme gününe kayar. Salı/Cuma "Erken Ödeme" günüdür, düzenli ödeme günü değildir. Kodda tatil takvimi yoktur: resmî tatil ödemeyi kaydırır ama tahmin kaydırmaz, gün tahminidir. |
| Trendyol Avrupa | Ayın **4. pazartesisi** (22–28'i arası); o güne kadar vadesi gelen her şey (`PayoutBuilder.cs` › `EuropePayoutDayOnOrAfter`). Vadesi ödeme gününün kendisi olan kayıt, o ödeme okunduğu hâlde alınmamışsa sonraki 4. pazartesiye kayar (`PayoutBuilder.cs` › `EuropePayoutDay`). Kayıt o pazartesi geçmeden "Vadesi Geçti" olmaz. |
| Hepsiburada | Her **salı**: vadeden (paymentDate, yoksa dueDate) sonraki ilk salı, vade salıysa o gün; o salı geçmeden kayıt "Vadesi Geçti" olmaz. |
| N11 | Gönderilmiş kayıt **havale tarihinde** (remittanceDate); durumu "wait" içeren bekleyen kayıt havale gününde ya da sonraki ilk **perşembe** (`PayoutsService.cs` › `DueDay`). Panelin ipucu yalnız "havale tarihinde öder" yazar (`payouts.ts` › `payoutRuleText`). |
| Pazarama | Aktarım tarihinde (TransferredDate); tarihi geçmiş ve ödenmemiş kayıt "Vadesi Geçti". **İade kargo borcu**: iade hareketinin merchantCargoDebt'i ödeneğe girmez; panel onu ayrı bir "İade Kargo Borcu" kaydı yapar ve iadeden en az **14 gün** sonraki ilk Pazarama ödeme gününe koyar; o gün ödendiyse Ödendi (`PayoutsService.cs` › `WithPazaramaCargoDebts`; `PayoutBuilder.cs` › `CargoDebtLagDays`). Gün de tutar da tahmindir. |

Trendyol gelecek ödeme tutarı = kayıtlar − **ödemeden önceki akşam kesilecek** tahmini kesintiler; o ödeme için faturası zaten
kesilmiş tür yeniden tahmin edilmez (`PayoutsService.cs` › `PayoutBuilder.Estimate`;
sabitler `ReportCosts.cs` › `PlatformServiceFeePerOrder`):
- Türkiye-Körfez ve Azerbaycan: kargo ve iade kargosu (mağazanın girdiği tutar, yoksa kargo tarifesinin paket fiyatı; kargo faturası kesilmiş sipariş
  hariç); platform hizmet bedeli paket başına **13,19 TL** ("Bugün Kargoda" işaretli ve sipariş günü kargoya verilen paket **5,99 TL**, Azerbaycan **10,99 TL**; `TrendyolPlatformFee.cs` › `PerPackage`);
  uluslararası hizmet bedeli yurt dışı satırların **%6**'sı; stopaj yurt içi satırların **KDV hariç** tutarının %1'i + yurt dışı
  satırların %1'i (KDV oranı bilinmeyen yurt içi satır stopaja girmez, sayısı tahminde yazılır; hiçbirinin oranı bilinmiyorsa "Stopaj tahmin edilemedi"); Azerbaycan'da stopaj yok.
- Mağazanın girdiği hizmet bedeli bu paket bedellerinin yerine geçer; mağaza iade kargosunu ödemediğini yazdıysa iade kargosu tahmin edilmez.
- Müşteriye teslim edilemeden geri gelen siparişin iade kargosu da tahmin edilmez: Trendyol yalnız gidişini faturalar (`ReportCosts.cs` › `NeverDelivered`).
- Avrupa: faturası kesilmemiş paketlerin kargo ve platform bedeli, bölgenin tüm satırlarının %6'sı ve %1 stopaj (KDV ayrılmadan).

**Toplam Güncel Bakiye bu tahmini içermez.**

**Ödeme Özeti** ayrı sekme değil, Hakediş sekmesindeki listedir: pazaryeri kartları, süzgeçler (Pazaryeri, Bölge, Durum,
tarih, tutar, Sıralama), "Gelecek Ödemeler" / "Geçmiş Ödemeler". Bugün yapılmış ödeme, gün bitene kadar Gelecek Ödemeler'de de durur ("Ödendi"; gün "Kısmen Ödendi"), böylece günün toplamı Genel Bakış'taki Bugünkü Hakediş'le aynıdır (`payouts.ts` › `upcomingWithToday`). Geçmiş Trendyol ödemesinde okunan kayıt toplamı ödeme
tutarından farklıysa fark yazılır (`payouts.ts` › `payoutGap`); kayıtlar ödemeden bir gün sonra okunduğu için o gün "henüz
okunmadı" yazar. Hepsiburada, n11 ve Pazarama'da ödenmiş gün bir grup olarak durur ("Ödendi"; Pazarama satırında ayrıca "Tahmini" rozeti); Hepsiburada grubunun tutarı
TotalPayment'tır, kayıtlarının toplamı Hepsiburada'nın kendi yuvarlamasıyla haftada ±0,04 TL'ye kadar farklıdır ve ekranda
yazılmaz. Trendyol tahmini Trendyol'un kendi ekranındaki tutardan farklı çıkabilir; farkın nedeni kesin bilinmez.

**n11 komisyonu**: n11 komisyon oranını paymentAmount'a değil, **paymentAmount − satıcı indirimi** tutarına uygular.
Hakediş satır listesi ve Raporlar'daki n11 komisyonu bu yüzden
oran × (ödenen − satıcı indirimi) olarak, okunurken satırın kayıtlı `sellerDiscount`'undan hesaplanır; senkron da aynı
rakamı yazar. Kupon
indirimi olan, indirimi okunamayan ya da indirimi ödenenden büyük satırın komisyonu **bilinmez** (Hakediş göstermez, Raporlar
siparişin tahminini korur), tahmin yürütülmez (`N11SettlementSyncJobHandler.cs` › `Commission`; `PayoutsService.cs` › `Commission`;
`ReportMarketplaceCommissions.cs` › `N11`).

**Bilinmeyen**: Pazarama'nın tahmini iade kargo borcu, aynı siparişin satış ödeneğinde zaten düşülen gidiş kargosunu da
içeriyor olabilir; içeriyorsa panel o ödemeyi olduğundan düşük gösterir. Pazarama ödeme tutarını bildirmez: geçmiş günün tutarı
o günün ödendi denen kayıtlarının toplamıdır ve "Tahmini" işaretiyle durur (`payouts.ts` › `isSummedPayout`). Tahsil edilen iadenin hangi ödemeden
alındığı bilinmez; o günde başka ödenmiş kayıt yoksa gün listede görünmez, iade sipariş numarasıyla aranınca bulunur.

**5.3.5 Reklam raporu** (Raporlar'da, Promosyon'da değil). Raporlar › Genel Bakış'taki "Reklam · Trendyol" kartı ve "ROAS
(kampanya)" satırı **Trendyol Reklam Raporu** penceresini açar. Satıcı Trendyol Reklam Yönetimi'nden indirdiği "Ürün
Reklamları Raporum" .xlsx dosyasını yükler; **her yükleme ayrı saklanır, mağaza başına en yenisi gösterilir**. Rakamlar
kampanyaların **başından rapor anına kadarki** toplamlardır; seçili dönemin rakamı değildir ve Net Kâr'dan düşülen
"Trendyol Reklamı" ile **toplanmaz**. Rapor okunamazsa pencere bunu söyler ve kendiliğinden yeniden dener. 7 günden eski rapor "eski" işaretlenir (`AdReport.tsx` › `staleDays`; `AdReportService.cs` › `LatestAsync`).
Kârlılıktaki **Trendyol Reklamı** cari hesaptaki reklam bedelidir; Reklam Payı = bu tutar ÷ ciro.

## 5.4 Promosyon

_Son doğrulama: 9 Aralık 2026._

Sayfa **Promosyon** (üstte "Analiz"). Yalnız **Trendyol** mağazaları; silinmiş ve test bağlantıları listelenmez. Sekmeler
(`?tab=`): **Ürün Komisyon Tarifesi**, **Plus Komisyon Tarifesi**, **Avantajlı Ürün Etiketi**, **Flash Ürünler**
(`PromotionsPage.tsx` › `tabKeys`). **Pazaryerine gönderim yoktur**: hiçbir sekme Trendyol'a fiyat, teklif ya da seçim yazmaz
(`CommissionTariffEndpoints.cs` › `MapCommissionTariffEndpoints`).

**Ürün Komisyon Tarifesi**

- Trendyol satıcı panelinden indirilen .xlsx (en çok 10 MiB) yüklenir; geçerli günler seçilir. Her satır için bantlar, her
  bandın komisyonu ve kalan kâr, en çok kâr bırakan bant gösterilir. Metin olarak yazılmış, yalnız noktalı ve noktadan sonra
  üç haneli sayı ("1.250") belirsizdir: satır alınmaz ve nedeni uyarıda yazar; Plus, Avantajlı Ürün Etiketi ve Flash dosyalarında
  yalnız o değer bilinmiyor sayılır. Binlik olamayacak değer okunur: 0 ile başlayan sayı ("0.125") ve komisyon oranı ("21.500" = %21,5)
  (`ImportFileReader.cs` › `AmbiguousNumber`).
- **Yeni dosya eskisini değiştirir**: günleri yeni dosyayla **çakışan** ve **tüm günleri geçmiş** dosyalar aynı kayıtta
  silinir (satırları, seçimleri, dosyasıyla). Yürürlükte olup yeni dosyanın kapsamadığı günleri olan dosya bitene kadar
  kalır. Yükleme başarısızsa eskiler korunur. Ekranda: "Yeni dosya yüklenince önceki dosya ve satırları silinir; yürürlükteki
  başka haftanın tarifesi bitene kadar kalır." (`CommissionTariffsPanel.tsx` › `CommissionTariffsPanel`; `CommissionTariffService.cs` › `ReplacedFilesAsync`).
- **Excel İndir**: seçimleri Trendyol'un kendi tarife dosyasına yazar ("YENİ TSF (FİYAT GÜNCELLE)" ve "Tarife Seçimi");
  dosyayı Trendyol'a **satıcı kendisi** yükler. İki dönemli dosyada aynı fiyat "7 Günlük Fiyat" olarak yazılır.
  Seçim yapmak ve Excel İndir Sahip, Yönetici ve İşletme içindir; Muhasebe ve Salt Okunur seçilenleri kapalı düğmelerle görür (`TariffPlan.tsx` › `TariffPlanBody`).
  **Toplu Seçim**'deki "Yapılan Seçimleri Kaldır" ve "Tüm Kolonlardan Seçimleri Kaldır" ancak onaydan sonra kaldırır (`TariffFilters.tsx` › `BulkPicker`).
- Kâr = fiyat − komisyon − maliyet (güncel) − kargo − hizmet bedeli − %1 stopaj − Net KDV. Kargo mağazanın girdiği tutar, yoksa öğrenilen kargo
  tarifesi, hiç kargo faturası gelmemiş mağazada 100 TL'dir; hizmet bedeli mağazanın girdiği tutar, yoksa 13,19 TL'dir (`OwnStoreCosts.cs` › `TrendyolCargo`).
  Maliyet, KDV ya da kargo tutarından biri yoksa kâr **bilinmiyor**; KDV ürün modelininkidir. "Kâr Oranı" = kâr ÷ maliyet (`UnitProfit.cs` › `UnitProfit`; `CommissionTariffService.cs` › `OnCost`).
  Panelin ipucu bunu aynen söyler (`PromotionOffersPanel.tsx` › `PromotionOffersPanel`).
- Raporlardaki komisyon tarifeden değil, sipariş ve finans kayıtlarından gelir (sahip kararı, 13 Kas 2026; ipucu da böyle yazar,
  `CommissionTariffsPanel.tsx`).

**Plus Komisyon Tarifesi, Avantajlı Ürün Etiketi, Flash Ürünler**

- Her biri kendi .xlsx dosyasıyla çalışır (10 MiB). Yanlış sekmeye başka türün dosyası yüklenirse doğru türe kaydedilir ve
  söylenir. Bir dosya yüklenirken bırakılan ikinci dosya alınmaz.
- **Yeni dosya eskisini koşulsuz değiştirir** (aynı mağaza ve tür için; teklif haftalıktır). "Dosyayı Sil" ile elle de
  silinir (`PromotionOfferService.cs` › `DeleteAsync`).
- Hesap: teklif fiyatındaki komisyon ve kalan kâr, bugünkü fiyatla kalanın yanında. Plus: Plus üst fiyat limitinde önerilen
  komisyon. Avantajlı Ürün Etiketi: her yıldızın üst fiyatı, yürürlükteki Ürün Komisyon Tarifesi bandıyla (tarife yoksa oran
  bilinmez). Flash: tarifeye dahil üründe flaşın başladığı haftanın bandı. Mevcut komisyon sırası: son Plus dosyası → son
  flash dosyası → son 120 günde o barkodun sipariş satırındaki oran → mağazanın girdiği komisyon yüzdesi. Varyant maliyetleri farklıysa kâr aralık olarak gösterilir.
- **Excel'e aktarma yok**; Excel İndir yalnız Ürün Komisyon Tarifesi'nde.

## 5.5 Saat dilimi özeti

_Son doğrulama: 9 Aralık 2026._

| Yer | Saat |
|---|---|
| Genel Bakış ve Raporlar günleri | Hesabın saat dilimi (canlı Europe/Istanbul), sipariş zamanına göre |
| Raporlar dönem düğmeleri | İstanbul günü (5.2.5) |
| Hakediş vade/ödeme günleri | Her zaman İstanbul |
| Trendyol sevk son zamanı | Gerçek UTC anı (23:59 İstanbul = 20:59Z) |
| Reklam raporu zamanı | Dosya adındaki İstanbul saati |
| Hepsiburada yazdığı ve sorguladığı saatler | İstanbul yerel |
| Veritabanı | Her zaman UTC |
