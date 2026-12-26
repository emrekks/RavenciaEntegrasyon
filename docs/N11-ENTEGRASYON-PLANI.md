# N11 Entegrasyonu Planı

## 1. Amaç ve temel ilke

N11, panelde Trendyol ile aynı çalışma şekliyle yer alacak. Kullanıcı açısından ürün, fiyat/stok, sipariş, kargo, fatura, iade ve soru ekranları Trendyol'da nasıl çalışıyorsa N11'de de öyle çalışacak:

- Listeler yerel PostgreSQL'den okunur.
- Senkronizasyon iş kuyruğu ve zamanlayıcıyla yürür.
- Dış yazmalar bağlantı ayarı, yazma politikası ve yetenek (capability) kanıtı kapılarından geçer.
- Hatalar Türkçe ve aksiyon önerisiyle gösterilir.

Fark yalnızca adaptör katmanında olacak: her istek N11'in resmî sözleşmesine, limitlerine ve kurallarına göre yazılacak. N11'in izin vermediği işlemler panelde gizlenmeyecek. Ekranda "N11 bu işlemi API'den desteklemiyor" açıklamasıyla pasif gösterilecek.

Kaynaklar:

- [developer.n11.com](https://developer.n11.com/)
- N11'in gönderdiği "n11 RestAPI Entegrasyon Servisleri" dokümanı
- [changelog](https://developer.n11.com/documentation/changelog/)

## 2. Kullanıcı kararları (14 Ekim 2026)

| Konu | Karar |
|---|---|
| Test ortamı | N11'de sandbox yok. Canlı mağaza kullanılacak; dış yazma kapalı başlar. Stok, fiyat ve sipariş yazmaları kullanıcı onayıyla tek tek açılır. |
| Öncelik | Önce siparişler ve stok/fiyat. |
| Eşleştirme anahtarı | N11 `stockCode` = paneldeki varyant SKU'su. Tutmazsa barkod denenir. |
| Ürün çekme | Diğer platformlardaki modlarla aynı: tam taramayla içe aktarma ya da eşleştirmeyle sadece çekme. |
| Ürün açma | Diğer platformlardaki gibi panelden açılabilir. N11'in güncellemeye izin vermediği alanlar ekranda belirtilir. |

## 3. N11 API özeti

### 3.1 Kimlik doğrulama ve adresler

- Her istekte `appkey` ve `appsecret` başlıkları gönderilir. Anahtarlar N11 satıcı panelinde **Hesabım > API Hesapları** altından alınır.
- REST adresleri:
  - `https://api.n11.com/ms/...`: ürün işlemleri
  - `https://api.n11.com/cdn/...`: kategori
  - `https://api.n11.com/rest/...`: sipariş ve paket
- SOAP adresi `https://api.n11.com/ws/*.wsdl`: soru, iade, fatura linki, katalog arama, kargo firmaları, kısmi iptal.
- Kategori servisleri de 15 Ağustos 2025'ten beri anahtar istiyor.
- Webhook yok. Tüm akışlar sorgulama (polling) ile çalışır.
- Test ortamı (sandbox) yok.

### 3.2 Servisler

| Servis | Yöntem ve adres | Kural / limit |
|---|---|---|
| Kategori ağacı | `GET /cdn/categories` | Tüm ağaç tek istekte gelir. `subCategories: null` en alt (yaprak) kategoridir. Ürün yalnız yaprak kategoriye açılır. |
| Kategori özellikleri | `GET /cdn/category/{id}/attribute` | Alanlar: `isMandatory`, `isVariant`, `isSlicer`, `isCustomValue`, `attributeValues[]`. Değerler aynı yanıtta gelir. |
| Ürün listeleme | `GET /ms/product-query` | Sayfa başına en fazla 250. `stockCode` filtresi her istekte tek değer alır. Filtreler: `saleStatus`, `productStatus`, `categoryIds`, `brandName`. **Değişiklik tarihi filtresi yok.** |
| Ürün yükleme | `POST /ms/product/tasks/product-create` | En fazla 1000 SKU; asenkron, görev numarası döner. |
| Hızlı ürün yükleme | Aynı servis, `catalogId` veya `barcode` ile | `attributes` ve `images` boş dizi `[]` gönderilir. Kategori farklıysa ürün "Satıcı Onayı Bekliyor" durumuna düşer. |
| Katalog arama | SOAP `CatalogService` / `SearchCatalog` | En fazla 10 başlık, barkod veya katalog ID. Başlık en az 10 karakter. |
| Ürün güncelleme | `POST /ms/product/tasks/product-update` | Yalnız şu alanlar değişir: `status` (Active/Suspended), `preparingDay`, `shipmentTemplate`, `currencyType`, `productMainId` (`deleteProductMainId` ile), `maxPurchaseQuantity` (`deleteMaxPurchaseQuantity` ile), `description`. `vatRate` zorunlu gönderilir. **Başlık, görsel, özellik ve kategori değişmez.** |
| Ürün silme | `POST /ms/product/tasks/product-delete` | En fazla 1000 SKU; asenkron. |
| Fiyat/stok | `POST /ms/product/tasks/price-stock-update` | En fazla 1000 SKU; asenkron. Ayrıntılı kurallar 3.3'te. |
| Görev sonucu | `POST /ms/product/task-details/page-query` | Görev durumu `IN_QUEUE`, `PROCESSED` veya `REJECT`. SKU bazında `SUCCESS`/`FAIL` ve neden. |
| Sipariş/paket listeleme | `GET /rest/delivery/v1/shipmentPackages` | Ayrıntılı kurallar 3.3'te. |
| Sipariş onayı | `PUT /rest/order/v1/update` | Yalnız `status=Picking`, yalnız Created kalemler için. Birden çok satır gönderilebilir; hatalı satır diğerlerini durdurmaz. |
| Paket bölme | `POST /rest/delivery/v1/splitCombinePackage` | Yalnız Picking paketlerde. Ana paket UnPacked olur, yeni paketler Picking başlar ve her birine yeni kampanya kodu verilir. |
| Miktar bazlı bölme + kısmi iptal | `POST /rest/delivery/v1/splitPackageByQuantity` | Yalnız Picking. İptal nedenleri: 61 Stok Tükendi, 62 Kusurlu, 63 Hatalı Fiyat, 64 Mücbir Sebep, 65 Diğer. İptal yalnız bölme ile birlikte yapılabiliyor. |
| Kısmi iptal (eski servis) | SOAP `ClaimCancelService` / `ClaimCancelPartial` | "Onaylandı" ve "Geciken Kargolama" siparişler için. Yeni siparişler yalnız N11 panelindeki **Reddet** ile iptal edilir. |
| İşçilik bedeli | `PUT /rest/order/v1/labor-costs` | KDV oranı varsayılan 20. |
| Toplama talebi | `PUT /rest/delivery/v1/collectionRequest` | Yalnız lojistik firmaları (HLZ, CEVA, BL) ve Picking kalemler; paketin tüm kalemleri gönderilir. |
| Fatura linki | SOAP `SellerInvoiceService` / `SaveLinkSellerInvoice` | https bağlantılı pdf, png veya jpeg; en fazla 2048 karakter. Siparişte tek aktif link olur, yeni link eskisinin yerine geçer. Mikro ihracatta `invoiceNumber` ve `invoiceDateTime` zorunlu. |
| İadeler | SOAP `ReturnService` | |
| Sorular | SOAP `productService` | Listeleme dakikada 1 kez. Liste, detay ve cevap servisleri ayrı. |
| Kargo firmaları | SOAP `ShipmentCompanyService` | İade reddinde (kendi kargonla gönderim) kullanılır. |

### 3.3 Ayrıntılı kurallar

Fiyat/stok gönderimi:

- `listPrice` ve `salePrice` birlikte gönderilir.
- Ondalık ayracı nokta, ondalık hane sayısı tam 2.
- `listPrice` ≥ `salePrice` olmalı.
- Stok en fazla 999.999.
- Gönderilmeyen alan güncellenmez.

Sipariş/paket listeleme:

- Dakikada en fazla 1000 istek, sayfa başına en fazla 100 kayıt.
- Sorgu penceresi en fazla 15 gün. Kasım 2024 öncesi veri yok.
- `orderByField=true` ile son değişiklik tarihine göre sorgulanır.
- `status` filtresi her istekte tek değer alır.
- Tarihler milisaniye cinsinden ve GMT+3.
- Konuma özel teslimatta paket numarası (`id`) boş gelir.
- `deliveryAddressType` alanı teslimat noktası siparişlerini işaretler: KTN, EASYPOINT veya PUP.

### 3.4 Ürün yükleme doğrulama kuralları (N11 hata listesinden)

- Başlık 15–255 karakter.
- KDV oranı 0, 1, 10 veya 20.
- Görseller https, en fazla 10 MB, ilk görsel boş olamaz.
- `stockCode` mağazada benzersiz ve en fazla 255 karakter. Aynı istekte tekrarlanan stok kodu, barkod veya katalog ID olamaz.
- Zorunlu özellikler (`isMandatory`) dolu olmalı. Özellik serbest metin kabul etmiyorsa (`isCustomValue=false`) yalnız `valueId` gönderilir.
- Marka, "Marka" özelliği (id 1) olarak gönderilir ve null olamaz.
- `isSlicer` özelliği olan kategorilerde `productMainId` zorunlu.
- Kargo şablonu (`shipmentTemplate`) zorunlu ve satıcı panelindeki şablon adıyla aynı olmalı.
- Açıklama boş olamaz, kapanmamış HTML etiketi içeremez.
- Başlık ve açıklamada yasaklı kelime olamaz.

## 4. Trendyol akışı → N11 karşılığı

| Panel akışı | Trendyol'da | N11'de | Fark |
|---|---|---|---|
| Bağlantı testi | Hafif okuma | `product-query?size=1`. Yanıttaki `sellerId` ve `sellerNickname` mağaza kimliği olarak kaydedilir. | Yok |
| Yetenek keşfi | Okuma uçlarıyla kanıt | Okuma yetenekleri test çağrısıyla. Yazma yetenekleri kullanıcı onaylı ilk kontrollü yazmayla. | Sandbox olmadığı için kanıt canlıda toplanır. |
| Kategori, marka, özellik referansı | 4 ayrı kaynak | Kategori ağacı ve kategori bazlı özellikler (değerler aynı yanıtta). Ayrı marka listesi yok. | Marka, özellik eşlemesinde id 1 "Marka" olarak ele alınır. |
| Kategori/özellik/değer eşleme, şablonlar, öneriler | Var | Aynı ekranlar | Yok |
| Ürün çekme | Ürün listesi + katalog içe aktarma | `product-query` sayfa sayfa (250) | Değişiklik tarihi filtresi yok; her çekme tam tarama. |
| Ürün eşleştirme | Barkod | Önce `stockCode` = SKU, sonra barkod | Anahtar stok kodu. |
| Ürün açma | Toplu gönderim + sonuç sorgusu | `product-create` + görev sorgusu | Hızlı yükleme (katalog/barkod) seçeneği eklenir. |
| Onay takibi | Yayın durumu sorgusu | `product-query?stockCode=` ile `productStatus`/`saleStatus` | Yok |
| Ürün güncelleme | İçerik, varyant, teslimat | Yalnız açıklama, durum, hazırlık günü, kargo şablonu, KDV, model kodu, azami adet | Başlık, görsel ve özellik değişmez; ekranda uyarı. |
| Arşivleme | Arşiv | `status=Suspended`; geri açma `Active` | Silme ayrıca var (onaylı, geri alınamaz). |
| Fiyat/stok | Tek çağrı, barkod anahtarı | `price-stock-update`, `stockCode` anahtarı, sonuç görev sorgusuyla | 2 ondalık, nokta, liste ≥ satış kuralları |
| Stok uzlaştırma | Kısa/orta/günlük | Aynı zamanlayıcı, `product-query` tam taramasıyla | Değişiklik filtresi yok. |
| Sipariş çekme | Akış + kurtarma + durum | Paket listesi, `orderByField=true`, en fazla 15 günlük pencereler | Kasım 2024 öncesi yok. |
| Sipariş onayı (Picking) | Paket güncelleme | Satır bazında `Picking` | Yok |
| Faturalandı bildirimi | Var | Yok; fatura linki ayrı servisle gönderilir | — |
| Kargo takip numarası girişi | Var | Yok | N11'de kampanya koduyla anlaşmalı kargoya verilir. |
| Paket bölme | Var | Var (satır ve miktar bazlı) | Yalnız Picking'de. |
| Kalem iptali (tedarik edilemedi) | Var | Miktar bazlı bölmeyle birlikte veya `ClaimCancelPartial` | Yeni sipariş API'den reddedilemez. |
| Kargo firması değiştirme | Var | Yok | Pasif |
| Ortak etiket | ZPL servisi | Etiket servisi yok | Kendi etiket penceremiz kampanya kodu barkoduyla basar (N11'e teyit ettirilecek). |
| İşçilik bedeli | — | Var | Yeni aksiyon |
| Toplama talebi | — | Lojistik siparişlerde var | Yeni aksiyon, yalnız HLZ/CEVA/BL |
| Fatura linki | Var | `SaveLinkSellerInvoice` (SOAP) | Geri okuma servisi yok; sonuç gönderim yanıtından. |
| İadeler | Liste + onay/ret | Liste + onay/ret + **erteleme** | Erteleme yeni aksiyon. Talep doğrudan sipariş satırına bağlanmaz. |
| Sorular | Liste + cevap | Liste (dakikada 1) + detay + tek seferlik cevap | Yalnız ürün soruları. |
| Webhook | Var | Yok | Yalnız sorgulama |
| Test siparişi | Stage | Yok | Pasif |

## 5. Mimari

### 5.1 Adaptör (`src/MarketplaceHub.Infrastructure/Adapters/N11/`)

| Dosya | Görev |
|---|---|
| `N11Options.cs` | Adresler (`/ms`, `/cdn`, `/rest`, `/ws`), sayfa boyutları, toplu gönderim sınırları, görev sorgu aralıkları, hız sınırı kovaları |
| `N11AuthenticationHandler.cs` | Şifreli kimliği çözer, `appkey`/`appsecret` başlıklarını ekler (Trendyol/HB handler deseni) |
| `N11RateLimitHandler.cs` | Paylaşılan PostgreSQL token kovası (`n11:{kova}`), 429/5xx yeniden deneme |
| `N11HttpClient.cs` + kısmi sınıflar | Port uygulamaları: `N11Products.cs`, `N11Orders.cs`, `N11PackageActions.cs`, `N11PriceInventory.cs`, `N11Returns.cs`, `N11Questions.cs`, `N11Invoices.cs`, `N11References.cs`, `N11ShipmentTemplates.cs`, `N11Settlements.cs` |
| `N11Soap.cs` | HttpClient üzerinde küçük SOAP istemcisi (WCF yok): zarf oluşturma, XML kaçışı (`&` → `&amp;`), `result.status` ve hata okuma |
| `N11OrderMapper.cs`, `N11SaleStatus.cs` | N11 yanıtlarını `RemoteOrder`, `RemotePackage` ve satış durumuna çevirir |
| `N11ErrorAdvice.cs` | N11 hata metinlerini Türkçe aksiyon önerisine çevirir (örn. "Satıcı stok kodu kullanılmaktadır" → eşleştir veya kodu değiştir) |

### 5.2 Uygulanacak portlar

| Port | N11 uygulaması |
|---|---|
| `IConnectionPort` | Test ve yetenek keşfi |
| `IReferenceDataPort` | CATEGORIES, CATEGORY_ATTRIBUTES, ATTRIBUTE_VALUES. BRANDS desteklenmiyor. |
| `IProductPort` | List, ListCatalog, Create, güncelleme metotları, GetOperation (görev sorgusu), GetPublicationStatus, Archive |
| `IProductVisualLookupPort` | Barkod/stok koduyla tekil ürün okuma |
| `IInventoryPricePort` | `price-stock-update` |
| `IOrderPort` | Poll, Get, GetShipmentPackage, ExecutePackageAction. Etiket, kargo firması ve test siparişi metotları "desteklenmiyor" döner. |
| `IOrderPackageReadPort` | Paket bazlı tarama |
| `IReturnPort` | Poll, IssueReasons, Execute (APPROVE, REJECT, PENDING) |
| `IQuestionPort` | List, Get, Answer |
| `IInvoiceMarketplacePort` | Deliver (SOAP). QueryDelivery yerel kayıttan döner. |

### 5.3 Kayıt ve yönlendirme

Envantere göre platform kodu birçok yerde sabit yazılı. N11 için dokunulacak yerler:

- `MarketplaceContracts.cs`: `ActiveIntegrationScope` (`Contains`, `IsMarketplace`), N11 iş tipleri, `ForPlatform`, `ProcessorJobTypes`.
- `Infrastructure/DependencyInjection.cs`: ayarlar, adlandırılmış HttpClient ("N11"), handler'lar, istemci.
- `MarketplacePortRouter.cs`: N11 kolu. `MarketplaceWebhookVerifier.cs`: N11 için "desteklenmiyor".
- `MarketplaceConnectionService.cs`:
  - N11 yetenek listesi.
  - Oluşturma ve güncelleme doğrulaması.
  - Yeni kimlik tipi `APP_KEY_SECRET` ve kimlik yenileme.
- `CapabilityEvidencePolicy.cs`: izinli kanıt sunucusu `api.n11.com`.
- `JobPriorityPolicy.cs`, `MarketplaceSyncExecutionLock.cs` (çakışma listeleri), `Worker.cs` (kuyruklar).
- `ScheduledJobProducer.cs` ve `ScheduledOrderPollingCadencePolicy.cs`.
- `SynchronizationPolicies.cs`: `N11OrderHistoryPolicy`.
- `JobProcessing/MarketplaceJobProcessor.*.cs`:
  - Varsayılan yol Trendyol yoludur.
  - N11'in farkları ayrı politika sınıflarıyla ifade edilir (aşağıda). Mevcut `isHepsiburada` dallarının yanına dağınık `isN11` kontrolleri eklenmez.
- `InvoicingJobProcessor.cs`, `MarketplaceQuestionService.cs`, `ConnectionDataResetPolicy`.

### 5.4 N11'e özel kurallar

- Paket durumu eşlemesi (6.2) `N11OrderMapper.cs`'te, iade durumu (6.3) `N11Returns.cs`'te.
- `N11PriceInventoryRules`:
  - Fiyatlar 2 haneye yuvarlanır.
  - Liste fiyatı satıştan küçükse satış fiyatına eşitlenir ve uyarı verilir.
  - Stok 0–999.999 aralığına sınırlanır.
  - Gönderimler 1000'lik parçalara bölünür.
- Ürün yükleme doğrulaması (3.4) `N11ProductPublicationComposer.cs` ve `N11ProductUpdateComposer.cs`'te.
- Sipariş penceresi: 15 günlük pencere bölme ve en erken tarih 1 Kasım 2024 (`SynchronizationPolicies.cs` › `N11OrderHistoryPolicy`).

### 5.5 Bağlantı ayarları (`SettingsJson`)

`MarketplaceConnectionService.cs` › `N11ConnectionSettings`:

- `ExternalWritesEnabled`: varsayılan **kapalı**; `InvoiceCreationEnabled`: varsayılan kapalı.
- `N11ShipmentTemplate`: N11 panelindeki kargo şablon adı; `N11PreparingDay`: hazırlık günü.
- Entegratör adı ayar değil, adaptör seçeneğidir (`N11Options.cs` › `IntegratorName`, "Ravencia"); N11 her istekte aynı adı istiyor.

Kimlik bilgisi `{appKey, appSecret}` Data Protection ile şifrelenir. Maskeli ipucu `appKey`'in son 4 hanesidir.

### 5.6 Hız sınırı kovaları (başlangıç değerleri)

| Kova | Değer | Gerekçe |
|---|---|---|
| `n11:orders` | 600/dk | Belgelenen sınır 1000/dk; payla |
| `n11:products` | 120/dk | Belgelenmedi; temkinli |
| `n11:tasks` | 120/dk | Belgelenmedi |
| `n11:categories` | 30/dk | Belgelenmedi |
| `n11:soap` | 60/dk | Belgelenmedi |
| `n11:questions-list` | 1/dk | Belgelenen sınır |

Gerçek yanıt başlıkları ve 429 davranışı canlıda loglanıp değerler sonra ayarlanacak.

## 6. Veri eşlemeleri

### 6.1 Sipariş ve paket

| N11 alanı | Panel alanı |
|---|---|
| `orderNumber` | `ExternalOrderId` ve `OrderNumber` (13 haneye çıkabilir; metin olarak tutulur) |
| `id` (paket no) | `ExternalPackageId`. Konuma özel teslimatta boş gelir; yerine `cargoTrackingNumber` kullanılır ve işaret konur. |
| `cargoTrackingNumber` | Kargo kampanya kodu (etiket barkodu) |
| `cargoSenderNumber`, `cargoTrackingLink` | Takip numarası ve linki |
| `shipmentCompanyId`, `cargoProviderName` | Kargo firması |
| `lines[].orderLineId` | `ExternalLineId` |
| `stockCode` | `Sku` |
| `barcode` | `Barcode` |
| `productId` | Satır snapshot'ında saklanır (iade eşleştirmesi için) |
| `price` | `UnitPrice` |
| `vatRate` | KDV |
| `sellerDiscount + sellerCouponDiscount` | Satıcı indirimi |
| `mallDiscount` | N11 indirimi (bilgi amaçlı) |
| `sellerInvoiceAmount` toplamı | Faturalanacak net tutar |
| `commissionRate − sellerCampaignCommissionRate` | Gerçek komisyon oranı |
| `agreedDeliveryDate` | `ShipmentDueAt` (en geç kargolama) |
| `packageHistories` | Durum geçmişi. Baştaki boşluklar temizlenir (" Shipped"). |
| `billingAddress`, `shippingAddress` | Adres snapshot'ları. `tcId` boş olabilir. Teslimat noktası siparişinde müşteri bilgisi fatura adresinden okunur. |
| `micro`, `countryCode`, `hsCode`, `etgbNo` | Mikro ihracat işareti (yalnız gösterim; ihracat akışı kapsam dışı) |

### 6.2 Paket durumu

| N11 | Panel |
|---|---|
| Created | Yeni (`New`) |
| Picking | Hazırlanıyor (`Processing`) |
| Shipped | Kargoda |
| Delivered | Teslim edildi |
| Cancelled | İptal |
| UnSupplied | İptal (tedarik edilemedi) |
| UnPacked | Bölünmüş ana paket. İşlem dışı sayılır, yerini yeni paketler alır. Toplu durum hesabında iptal gibi davranır. |
| Bilinmeyen | Manuel inceleme |

### 6.3 İade durumu

| N11 | Panel |
|---|---|
| REQUESTED | Talep edildi, aksiyon bekliyor |
| PENDING, PENDED | Ertelendi, aksiyon bekliyor |
| APPROVED | Onaylandı |
| DENIED | Reddedildi |
| CANCELLED | İptal |
| MANUAL_REFUND | Tamamlandı |

### 6.4 Ürün durumu

| N11 | Panel |
|---|---|
| `Active` + `On_Sale` | Satışta |
| `Active` + `Out_Of_Stock` | Stok yok |
| `Active` + `Before_Sale` | Satış öncesi |
| `Sale_Closed` | Satış kapalı |
| `Suspended` | Pasif / arşiv |
| `InApproval`, `InCatalogApproval` | Onay bekliyor |
| `CatalogRejected`, `Prohibited` | Reddedildi. Neden N11 panelinde; ürün silinip düzeltilerek yeniden açılır. |
| `Unlisted` | Listelenmiyor |

### 6.5 Ürün çekme

- `n11ProductId` → dış ürün kimliği, `productMainId` → model kodu (varyant grubu), `groupId` → katalog grubu.
- `attributes[]` yalnız ad ve değer metni içerir (değer kimliği yok). Bu yüzden değer eşlemesi metinle yapılır.

## 7. İş tipleri ve zamanlama

Trendyol'daki genel iş adları korunur. Okuma senkronları `ForPlatform` ile N11'e özel adlara yönlenir (Hepsiburada deseni). Yazma işleri port üzerinden ortak işlerde çalışır.

| İş | Tür | Zamanlama |
|---|---|---|
| `N11_CONNECTION_TEST` | N11'e özel | Elle / bağlantı açılışında |
| `N11_REFERENCE_SYNC` | N11'e özel | Günde 1 (`REFERENCE_DATA`) |
| `PRODUCT_SYNC` | Ortak | Elle + stok uzlaştırma |
| `N11_ORDER_SYNC` | N11'e özel | 2 dk (`ORDERS`), son değişiklik imleci + 10 dk güvenlik penceresi |
| `N11_ORDER_RECOVERY_SYNC` | N11'e özel | 15 dk. Geriye 15 günlük pencerelerle; ilk kurulumda 3 ay (en erken Kasım 2024). |
| `ORDER_STATUS_SYNC` | Ortak | N11 için zamanlanmaz: `N11_ORDER_SYNC` son değişiklik tarihine göre okuduğu için durum değişiklikleri onunla gelir |
| `RETURN_SYNC` | Ortak | 10 dk (`RETURNS`); açık iade yokken seyrekleşir |
| `MARKETPLACE_QUESTION_SYNC` | Ortak | N11 için **2 dk** (liste sınırı 1/dk) |
| `PRICE_INVENTORY_SYNC`, `STOCK_PROJECTION_DISPATCH`, `STOCK_RECONCILIATION` | Ortak | Mevcut zamanlama |
| `PRODUCT_CREATE`, `_UPDATE`, `_ARCHIVE`, `_APPROVAL_RECONCILE` | Ortak | Mevcut |
| `SHIPMENT_ACTION`, `RETURN_ACTION`, `INVOICE_MARKETPLACE_DELIVERY` | Ortak | Kullanıcı aksiyonuyla |
| `ORDER_RECONCILIATION` (kısa/orta/günlük) | Ortak | Mevcut |

Görev (task) sorgusu Trendyol toplu gönderim takibi gibi çalışır:

- İlk sorgu 5 sn sonra, sonra artan aralıklarla.
- 30 dk içinde `PROCESSED` gelmezse "zaman aşımı, yeniden sorgulanacak" durumuna geçer.
- Sonuç SKU (`itemCode`) bazında satıra işlenir.

## 8. Güvenlik kapıları

1. Bağlantı açılışında `ExternalWritesEnabled=false`. Okuma yetenekleri test çağrısıyla kanıtlanır.
2. Her yazma yeteneği ayrı açılır ve hepsi kullanıcı onayıyla yapılır:
   - **Fiyat/stok:** önce tek SKU'ya N11'den okunan *aynı* fiyat ve stok gönderilir. Bu değişiklik yaratmayan bir yazmadır; görev sonucu `SUCCESS` gelince kanıt kaydedilir. Sonra küçük grup, sonra tümü.
   - **Sipariş onayı:** kullanıcının seçtiği ilk gerçek sipariş.
   - **Ürün açma:** kullanıcının seçtiği tek ürün.
3. Geri alınamaz işlemler (ürün silme, kısmi iptal, iade reddi) her seferinde onay penceresi ister.
4. Sunucuda yalnız salt-okunur kontrol yapılır. Canlı veritabanına ve konteynerlere yazma yapılmaz.
## 9. Geçerli sınırlar

- **Fatura linki geri okunamaz** (N11'e sorulup yanıtlandı, 23 Ekim 2026): `SellerInvoiceService` yalnız `SaveLinkSellerInvoice` içerir; diğer WSDL'lerde okuma işlemi yoktur. `shipmentPackages.invoiceLink`/`invoiceDate` yalnız e-ihracat (`micro=true`) siparişleri içindir (changelog 8 Haziran 2026); satıcı panelinden yüklenen fatura API'de görünmez. Panelde bu siparişler "Doğrulanamadı" sekmesinde durur, satıcı elle işaretler; gönderimden önce yalnız yerel kanıta (gözlenen fatura ya da elle "yüklendi") bakılır. Destek: sellerintegration@n11.com.
- **Sandbox yok:** her yazma canlıdadır; kontrollü açılış ve değişiklik yaratmayan ilk yazma bölüm 8'deki gibidir.
- **Ürün çekmede değişiklik tarihi filtresi yok:** büyük kataloglarda tam tarama uzun sürer; sayfa bazlı imleç ve devam ettirme gerekir.
- **İade ile sipariş arasındaki bağ dolaylıdır:** eşleşmeyen talepler sorun kaydına düşer ve elle bağlanır.
- **Dokümandaki yazım tutarsızlıkları** (iade onayında `claimReturnId`/`claimCancelId`, `orderByField`/`orderbyField`) gerçek WSDL ve canlı yanıtla doğrulanır.
- **Ürün güncellemesi sınırlıdır:** başlık, görsel ya da özellik değişikliği ürünü silip yeniden açmayı gerektirebilir; bu yorum ve satış geçmişini kaybettirebilir ve ekranda açıkça uyarılır.
