# Geçmiş Tablolarının Saklama Süreleri (VERITABANI-DAGITIM-13)

Sahip 16 Kasım 2026'da önerilen süreleri kabul etti; bunlar artık **koddaki varsayılanlar**
(`HistoryRetentionPolicy.DefaultDays`), sunucuda ayar gerekmez. Worker'ın saatlik saklama turu
(`JobRetentionService.Purge*Async`) varsayılanı olan tabloları kendiliğinden temizler:

| Tablo | Varsayılan |
|---|---|
| `catalog.product_change_entries` | 730 gün |
| `inventory.channel_price_history` | 730 gün (her teklifin son 50 sürümü her zaman kalır) |
| `ops.ai_usage_logs` | 365 gün |
| `ops.audit_logs` | hiç silinmez |
| `sales.order_status_history` | hiç silinmez |

## Telefon bildirimleri

Süreler koddadır, ayarı yoktur. Aynı saatlik tur siler (`WorkerUpkeepLoops.cs` › `JobRetentionSteps`).

| Tablo | Süre |
|---|---|
| `ops.push_devices` | Telefon **180 gün** görülmezse silinir (`PushDeviceStore.Retention`; uygulama her açılışta kaydını yeniler). Çıkış, oturumunun elle ya da yönetici tarafından kapatılması, Authenticator’ı kurmak, değiştirmek ya da kapatmak (diğer oturumların telefonları), 5. yanlış kod, parola değişikliği ve Pasife Al daha önce siler; kapanmış ya da kaydı silinmiş oturumdan kalan telefonu bildirim gönderen tur siler (15 sn'de bir, `PushDeviceStore.RemoveOfEndedSessionsAsync`). Süresi dolan oturum telefonu silmez (`docs/kilavuz/07-sistem-ayarlari.md` 7.1) |
| `ops.push_claims`, `ops.push_deliveries` | Bağlı oldukları bildirimle birlikte (bildirim merkezi, 7 gün); telefon silinince gönderimleri de gider |
| `ops.push_kind_preferences` | Süresiz; kullanıcı ayarı |

## Stok ve fiyat işleri

`integration.jobs`: aynı saatlik tur, bitmiş stok ve fiyat işlerini (`STOCK_PROJECTION_DISPATCH`, `PRICE_INVENTORY_SYNC`) **90 gün** sonra
siler (`Worker:JobRetention:GuardDays`, en az 30 gün). Silinenler, anahtarı bir daha gelmeyecek işlerdir (`JobRetentionService.VersionedGuardKeys`):

| İş anahtarı | İş |
|---|---|
| `stock-projection:…:v…` | Stok değişikliğinin gönderim hazırlığı |
| `price-change:…:p…` | Fiyat değişikliğinin gönderim hazırlığı |
| `stock-superseded:…:j…` | Geç gelen pazaryeri cevabının düzeltmesi |
| `price-inventory:…:revision:…` | Fiyat ve stok gönderimi |
| `stock-resend:…` | Stok ve Fiyatı Yeniden Gönder |
| `full-stock-reconcile:…:batch:…` | Stok ve Fiyat Kontrolü'nün gönderim partisi |

Üç durumda iş daha erken, **30 gün** sonra silinir (`Worker:JobRetention:FailedDays`): anahtarını aynı değerlerin yeni gönderimine bırakmış iş
(`price-inventory:…:retired:…`), hiç başlamadan iptal edilen iş ve pazaryerine gitmeden engellenen iş. Bu iki türde başka anahtarlı iş 90 günde
silinmez. Sorun sayaçlarının hâlâ saydığı hatalı iş, yaşına bakılmadan kalır.

## Sorun kayıtları

`ops.operational_issues`: aynı saatlik tur 30 gündür yeniden görülmeyen açık kaydı kapatır, kapanalı 30 gün geçen kaydı siler
(`OperationalIssueRetentionService.cs` › `OperationalIssueRetentionService`). E-Faturam'ın kendi kimliğini kullandığını söyleyen uyarı
(`INVOICE_PROVIDER_UUID_MISMATCH`) bunun dışındadır: yaşlandığı için kapanmaz ve silinmez. Panel "E-Faturam'da bulunamadı" yanıtına o
bağlantıda güvenmemesi gerektiğini bu kayıttan bilir; kayıt silinse aynı siparişe ikinci fatura kesilebilirdi.
"Gece Kontrolünde Kapanmayan Fark" (`RECONCILE_OPEN_DIFF`) yaşlandığı için kapanmaz; bağlantının tamamını okuyup farkın kapandığını gören kontrol (zamanlanan ya da elle başlatılan) kapatır.
"Fatura Düzeltme Gerekli" (`INVOICE_ADJUSTMENT_REQUIRED`) ve "İade Belgesi Gerekli" (`INVOICE_RETURN_DOCUMENT_REQUIRED`) yaşlandığı için
kapanmaz; iş bitip kapandıktan sonra ötekiler gibi silinir. Eşleşmeyen pazaryeri ürünü (`PRODUCT_MAPPING_UNMATCHED`), boş kalan Web Color
(`PRODUCT_WEBCOLOR_MAPPING_REQUIRED`, `PRODUCT_WEBCOLOR_VALUE_UNMAPPED`) ve stoktan düşülemeyen sipariş (`STOCK_ORDER_CONSUMPTION_BLOCKED`)
kayıtları da düzelene kadar açık kalır (sahip kararı, 25 Aralık 2026).

## Müşteri kişisel verisi: süresiz (sahip kararı, 6 Aralık 2026)

Müşteri adı, adresi ve telefonu süresiz saklanır (sahip kararı, 6 Aralık 2026: "Süre olmasın"). Sipariş, paket, iade ve
fatura kayıtlarındaki alıcı bilgileri için silme, anonimleştirme ya da maskeleme süresi yoktur; saklama turu bunlara
dokunmaz. 6 Aralık 2026 denetimindeki SEC-006 bu kararla kapandı. Salt okunur rol (READONLY) bu bilgileri API
yanıtlarında maskeli görür (SEC-009); bu yalnız yanıtı etkiler, veritabanındaki kayıt değişmez.

## Ayarlar › Veri sıfırlamaları ve denetim kaydı (SEC-002, 6 Aralık 2026)

- `ops.audit_logs` (denetim kaydı: kim, ne zaman, ne yaptı) **hiçbir sıfırlamada silinmez**, Paneli Tamamen Sıfırla
  dahil (`PanelFactoryResetInventory`: Keep). Yalnız yukarıdaki saklama ayarı (`MARKETPLACEHUB_RETENTION_AUDIT_LOG_DAYS`,
  varsayılan: hiç silinmez) silebilir.
- Her sıfırlama denetim kaydına iki satır yazar: istek anında `PANEL_RESET_REQUESTED` (kim, ne zaman, hangi türler) ve
  iş bitince `PANEL_FACTORY_RESET` / `PANEL_DATA_RESET` (seçilen türler, toplam ve tür başına silinen kayıt sayısı).
- **Loglar** türü yalnız hesap sahibine açıktır (yöneticiye 403 `OWNER_REQUIRED`); bütün türleri içerdiği için Paneli
  Tamamen Sıfırla da öyle. Loglar şunları siler: API istek kayıtları (`ops.api_idempotency_records`), yapay zekâ kullanım
  logu (`ops.ai_usage_logs`), ürün etkinlik logu / Ürün Hareketleri (`catalog.product_change_entries`), fiyat/stok gönderim
  logu (`integration.price_stock_send_log`) ve gelen webhook kayıtları (`integration.inbox_messages`).
- Hiçbir sıfırlama çalışma ayarlarına dokunmaz (sahip kuralı, 12 Kasım 2026): bağlantıların stok ve eşitleme
  kuralları, depo tanımları ve kontrol zamanlamaları listede "kalır" olarak durur.

## Ayar

Bir ayar varsayılanı her zaman geçersiz kılar: sahip `deploy/secrets/production.env`'e o tablonun satırını yazar ve yeniden
deploy eder (`gh workflow run deploy.yml --ref main`).

- Satır yok ya da boş (`..._DAYS=`): tablonun **varsayılanı** geçerli. (Compose tanımsız değişkeni boş metin olarak
  verir; bu yüzden boş değer "hiç silme" anlamına gelemez.)
- `0`: tablo **hiç silinmez**. "Hiç silme" demenin tek yolu budur.
- Pozitif tam sayı (`1000`): o kadar gün. Her tablonun bir **alt sınırı** var: daha kısa bir süre yazılırsa alt sınır
  uygulanır (fazla saklamak her zaman güvenlidir); üst sınır 10 yıl.
- Başka her değer (`730gün`, `2y`, `-5`): tablo hiç silinmez (varsayılana da dönmez) ve worker logunda hata yazar.

Örnek, fiyat geçmişini hiç silmemek için:

```
MARKETPLACEHUB_RETENTION_CHANNEL_PRICE_HISTORY_DAYS=0
```

## Tablolar ve gerekçeleri

Kural: muhasebecinin, vergi incelemesinin ya da bir pazaryeri/müşteri anlaşmazlığının isteyebileceği hiçbir kayıt
silinmez. Faturalar, sipariş satırları, hakediş ve finans hareketleri bu listede değil ve hiç silinmez.

| Tablo | Ne tutuyor | Varsayılan ve gerekçe | Ayar (`production.env`) | Alt sınır |
|---|---|---|---|---|
| `sales.order_status_history` | Siparişin her durum değişimi (oluştu, kargolandı, teslim, iade) ve zamanı | **Hiç silmeyin.** Teslim/iade zamanı anlaşmazlıkta ve iade süresi hesabında kanıt; sipariş aktarımı da geçmişi okuyor (toplama zamanı, elle durum). Açılsa bile okunan satırlar kalır (aşağıda "Nasıl çalışır"); bugün bu, tablonun tamamı demek. | `MARKETPLACEHUB_RETENTION_ORDER_STATUS_HISTORY_DAYS` | 1095 gün |
| `ops.audit_logs` | Kim ne zaman ne yaptı (giriş, iki adımlı doğrulama, rol, sıfırlama, soru bildirimi) | **Hiç silmeyin.** Güvenlik ve sorumluluk kaydı; satır sayısı çok düşük. Silinecekse en az 2 yıl. | `MARKETPLACEHUB_RETENTION_AUDIT_LOG_DAYS` | 730 gün |
| `catalog.product_change_entries` | Ürün Hareketleri: durum, panel fiyatı ve bilgi alanı değişimleri | **730 gün (2 yıl).** Panelde Ürün Hareketleri ekranı gösterir; iki yıldan eski bir alan değişikliği anlaşmazlıkta nadiren gerekir. | `MARKETPLACEHUB_RETENTION_PRODUCT_CHANGE_ENTRY_DAYS` | 365 gün |
| `inventory.channel_price_history` | Pazaryeri teklifinin her fiyat sürümü | **730 gün (2 yıl), her teklifin son 50 sürümü her zaman kalır.** Fiyat anlaşmazlığında (ör. yanlış fiyattan satış) satışın tarihindeki fiyat sipariş satırında zaten yazılı; bu tablo ek kanıt. | `MARKETPLACEHUB_RETENTION_CHANNEL_PRICE_HISTORY_DAYS` | 365 gün |
| `ops.ai_usage_logs` | Yapay zekâ çağrıları: özellik, model, token, maliyet | **365 gün.** Günlük harcama sınırı yalnız son 24 saati okur; masraf faturası Anthropic'ten ayrıca gelir. Maliyeti gider olarak belgelemek gerekirse ayarı 730 yapın. | `MARKETPLACEHUB_RETENTION_AI_USAGE_LOG_DAYS` | 90 gün |

## Nasıl çalışır

- Worker'ın saatlik saklama turu (`WorkerUpkeepLoops.cs` › `RunJobRetentionAsync`) süresi (varsayılan ya da ayar) olan her tabloda 2.000
  satırlık partilerle, turda en fazla 25 parti siler. Worker açılışında her tablo için
  `History retention: <tablo> keeps <gün> days` ya da `History retention: <tablo> is kept forever` logu yazar; silinen
  satırlar `History retention removed ...` logunda görünür (`/prod-logs logs worker --grep "History retention"`).
- Ayar adı: `Worker:HistoryRetention:<Tablo>Days` (`HistoryRetentionPolicy`); Compose bunu `compose.production.yaml`'da
  worker'a `production.env`'deki değişkenden verir.
- Değer tam sayı gün olmalı (`730`). Sayı olmayan ya da negatif bir değer (`730gün`, `2y`, `-5`) tabloyu hiç silmez ve
  worker logunda `History retention: ... is not a whole number of days` hatası yazar; worker durmaz.
- Fiyat geçmişinde süreden eski bir sürüm, teklifin ondan yeni en az 50 sürümü varsa silinir.
- Sipariş geçmişinde kodun okuduğu satırlar yaşı ne olursa olsun kalır: her siparişin en son satırı; `SHIPPED` ve
  `DELIVERED` satırları (raporlardaki ve sipariş listesindeki kargo/teslim zamanı); toplama isteği (`PICKING_REQUESTED`,
  sipariş aktarımı toplama zamanını buradan okur); elle Shopify durumları (`MANUAL_SHOPIFY_STATUS:`); ve olay kimliği
  (`SourceEventId`) dolu her satır (sipariş aktarımı aynı olayı ikinci kez yazmamak için bunlara bakar; silinen olay
  yeniden yazılırdı). Canlıda (16 Kasım 2026) **her satırın olay kimliği dolu**: tablo açılsa da pratikte hiçbir satır
  silinmez. Bu yüzden varsayılan "hiç silinmez"dir.
- Silinen satır yedeklerde kalır (yedek saklama planı: `docs/RUNBOOK-GERI-ALMA.md` bölüm 3).
- Kalıcı olarak silinen firmanın bütün satırları ve dosyaları süreye bakılmadan gider; yalnız adı (`iam.tenants`) ve denetim kaydı kalır (Admin Paneli, `docs/kilavuz/07-sistem-ayarlari.md`).
- Testler: `tests/MarketplaceHub.Application.Tests/HistoryRetentionPostgreSqlTests.cs` (sınırın iki yanı, son 50 fiyat,
  siparişin son satırı, varsayılanlar ve `0`).
