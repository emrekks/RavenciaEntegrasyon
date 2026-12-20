# Pazaryeri veri çekimi ve anlık işlemler

## 2. Kullanıcı kararları
- **İlk çekim:** her veri türü platformun izin verdiği kadar, **en çok 3 ay** (Trendyol sipariş akışının azamisi).
  Sınırı belgelenmemiş veya 3 aydan uzun olan türler 3 ay okunur. Platform 3 aydan kısa izin veriyorsa (HB siparişleri 1 ay,
  Shopify `read_orders` 60 gün) o sınır geçerli. **Hepsiburada istisnası:** iade ve sorular da 1 ay (siparişle aynı).
- **Webhook:** alıcı ve kayıt kodu yazılır; her platformda dış kaydı kullanıcı onaylar. Yoklama yedek olarak kalır ve
  seyrekleşir.
- **Hepsiburada webhook:** SIT merchant id ve şifresini kullanıcı HB'den talep eder. Base URL, Basic Auth ve HB'ye gidecek
  metni biz hazırlarız; onaya kadar yoklama sürer.
- **Anlık işlemler:** istek içinde doğrudan çalışır; zaman aşımı veya belirsiz sonuçta otomatik olarak kuyruğa düşer.
- **Trendyol vitrinleri:** vitrinler otomatik tespit edilir; aktif olanlar sık, diğerleri seyrek okunur.
- **İkinci worker:** şimdilik yok.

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
| Sorular | İstek başına ≤14 gün (aşılırsa sessizce kırpılır); sayfa ≤50; okuma 1000/dk, yanıt 500/dk; geçmiş belgesiz (kod 1 yıl) | R / B |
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

## 4. Platform parametreleri — bugün → olacak

**İlkeler:**
- **Yeni sipariş:** webhook yokken ≤1 dk kontrol. Webhook sağlıklıyken 15 dk güvenlik taraması.
- **Artımlı okuma:** son değişiklik filtresi olan her yerde watermark − 10 dk örtüşmeyle yapılır. Sabit geniş pencere yalnız
  uzlaştırma turlarında okunur.
- **Seyreltilen kontroller:** filtresi olmayan veriler (N11/Pazarama iadeleri) sık ama dar okunur, seyrek ama geniş okunur.
- **Sorular** hacim çok düşük olduğu için uyarlanır aralıkla okunur:
  - taban 2 dk,
  - boş dönüşte ×2, en çok 10 dk,
  - yeni soru gelince tabana döner.
- **Gece:** sunucu gece de çalışır; ayrı gece kadansı yok. Açılışta tüm artımlı okumalar hemen çalışır ve webhook
  abonelikleri kontrol edilir.
- **Kod varsayılanları:** yeni değerler kod varsayılanı olur; `IsKnownDefault` listesi güncellenir. Kullanıcının bilinçli
  seçtiği değer ezilmez.

