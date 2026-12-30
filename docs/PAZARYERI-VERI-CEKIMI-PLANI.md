# Pazaryeri veri çekimi ve anlık işlemler

## 2. Kullanıcı kararları
- **İlk çekim:** her veri türü platformun izin verdiği kadar, **en çok 3 ay** (Trendyol sipariş akışının azamisi).
  Sınırı belgelenmemiş veya 3 aydan uzun olan türler 3 ay okunur. Platform 3 aydan kısa izin veriyorsa (HB siparişleri 1 ay,
  Shopify `read_orders` 60 gün) o sınır geçerli. **Hepsiburada istisnası:** iade ve sorular da 1 ay (siparişle aynı).
  **Shopify iade istisnası:** iadeler 180 gün geriden okunur (5.1).
- **Webhook:** her platformda dış kaydı kullanıcı onaylar. Yoklama yedek olarak kalır; bildirimler sağlıklıyken
  seyrekleşir.
- **Anlık işlemler:** istek içinde doğrudan çalışır; zaman aşımı veya belirsiz sonuçta otomatik olarak kuyruğa düşer.
- **Trendyol vitrinleri:** vitrinler otomatik tespit edilir; aktif olanlar sık, diğerleri seyrek okunur.
- **Worker:** kopya sayısını `production.env`'deki `MARKETPLACEHUB_WORKER_REPLICAS` belirler; satır yoksa 1'dir, en çok 4 olur
  (`deploy/compose/compose.yaml`; `WorkerReplicas`).

---

## 3. Platform API sınırları (resmi dokümandan, 2026-10-18)
Güven sütunu:
- **R**: resmi doküman.
- **N**: repodaki plan notu (resmi dokümandan yazılmış).
- **B**: belgelenmemiş. Bu durumda canlıda bugün sorunsuz çalışan değer kullanılır.