### 4.1 Trendyol
| Veri türü | Bugün | Olacak (webhook yok) | Webhook sağlıklıyken |
|---|---|---|---|
| Yeni/değişen sipariş (stream, son değişiklik) | 180 sn; her turda 14 vitrin; tur ~70–120 sn | **60 sn**; TR + son 90 günde siparişi olan vitrinler; watermark − 10 dk; tur ≤15 sn | 15 dk |
| Pasif vitrin yoklaması | Her turda 13 vitrin | Resmi 9 vitrin 6 saatte bir, turda en çok 1; QA/OM/BH/AZ 24 saatte bir (400/404 → 30 gün atlanır) | Aynı |
| Geçmiş kurtarma (ikinci artımlı okuma) | 15 dk; 14 vitrin | 15 dk; aktif vitrinler | 60 dk |
| Açık paket durumu | 3 dk; turda 1 sipariş; sipariş başına ≤28 istek | **30 dk**; son 30 gündeki tüm açık paketler V2 ile 50 ID'lik gruplar halinde. 30 günden eski açık paketler günde 1 kez stream penceresiyle (bilinen durum tarihi ±6 gün, kendi vitrini) | 60 dk |
| Sipariş uzlaştırma kısa / orta / günlük | 15 dk / 1 sa / 24 sa; 1 / 3 / 90 gün; sipariş başına tekil V2 (90 gün turu hep ıskalıyor) | 1 sa / 6 sa / 24 sa; son 1 / 3 / 90 gün **stream pencereleriyle** (90 gün = 14 günlük 7 pencere), aktif vitrinler | Aynı |
| Fatura uzlaştırma | 15 dk; 50 sipariş; ≤600 sn; faturasız her paket 15 dk'da bir | Yerel faturası teyitsiz paket: 15 dk. Kargodaki/teslim edilmiş faturasız paket (≤30 gün): 6 saat, V2 50'li gruplar. 30–90 gün: **6 saat**, stream pencereleriyle toplu (bugün 6 paket). Yeni / işleme alınmış / ödeme bekleyen ve 90 günden eski: kapsam dışı. Koşu ≤30 sn. 0.9 kontrolü olumlu çıkarsa panel dışı faturalar sipariş akışıyla ≤2 dk'da gelir; bu tur yedek kalır | Aynı (panel dışı fatura linki bildirim tetiklemeyebilir) |
| Kargo bilgisi | 5 dk; 1 paket; paket başına ≤14 istek + stream | 30 dk; son 30 gün V2 50'li gruplar; 30–90 gün günde 1 | Aynı |
| İadeler (getClaims, son değişiklik) | 3 dk; watermark − 15 dk; sayfa 50 | 3 dk; watermark − 15 dk; sayfa 200 | Aynı (iade webhook'u yok) |
| İade durum taraması | 3 dk; 25 iade | 30 dk (artımlı okuma durum değişikliğini zaten getiriyor) | Aynı |
| İade uzlaştırma kısa / orta / günlük | 15 dk / 1 sa / 24 sa; 1 / 3 / 90 gün | 1 sa / 6 sa / 24 sa; 1 / 3 / 90 gün | Aynı |
| Sorular | 60 sn sabit; son 14 gün; statü listesinde geçersiz `UNANSWERED`, eksik `WAITING_FOR_APPROVE` | Taban 2 dk, geri çekilme en çok 10 dk; son 14 gün; statüler `WAITING_FOR_ANSWER`, `WAITING_FOR_APPROVE`, `ANSWERED`, `REPORTED`, `REJECTED` | Aynı |
| Stok uzlaştırma | Kapalı (dış yazma kapalı) | Değişmez | — |
| Referans verisi | 24 saat | 24 saat | — |

**Kota bütçesi:**
- Sipariş kotası (30/dk, kademe teyidiyle 40/50/100) ikiye bölünür:
  - **Ön plan (fg) 12/dk:** yeni sipariş, kullanıcı ve anlık işlem okumaları.
  - **Arka plan (bg) 18/dk:** diğer okumalar.
- Stream'de 5 sn aralık aynı imleç zincirinin sayfaları arasında uygulanır; farklı okumalar arasında en az 1 sn.
- Genel 50 / 10 sn kotası uç nokta başına ayrı tutulur.
- **Hedef:** sipariş kotası kullanımı ≤%20 (yaklaşık saatte 100–150 istek).

### 4.2 Hepsiburada
| Veri türü | Bugün | Olacak (webhook yok) | Webhook sağlıklıyken |
|---|---|---|---|
| Yeni sipariş + paket taraması | 60 sn; her uçta sayfa 10 | 60 sn; sipariş sayfası 100, liste uçları 50, paket uçları 10 (resmi azami) | 15 dk |
| Geçmiş kurtarma | 15 dk (artımlı, en eski 1 ay) | 15 dk | 60 dk |
| Açık sipariş durumu | 3 dk; turda 5 sipariş | 3 dk; turda 25 sipariş | 30 dk |
| İptal ve bozulan paket listeleri | Okunmuyor | 15 dk; son 1 gün (iptal) ve son 24 saat (bozulan); günlük tur son 1 ay | 60 dk |
| Paket durum uzlaştırması | 24 saat; batch 10 | Aynı | Aynı |
| Fatura uzlaştırma | 5 dk; 100 sipariş tek tek | **30 dk**; `missing-invoice` listesi (1–2 istek) + teslim edilen listesindeki `hasInvoice` | Aynı |
| İadeler (talepler, durum tarihi) | 3 dk; watermark − 15 dk | 3 dk; watermark − 15 dk | 15 dk (talep bildirimleri açıksa) |
| İade durum taraması | 3 dk; 7 statü × 30 gün | 30 dk | 60 dk |
| Sorular | 60 sn; son 7 gün; sayfa 25 | Taban 2 dk, en çok 10 dk; değişiklik tarihine göre artımlı; sayfa 25 | Aynı |
| Referans verisi | 24 saat | 24 saat | — |

**Kota bütçesi:** bugün sınırlayıcı yok. Paylaşılan kova eklenir: OMS 10 istek/sn (resmi 1.000/sn'nin çok altında),
katalog 180/dk, ürün güncelleme 100/dk.

### 4.3 N11
| Veri türü | Bugün | Olacak |
|---|---|---|
| Yeni/değişen sipariş (son değişiklik) | 60 sn; watermark − 2 dk | 60 sn; watermark − 10 dk; 15 gün kırpmasına karşı pencere bölme testle korunur |
| Geçmiş kurtarma | 15 dk | 15 dk |
| Açık sipariş durumu | Yok (gerekmiyor) | Yok |
| Sipariş uzlaştırma kısa / orta / günlük | 15 dk / 1 sa / 24 sa; 1 / 3 / 90 gün | 1 sa / 6 sa / 24 sa; 1 / 3 / 90 gün |
| İadeler (yalnız talep tarihi) | Her 3 dk son 45 gün | **3 dk son 2 gün** (yeni talepler) + **30 dk son 45 gün** (durum değişiklikleri) |
| Sorular (liste dakikada 1) | 60 sn; istekler arası 75 sn | Taban 2 dk, en çok 10 dk |
| Stok uzlaştırma | 15 dk / 1 sa / 24 sa | Aynı |
| Referans verisi | 24 saat | 24 saat |

**Kota:** değişmez (sipariş 600/dk ≤ resmi 1000/dk, SOAP 60/dk, soru listesi 75 sn). N11'de webhook yok.

### 4.4 Pazarama
| Veri türü | Bugün | Olacak |
|---|---|---|
| Yeni sipariş (sipariş tarihi, saat-dakika) | 60 sn; her seferinde ~3 takvim günü | 60 sn; watermark − 10 dk (saat-dakika hassasiyetiyle) |
| Geçmiş kurtarma | 15 dk | 15 dk |
| Açık sipariş durumu | 3 dk; turda 5 sipariş, sipariş no ile tek tek | 3 dk; **statü filtresiyle toplu** (alındı, hazırlanıyor, kargoda, mağazada, teslimat noktasında); son 3 ay, 1 aylık 3 pencere. Statü tarihçesinden değişiklik zamanı okunur. Toplu okuma beklendiği gibi çalışmazsa sipariş no ile turda 25 |
| İadeler (talep tarihi, saat-dakika) | Her 3 dk son 45 gün | **3 dk watermark − 15 dk** (yeni talepler) + **30 dk son 45 gün** (statü değişiklikleri) |
| Sorular | 60 sn | Taban 2 dk, en çok 10 dk |
| Sipariş işlerinin zaman aşımı | 60 dk (listede yok) | 10 dk (diğer sipariş okumalarıyla aynı) |
| Referans verisi | 24 saat | 24 saat |

**Kota:** değişmez (sipariş 60/dk, diğer 30/dk, fiyat-stok 12,5 sn). Pazarama'da webhook yok; yoklama sürer.

Doğrulanacak: saat-dakikalı sorguda bitiş anının hariç tutulup tutulmadığı; statü filtresinin tek değer mi liste mi aldığı.

### 4.5 Shopify
| Veri türü | Bugün | Olacak (webhook yok) | Webhook sağlıklıyken |
|---|---|---|---|
| Yeni/değişen sipariş (`updated_at`) | 540 sn (9 dk) | **180 sn**; watermark − 10 dk; sayfa 100 | 15 dk |
| Geçmiş kurtarma | 45 dk; her seferinde son 3 ay | 60 dk artımlı (`updated_at`); son 3 ay tam okuma günde 1 | Aynı |
| Açık sipariş durumu | 9 dk; turda 5 sipariş | 30 dk; turda 25 sipariş | 60 dk |
| Sipariş uzlaştırma kısa / orta / günlük | 45 dk / 3 sa / 3 gün | Kısa ve orta kaldırılır; günlük tam okuma (geçmiş kurtarma) yeterli | Aynı |
| Fatura uzlaştırma | 15 dk; 20 sipariş | Aynı | Aynı |
| İadeler | Siparişle gelir; manuel tam okuma | Aynı | Aynı |

**Kota:** GraphQL `throttleStatus` okunur. İstenen sorgu maliyeti (`requestedQueryCost`) loglanır. 1.000 puan tavanını
aşan sorgu varsa iç içe sayfa boyutları düşürülür.

---

## 5. İlk aktarım (yeni bağlantı)

### 5.1 Pencereler
Kural: her tür platformun izin verdiği kadar, **en çok 3 ay**. Sınırı belgelenmemiş türler 3 ay okunur.
`PlatformHistoryLimits.MaxInitialWindow = 3 ay` tek sabittir.

| Platform | Sipariş | İade | Soru | Bugün kodda |
|---|---|---|---|---|
| Trendyol | **3 ay** (stream azamisi) | **3 ay** (belgesiz) | **3 ay** (belgesiz) | Sipariş 3 ay, iade 3 ay, soru 1 yıl |
| Hepsiburada | **1 ay** (platform sınırı) | **1 ay** (kullanıcı kararı) | **1 ay** (kullanıcı kararı) | Sipariş 1 ay, iade 30 gün, soru 1 yıl |
| N11 | **3 ay** (platform ~23 ay veriyor) | **3 ay** (belgesiz) | **3 ay** (belgesiz) | Sipariş 3 ay, iade 90 gün (ilk aktarımda değil), soru 1 yıl |
| Pazarama | **3 ay** (sınır yazmıyor) | **3 ay** (sınır yazmıyor) | **3 ay** (sınır yazmıyor) | Sipariş 3 ay, iade 90 gün (ilk aktarımda değil), soru 1 yıl |
| Shopify | **60 gün** (`read_orders`); `read_all_orders` varsa **3 ay** | Siparişle gelir | — | Tarih filtresi yok (erişilebilen tüm geçmiş) |

Belgesiz türlerde platform 3 aylık sorguyu reddederse (hata veya boş yanıt), o tür bugün çalışan değere düşer ve operasyon
kaydı açılır. Bu değerler: N11/Pazarama iadesi 90 gün.

### 5.2 Okuma biçimi
| Platform | Sipariş | İade | Soru | Tahmini süre |
|---|---|---|---|---|
| Trendyol | Stream, 14 günlük 7 pencere × tüm vitrinler (ilk aktarımda hepsi) | 3 ay, sayfa 200 | 14 günlük 7 pencere | ~10 dk |
| Hepsiburada | 24 saatlik 30 pencere + 1 aylık liste uçları | 1 ay, sayfa 100 | 1 ay | ~2 dk |
| N11 | 15 günlük 6 pencere | 3 ay, sayfa 20 | 3 ay (liste dakikada 1) | ~5 dk |
| Pazarama | 1 aylık 3 pencere | 3 ay | 3 ay | ~2 dk |
| Shopify | Tek sorgu, sayfa 250 | Siparişle | — | <1 dk |

### 5.3 Ortak kurallar
- Pencereler **yeniden eskiye** işlenir; son siparişler ilk dakikada görünür.
- Her pencere ayrı, kısa (≤30 sn) bir iştir. Biten pencere `SyncCursor`'a kontrol noktası yazar ve sonrakini **hemen**
  kuyruğa ekler (bugün Trendyol her pencere için 15 dk bekliyor). Deploy veya çökme sonrası kaldığı yerden devam eder.
- Bugünkü hata düzeltilir: Trendyol bağlantısında son 14 günde sipariş yoksa ilk aktarım her koşuda ilk pencereye dönüyor ve
  eski pencerelere geçemiyor.
- Arayüz: entegrasyon kartında "İlk aktarım: Siparişler %60 · İadeler tamam · Sorular tamam".
- İade ve sorular da ilk aktarımın parçası olur (bugün N11/Pazarama iadeleri ilk zamanlanmış koşuya kalıyor).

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