### Trendyol (developers.trendyol.com)
| Konu | Sınır | Güven |
|---|---|---|
| Sipariş akışı (stream) | 3 ay geçmiş; istek başına ≤14 gün; yalnız son değişiklik tarihine göre filtre; sayfa ≤200, `nextCursor` | R |
| Sipariş paketleri V2 | 1 ay geçmiş (5 Mart 2026'dan beri); istek başına ≤14 gün; `orderNumber`, istek başına ≤50 `shipmentPackageIds`; sayfa ≤200; sorgu başına ≤10.000 kayıt | R |
| Sipariş okuma kotası | Dakikada 30 / 40 / 50 / 100 (ürün listeleme limiti kademesine göre); aşımda 429 | R |
| Genel kota | Aynı uç noktaya 10 sn'de 50 istek; Retry-After belgelenmemiş | R |
| Stream aralığı | İstekler arası 5 sn **öneriliyor** (zorunlu değil) | R |
| İadeler (getClaims) | Tarih filtresi son değişikliğe göre; sayfa ≤200; 1000/dk; geçmiş derinliği belgesiz (kod 3 ay okuyor, çalışıyor) | R / B |
| Sorular | İstek başına ≤14 gün (aşılırsa sessizce kırpılır); sayfa ≤50; okuma 1000/dk, yanıt 500/dk; geçmiş belgesiz (kod 3 ay okuyor) | R / B |
| Kargo firması değişimi | Aynı paket için 5 dk'da en çok 1 | R |
| Tedarik edememe | Kısmi iptalde paket ID'si ve kargo barkodu değişir | R |
| Fatura linki | 409: pakete zaten fatura var veya link başka pakette kullanılmış. `invoiceLink` yalnız paket Invoiced olunca dolu | R |
| Vitrinler | TR (varsayılan) + DE, SA, AE, GR, SK, RO, CZ, BG, KW | R |
| Webhook | 13 sipariş statüsü (boş liste = hepsi); Basic Auth veya API key; tam paket yükü (vitrin kodu yok, `orderCountryCode` var); başarılı olana kadar 5 dk'da bir yeniden dener, süre dolunca **PASİF'e alır**; satıcı başına ≤15 webhook; URL'de "Trendyol", "Dolap", "Localhost" geçemez; Trendyol periyodik çekmeyi de öneriyor | R |

### Hepsiburada (developers.hepsiburada.com)
| Konu | Sınır | Güven |
|---|---|---|
| Kota (sipariş servisleri) | Saniyede 1.000 istek; 429 + `X-RateLimit-Reset` | R |
| Ödemesi tamamlanmış siparişler | İstek başına ≤24 saat (aşılırsa kırpılır); tarihsiz çağrı yalnız son 1 gün; sayfa ≤100 | R |
| Paketler (gönderime hazır, bozulan) | İstek başına ≤24 saat; sayfa ≤10 | R |
| Kargoda / teslim edilen / edilemeyen / iptal | Son 1 ay; sayfa ≤50; teslim edilende `hasInvoice` var | R |
| Faturası eksik paketler | `missing-invoice` listesi; tarih filtresi yok; sayfa ≤50 | R |
| Talepler (iadeler) | Talep tarihi ve durum tarihi filtresi; sayfa ≤100; geçmiş belgesiz (kod 30 gün) | R / B |
| Sorular (Satıcıya Sor) | Oluşturma ve değişiklik tarihi filtresi; sayfa varsayılan 25 (üst sınır belgesiz) | R / B |
| İptal (satıcı) | Günde en çok 100 | R |
| Webhook | Sipariş: 8 uç (`/orders`, `/packages`, iptal, unpack, intransit, deliver, undeliver, adres). Talep: 5 uç. Yalnız Basic Auth. Yanıt **5 sn altında** olmalı; 1 saatte 20'den fazla yavaş yanıt → akış kara listeye alınır. Yeniden deneme politikası belgesiz. Önce SIT, sonra canlı | R |

### N11 (developer.n11.com)
| Konu | Sınır | Güven |
|---|---|---|
| Siparişler | **2024-11-01'den beri** (~23 ay; "3 ay" bir API sınırı değil); istek başına ≤15 gün (aşılırsa **sessizce kırpılır**); son değişikliğe göre filtre; sayfa ≤100; 1000/dk | R |
| İadeler (SOAP) | Yalnız talep tarihi (gün hassasiyeti) + durum filtresi; değişiklik filtresi yok; sayfa 20 sabit; geçmiş belgesiz (kod 90 gün) | R / B |
| Sorular (SOAP) | Liste dakikada 1 | R |
| Ürün okuma | Sayfa ≤250; değişiklik filtresi yok | R |
| Webhook | Yok | R |

### Pazarama (isortagim.pazarama.com/auth/integration — tarayıcıda okundu)
| Konu | Sınır | Güven |
|---|---|---|
| Siparişler (`getOrdersForApi`) | Sipariş tarihi filtresi; **saat ve dakika verilebilir** (yalnız gün değil); istek başına ≤1 ay; bitiş tarihi hariç; ayrıca **sipariş kalemi statüsüne göre** filtre; sipariş no ile 6 aya kadar; değişiklik tarihi filtresi yok. Örnek istekte sayfa 500 | R |
| Statü tarihçesi | 21.04.2026'dan beri yanıtta `orderItemStatusHistory` (statü değişim tarihleri) var | R |
| İadeler (`getRefund`) | Talep tarihi (**saat ve dakika verilebilir**) + iade statüsü filtresi; geçmiş ve aralık sınırı yazmıyor | R / B |
| Sorular | Filtre servisinde tarih veya sınır yazmıyor | B |
| Okuma kotaları | Servis limitleri sayfasında okuma kotası yok (kodun 60/dk ve 30/dk değerleri temkinli varsayım) | B |
| Fiyat / stok | Satıcı başına istekler arası 10 sn; istek başına ≤3.000 ürün; sonuç 4 saate kadar gecikebilir | R |
| Ürün ekleme | İstekler arası 10 sn; istek başına ≤500 ürün | R |
| Webhook | Doküman menüsünde webhook bölümü yok → yoklama | R |

### Shopify (shopify.dev)
| Konu | Sınır | Güven |
|---|---|---|
| Sipariş geçmişi | `read_orders` ile son 60 gün; `read_all_orders` (Shopify onayı) ile tümü | R |
| Artımlı okuma | `updated_at` sorgusu + `UPDATED_AT` sıralaması; sayfa ≤250; sayfalama ≤25.000 kayıt | R |
| Kota | GraphQL: Standard 100 puan/sn (Advanced 200, Plus 1000); tek sorgu ≤1.000 puan; aşımda `THROTTLED` | R |
| Webhook | Yük REST biçiminde; yanıt ≤5 sn; 4 saatte 8 deneme; **8 ardışık hatada abonelik silinir**; sıralama garantisi yok; tekilleştirme `X-Shopify-Webhook-Id` ile; FULFILLMENTS_* konuları `read_fulfillments` ister | R |

---

## 4. Platform parametreleri

Aralıklar uygulama varsayılanlarıdır (`ScheduledJobProducer.PolicyCatalog.cs` › `DefaultPolicies`;
`ScheduledOrderPollingCadencePolicy.cs` › `ForPlatform`; `ScheduleCadencePolicies.cs` › `SyncCadencePolicy`); kullanıcı
panelden sınırlar içinde değiştirebilir.

**İlkeler:**
- **Yeni sipariş:** bildirim (webhook) yokken 2 dk'da bir okunur. Trendyol, Hepsiburada ve Shopify bildirimleri sağlıklıyken
  okuma 8 dk'lık güvenlik taramasına seyrekleşir, geçmiş kurtarma 60 dk olur; Trendyol ve Shopify'da açık sipariş taraması
  da 60 dk olur (`TrendyolAndConnectionPolicies.cs` › `WebhookPollingPolicy`).
- **Artımlı okuma:** son değişiklik filtresi olan yerde kayıtlı son noktadan örtüşmeyle okunur.
- **Sorular:** taban 2 dk; yeni soru gelmeden geçen her yarım saat aralığı ikiye katlar, en çok 10 dk; yeni soru gelince
  tabana döner (`QuestionCadencePolicy`).
- **İadeler:** her pazaryerinde en sık 10 dk'da bir. Açık iade yokken bir gün yeni talep gelmezse 20 dk, bir hafta
  gelmezse 30 dk. Hepsiburada bildirimleri sağlıklıyken açık iade varsa 30 dk, yoksa 60 dk (`ReturnCadencePolicy`).
- **Günlük işler:** günlük sipariş ve iade kontrolleri İstanbul saatiyle 14:00–17:00 (`DailyScheduleWindowPolicy`), kategori ve
  marka listeleri 06:00–10:00 (`ReferenceReadSchedulePolicy`), ilan bağlantısı doğrulaması 03:00–06:00
  (`ListingVerificationPolicy`) arasında başlar.
- **Test (stage) bağlantısı:** en sık 10 dk'da bir okunur.
- **Finans** kayıtları 6 saatte, kategori ağacı günde, marka listesi haftada bir okunur (`ReferenceReadSchedulePolicy`).

### 4.1 Trendyol
| Veri türü | Aralık | Kapsam |
|---|---|---|
| Yeni/değişen sipariş (stream, son değişiklik) | 2 dk (bildirim sağlıklıyken 8 dk) | Son 10 dk örtüşme; TR ve son 24 saatte siparişi olan vitrinler her turda |
| Diğer vitrinler | Turda en çok 1 sessiz vitrin ve 1 yoklama | Son 90 günde siparişi olan sessiz vitrin 30 dk'da bir; siparişi olmayan listedeki vitrin 6 saatte, listede olmayan 24 saatte bir yoklanır; listede olmayan reddedilirse 30 gün atlanır (`TrendyolStorefrontPolicy`) |
| Geçmiş kurtarma | 15 dk | İkinci artımlı okuma |
| Açık paket durumu | 30 dk | Paketler 50'lik gruplarla |
| Sipariş kontrolü kısa / günlük | 1 sa / 24 sa | Son 1 / 90 gün, 14 günlük stream pencereleriyle, aktif vitrinler |
| Fatura uzlaştırma | 15 dk | Yerel faturası teyitsiz paketler her turda; son 90 günün kargoya hazır, kargoda, teslim edilmiş, teslim edilememiş, iade ya da kısmi iptal durumundaki faturasız paketleri 6 saatte bir (`TrendyolInvoiceReconciliationPolicy`) |
| Kargo bilgisi | 30 dk | Son 90 gün |
| İadeler (getClaims, son değişiklik) | 10–30 dk | Son 15 dk örtüşme, sayfa 200 |
| Açık iade durumu | 30 dk | Açık iadeler |
| İade kontrolü kısa / günlük | 1 sa / 24 sa | Son 1 / 90 gün |
| Sorular | 2–10 dk | Son 14 gün; `WAITING_FOR_ANSWER`, `WAITING_FOR_APPROVE`, `ANSWERED`, `REPORTED`, `REJECTED` |

**Kota:** sipariş servisleri dakikada 30 istekten başlar (Trendyol daha yüksek kademe bildirirse öğrenilir); %40'ı ön
plana (yeni sipariş, kullanıcı ve anlık işlem), kalanı arka plana ayrılır. Stream sayfaları arasında 5 sn, ayrı sorgular
arasında 1 sn beklenir. Genel kota uç nokta başına 10 sn'de 50 istektir (`TrendyolOptions`).

### 4.2 Hepsiburada
| Veri türü | Aralık | Kapsam |
|---|---|---|
| Yeni sipariş + paket taraması | 2 dk (bildirim sağlıklıyken 8 dk) | Kargoda, teslim edilen ve edilemeyen listeleri en sık 5 dk'da bir |
| Geçmiş kurtarma | 15 dk | Artımlı; en eski 1 ay |
| Açık sipariş durumu | 2 dk | Turda 25 sipariş |
| İptal listesi | 15 dk / günde 1 | Son 1 gün / son 30 gün (`HepsiburadaCancellationPolicy`) |
| Fatura uzlaştırma | 30 dk | `missing-invoice` listesi ve teslim edilen siparişler; turda 100 |
| İadeler (talepler, durum tarihi) | 10–60 dk | Artımlı okuma en az son 2 gün; her saatin ilk turu son 30 günü tümden okur |
| Açık iade durumu | 30 dk | Açık iadeler |
| Sorular | 2–10 dk | Son 7 gün |

**Kota (dakikada):** OMS 600, listeleme (fiyat ve stok) 100, katalog 180 ve ürün güncelleme 100 (ikisi de sunucu IP'si ortak;
istekler 0,4 saniye arayla gider; güncellemeye dakikada en çok 94 izin verilir, fazlası bekler; 429 gelirse ve `MARKETPLACEHUB_HEPSIBURADA_CATALOG_SHARING` `on` ise 30 dakika yarı hız), Satıcıya Sor 60, finans 60 (`HepsiburadaRateLimitHandler`).

### 4.3 N11
| Veri türü | Aralık | Kapsam |
|---|---|---|
| Yeni/değişen sipariş (son değişiklik) | 2 dk | En az 10 dk örtüşme; 14 günlük pencereler (`N11OrderHistoryPolicy`) |
| Geçmiş kurtarma | 15 dk | |
| Sipariş kontrolü kısa / günlük | 1 sa / 24 sa | Son 1 / 90 gün |
| İadeler (yalnız talep tarihi) | 10–30 dk | Her turda son 2 gün; 30 dk'da bir son 45 gün (`ReturnRereadPolicy`) |
| Sorular (liste dakikada 1) | 2–10 dk | Son 14 gün |

**Kota (dakikada):** sipariş 600, ürün ve ürün görevleri 120, kategori 30, SOAP 60, soru listesi 1 (`N11Options`). N11'de
webhook yok.

### 4.4 Pazarama
| Veri türü | Aralık | Kapsam |
|---|---|---|
| Yeni sipariş (sipariş tarihi) | 2 dk | Son 2 takvim günü ve bugün |
| Geçmiş kurtarma | 15 dk | Son 7 gün |
| Açık sipariş durumu | 2 dk | Açık sipariş turdaki sayıyı aşarsa son 3 ayın 28 günlük pencereleriyle toplu, değilse sipariş numarasıyla (`PazaramaOpenOrderPolicy`) |
| İadeler (talep tarihi) | 10–30 dk | Her turda son 2 gün; 30 dk'da bir son 45 gün |
| Sorular | 2–10 dk | Son 14 gün |

**Kota:** sipariş 60/dk, diğer okumalar 30/dk, fiyat-stok ve ürün açma 12,5 sn arayla (`PazaramaOptions`). Pazarama'da
webhook yok; yoklama sürer.

### 4.5 Shopify
| Veri türü | Aralık | Kapsam |
|---|---|---|
| Yeni/değişen sipariş (`updated_at`) | 2 dk (bildirim sağlıklıyken 8 dk) | Son 10 dk örtüşme |
| Geçmiş kurtarma | 60 dk | Artımlı; günde bir son 3 ay tümden (`ShopifyOrderHistoryPolicy`) |
| Açık sipariş durumu | 30 dk (bildirim sağlıklıyken 60 dk) | |
| Sipariş kontrolü kısa / günlük | 45 dk / 3 gün | |
| Fatura uzlaştırma | 6 saat | |
| İadeler | 10–30 dk | Son 15 dk örtüşme |

### 4.6 PTT AVM
| Veri türü | Aralık | Kapsam |
|---|---|---|
| Yeni sipariş | 2 dk | Son 2 gün; 35 günlük pencereler (`PttAvmOrderHistoryPolicy`) |
| Geçmiş kurtarma | 15 dk | |
| Açık sipariş durumu | 15 dk | Açık siparişlerin bulunduğu pencereler |
| İadeler (sipariş satırından) | 10–30 dk | Son 2 gün; 6 saatte bir son 3 ay (`PttAvmReturnReadPolicy`) |

**Kota:** sipariş 30/dk, diğer okumalar 30/dk, ürün ve stok yazma 15 sn arayla (`PttAvmOptions`).

---

## 5. İlk aktarım (yeni bağlantı)

### 5.1 Pencereler
İlk aktarım her veri türünü platformun izin verdiği kadar, **en çok 3 ay** okur (`PlatformHistoryLimits`); Hepsiburada'da
1 aydır, Shopify iadeleri 180 gün geriden okunur (`ShopifyReturnInitialLookbackDays`).

| Platform | Sipariş | İade | Soru |
|---|---|---|---|
| Trendyol | 3 ay (stream azamisi) | 3 ay | 3 ay |
| Hepsiburada | 1 ay | 30 gün | 1 ay |
| N11 | 3 ay (2024 Kasım'dan eski veri yok) | 90 gün | 3 ay |
| Pazarama | 3 ay | 90 gün | 3 ay |
| Shopify | 3 ay (60 günden eskisi `read_all_orders` ister) | 180 gün | — |
| PTT AVM | 3 ay | Siparişlerle | — |

### 5.2 Okuma biçimi
| Platform | Sipariş |
|---|---|
| Trendyol | Stream, 14 günlük pencereler |
| Hepsiburada | 24 saatlik pencereler ve paket liste uçları |
| N11 | 14 günlük pencereler |
| Pazarama | 28 günlük pencereler |
| PTT AVM | 35 günlük pencereler |
| Shopify | `updated_at` sorgusu, sayfa sayfa |

---

## 11. Kaynaklar
- **Trendyol:** developers.trendyol.com — sipariş paketleri (V2 ve stream), servis limitleri, getClaims, sorular, fatura
  linki, webhook model / create / update / activate, changelog (05.03, 02.06, 29.06, 30.07.2026).
- **Hepsiburada:** developers.hepsiburada.com — sipariş entegrasyonu önemli bilgiler (28.09.2026), Efsane Kasım duyurusu
  (28.09.2026), webhook rehberleri (08.05.2026), test süreci (21.05.2026), talep entegrasyonu (04.06.2026), Satıcıya Sor.
- **N11:** developer.n11.com — sipariş listeleme, sipariş kalemi güncelleme, fatura linki, iade talepleri, ürün soru-cevap,
  fiyat-stok, changelog.
- **Pazarama:** isortagim.pazarama.com/auth/integration — servis limitleri (5.10.2026), siparişler, iadeler (17.02.2026),
  soru filtreleme (22.12.2025), changelog (21.04.2026 statü tarihçesi).
- **Shopify:** shopify.dev — access scopes, orders query, pagination, GraphQL rate limits, webhooks (delivery structure,
  https, best practices, ignore duplicates, verify), versioning.

---
