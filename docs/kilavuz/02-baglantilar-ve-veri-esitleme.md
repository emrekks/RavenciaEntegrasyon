[İşleyiş Kılavuzu](../ISLEYIS-KILAVUZU.md) › Bölüm 2

# 2. Pazaryeri Bağlantıları ve Veri Eşitleme

## 2.1 Bağlantı kurma
_Son doğrulama: 10 Aralık 2026._

**Yeni Bağlantı penceresi** (Entegrasyonlar › Ekle): platform kartı seçilir, alanlar platforma göre değişir
(`IntegrationPages.tsx` › `IntegrationsPage`; sunucu doğrulaması `MarketplaceConnectionService.cs` › `CreateAsync`).
Pencerede yalnız Shopify, Hepsiburada, N11, Pazarama ve PttAVM kimlik bilgisi sorulur; Trendyol ve E-Faturam kimlik
bilgisi bağlantı açıldıktan sonra **Mağaza ve Kimlik** sekmesinde girilir. Bağlantı oluşunca penceresi
kendiliğinden açılır: formda kimlik bilgisi alınmayan bağlantıda (Trendyol, E-Faturam) bu sekmede, ötekilerde Genel Bakış'ta.

| Platform | Ad alanı | Mağaza alanı | Kimlik bilgisi | Ortam |
|---|---|---|---|---|
| Trendyol | Bağlantı Adı | Mağaza Kimliği (Seller ID, yalnız rakam) | User-Agent kimliği sorulmaz: sunucu "SatıcıID - Ravencia" yazar, pencere salt okunur gösterir (`ConnectionCredentialWrites.cs` › `CreateAsync`, `TrendyolUserAgentPolicy.For`); API Key + API Secret açılıştan sonra Mağaza ve Kimlik sekmesinde | Canlı / Test Ortamı (Stage / SIT) |
| Hepsiburada | Mağaza Adı | Hepsiburada Mağaza ID | Servis Anahtarı. Entegratör Kullanıcı Adı her mağazada `ravencia_dev`tir ve değiştirilemez (`IntegratorIdentity.HepsiburadaUsername`) | Canlı / Test Ortamı (SIT) |
| N11 | Bağlantı Adı | N11 Mağaza Adı (test, anahtarın bu mağazaya ait olduğunu denetler) | App Key + App Secret | yalnız Canlı |
| Pazarama | Bağlantı Adı | Pazarama Mağaza Adı (API doğrulamaz, yalnız ayırt etmek için) | Client Id + Client Secret | yalnız Canlı |
| PttAVM | Bağlantı Adı | Mağaza ID (yalnız rakam) | API Kullanıcı Adı + API Şifresi | yalnız Canlı |
| Shopify | Bağlantı Adı | Shopify Mağaza Adresi (kısa ad ya da myshopify.com) | **Bağlantı Yolu**: Client ID + Client Secret (Dev Dashboard) ya da eski uygulamanın süresiz tokenı (`shpat_…`) | yalnız Canlı |
| Trendyol E-Faturam | Bağlantı Adı | Yerel Bağlantı Kapsamı (açılış penceresindeki ad; ayarlar penceresinde VKN / TCKN) | Hesap E-Postası + Hesap Parolası (açılıştan sonra Mağaza ve Kimlik sekmesinde) | Canlı / Test |

- Hepsiburada formu, satıcının kendi panelinde yapacağı adımları yazar: Hesabım › Bilgilerim › Entegrasyon › Entegratör
  Bilgileri › Entegratör Ekle ile `ravencia_dev` yetkilendirilir, Mağaza ID ve o entegratör için üretilen servis anahtarı girilir.
  Yetkinin işlemesi 2 saat kadar sürebilir; panel o süre boyunca kendisi yeniden dener (`ConnectionCredentialFields.tsx` › `HepsiburadaCredentialFields`).
- Shopify'da Client ID yolu, uygulama ile mağaza aynı Shopify organizasyonundayken çalışır; değilse test
  `SHOPIFY_SHOP_NOT_PERMITTED` ile bunu yazar. Panel 24 saatlik belirteci kendisi alır ve yeniler (`ShopifyAuthenticationHandler.cs`).
- **Kaydetmek yeter** (sahip kararı, 31 Aralık 2026): API bilgileri kaydedilince panel aynı istekte bağlantı testini yapar, geçerse mağazayı kendisi
  etkinleştirir ve ilk okumaları başlatır; Bağlantıyı Test Et ya da Aktifleştir'e basılmaz (`ConnectionOpeningService.cs` › `TestAndOpenAsync`,
  `CheckCreatedAsync`). Geçmezse bağlantı saklanır, açılmaz: ekran nedeni yazar, düzeltilecek kutuları kırmızı çerçeveyle işaretler
  (`ConnectionOpeningContracts.cs` › `ConnectionCheckFields`) ve yeniden kaydetmek yeniden dener. Mağaza numarasıyla giriş yapılan
  pazaryerinde ret hem mağaza kutusunu hem anahtarları işaretler, çünkü pazaryeri hangisinin yanlış olduğunu söylemez. Trendyol ve E-Faturam'da anahtarlar ikinci
  adımda girildiği için test o kayıtla yapılır.
- **Yarım kalan açılışı panel sürdürür**: kimlik reddinde (Hepsiburada henüz işlenmemiş yetkiye de aynı cevabı verir) 1, 2, 4, 8 ve 16 saat arayla, anahtarın
  kaydedildiği andan sonraki 24 saat boyunca; ağ, sunucu ya da istek sınırı hatasında 15 dakikada bir yeniden dener
  (`TrendyolAndConnectionPolicies.cs` › `ConnectionRetestPolicy`). Geçen test mağazayı açar ve zilde "… bağlandı" yazar (`ConnectionOpeningService.cs` › `AdvanceAsync`; worker'da
  30 saniyede bir, `SchedulerLeaderLoops.cs` › `RunConnectionOpeningsAsync`). Sahibinin pasife aldığı ya da gizlediği mağaza kendiliğinden açılmaz.
- **Yeni mağazada yazmalar açık gelir** (sahip kararı, 31 Aralık 2026; yalnız o günden sonra bağlanan canlı pazaryeri mağazasında): açılışta **Dış Yazma Ana
  Anahtarı**, kargo ve iade yazmaları açılır, otomatik fiyat ve stok gönderimi ilk okumayı bekler (2.5). Fatura oluşturma **kapalı** başlar; test ortamı ve
  E-Faturam'da dış yazma da kapalı başlar (`NewStoreWrites.cs` › `OpenAsync`). Önceden bağlı mağazaların ayarları değişmez (`ConnectedAt` boştur). Başlığın yanındaki
  işaret bunu ve aynı mağazaya yazan eski programın kapatılması gerektiğini yazar (`connection-credential-help.ts` › `connectionOrderHelp`).
- Kimlik bilgileri bağlantıya bağlı şifrelemeyle saklanır, bir daha gösterilmez (`MarketplaceConnectionService.cs` › `BoundSecret.ProtectForConnection`).
  Kartta "Kimlik Bilgileri: Şifreli kayıtlı / Bekleniyor" yazar (`IntegrationPages.tsx` › `credentialLabel`).
- **Kimlik yenilenince eski anahtar hemen silinir** (sahip, 12 Kas 2026: eski anahtarı hiçbir şey okumaz). Eskiden
  kalmış "iptal edilmiş" anahtarları saatlik temizlik siler (`MarketplaceConnectionService.cs` › `RotateCredentialAsync`;
  `ConnectionLeftovers.cs` › `RemoveRevokedCredentialsAsync`).
- Aynı platform + ortam + mağaza kimliği ikinci kez açılamaz (`CONNECTION_ALREADY_EXISTS`,
  `MarketplaceConnectionService.cs` › `CreateAsync`).
- Ortam ve mağaza bağlantı eklenirken belirlenir, **sonradan değiştirilemez**; başka mağaza ya da ortam = yeni bağlantı
  (`MarketplaceConnectionService.cs` › `ScopeImmutable`). Tek istisna yanlış yazılmış mağaza numarasıdır: testi hiç geçmemiş yeni mağazada Mağaza ve Kimlik'te
  düzeltilir, kaydedince yeniden denenir (`ConnectionView.StoreIdEditable`).
- Test ortamı yalnız Trendyol, Hepsiburada ve E-Faturam'da var; N11, Pazarama, PttAVM'nin test ortamı yok, Shopify'da
  kurulmuyor (`MarketplaceConnectionService.cs` › `CreateAsync`). Test bağlantısı en sık 10 dakikada bir okunur
  (`ScheduledOrderPollingCadencePolicy.cs` › `StageMinimumIntervalSeconds`).
- **Dış yazma kapalıyken pazaryerine ve fatura sağlayıcısına hiçbir çağrı gitmez; test ortamları da buna uyar, istisna yok**
  (sahip kararı, 10 Aralık 2026). Hepsiburada (SIT), Trendyol test bağlantısı ve E-Faturam test hesabında elle fiyat/stok
  yükleme, kargo ve paket işlemleri, iade kararı, ürün gönderimi, soru cevabı, test siparişi, etiket yazma testi ve test
  faturası canlı bağlantıdaki aynı kapılardan geçer: sunucudaki genel dış yazma anahtarı ile bağlantının **Dış Yazma Ana
  Anahtarı** açık olmalıdır, ilgili politika satırı da (Kargo / İade Yazma) kapalı olmamalıdır. Sertifikasyon veya test için o
  bağlantıda anahtar bilerek açılır; anahtarlar kapalıyken bu işlemler `EXTERNAL_WRITES_DISABLED` ile reddedilir ve karşı tarafa
  çağrı gitmez (`IntegrationRuntimePolicy.cs` › `AllowsManualWrite`). Anahtarlar açıkken test ortamına özgü davranış değişmez
  (test adresleri, ithal edilmiş tekliflerden fiyat-stok yükleme, test siparişi, sertifikasyon akışı).
- **Trendyol ve Shopify webhook kaydı da dış yazmaya bağlıdır** (Trendyol için sahip kararı, 11 Aralık 2026; Shopify'da genel
  dış yazma kuralı): dış yazma kapalıyken webhook kaydı açılmaz, değiştirilmez, kaldırılmaz. Webhook'u Aç / Kapat, Pasife Al ve
  aktifleştirmedeki kapatma ve yeniden açma, saatlik bakımın yeniden etkinleştirmesi (Shopify'da eksik aboneliği yeniden kurması) ve eski kayıt temizliği pazaryerine ancak
  iki anahtar da açıkken gider. Kapalıyken düğmeler `EXTERNAL_WRITES_DISABLED` ile reddedilir ("dış yazma kapalı olduğu için
  webhook Trendyol'da / Shopify'da açılmadı / kapatılmadı"; metin kapalı olanın sunucu anahtarı mı bağlantı anahtarı mı olduğunu
  söyler, sunucununki Entegrasyonlar'dan açılamaz); otomatik yollar çağrı yapmaz, bağlantıya nedenini yazan bir not bırakır ve
  anahtar açılınca saatte bir yeniden dener; not, webhook açılınca ya da pazaryerinde
  açık görülünce, Trendyol'da kayıt hiç bulunmayınca, webhook kapatılınca, bağlantı pasife alınınca ya da silinince kapanır. Anahtar
  açıkken pazaryeri açmayı kabul etmezse not pazaryerinin nedenini, denetimin kendisi hatayla yarıda kalırsa bunu yazar. **Görüldü**
  denilen webhook notu aynı neden sürdükçe görülmüş kalır (yalnız sayısı değişen metin aynı nedendir); neden değişince ya da kapanan
  not yeniden açılınca Açık'a döner (`WebhookPendingNotes.cs` › `NoteAsync`; `SeenMarks.cs` › `NoteMarkOutlived`). Yalnız anahtarlara bakılır, bağlantının durumuna değil. Tek istisna
  **Bağlantıyı Sil**: silinen bağlantının webhook'u anahtar kapalıyken de pazaryerinden kaldırılır, yoksa pazaryeri sahipsiz
  adrese bildirim göndermeye devam eder. Bildirim almak ve pazaryerindeki listeyi okumak yazma sayılmaz
  (`InstantNotificationService.cs` › `WebhookWritesClosed`, `RemoveForDeletedConnectionAsync`).

**Bağlantı durumları** (iç ad → ekranda):

| İç durum | Kartta | Anlamı ve geçiş |
|---|---|---|
| `DRAFT` | **API Bilgisi Bekleniyor** / **Deneniyor** / **Henüz Açılmadı** (kendiliğinden açılacak mağaza: anahtar yok / test sürüyor / test geçmedi), diğerlerinde **Test Edilmedi** | Yeni oluşturuldu ya da kimlik değişti (`MarketplaceConnectionService.cs` › `CreateAsync`, `RotateCredentialAsync`; adlar `connection-opening.ts` › `connectionStateLabel`). Okuma yapmaz. |
| `VERIFIED` | **Açılıyor** (kendiliğinden açılacak mağaza) / **Bağlı, Aktifleştirilmedi** | Bağlantı testi geçti. Okur, ama canlı ortamda pazaryerine yazmaz. Kendiliğinden açılacak mağaza en geç birkaç dakikada etkinleşir; diğerinde canlı ortamda menüde **Bağlantıyı Aktifleştir** çıkar (`IntegrationPages.tsx` › `ReferenceConnectionCard`). |
| `ACTIVE` | **Bağlı ve Aktif** | Etkinleştirildi. Şart: başarılı test **ve** pasife alındıktan sonra yeni bir test (`MarketplaceConnectionService.cs` › `SetActiveAsync`); **Bağlantıyı Aktifleştir** eksik testi kendisi yapar, geçmezse pazaryerinin cevabını yazar (`ConnectionOpeningService.cs` › `ActivateAsync`). |
| `DISABLED` | **Pasif** | **Bağlantıyı Pasife Al** (`MarketplaceConnectionService.cs` › `SetActiveAsync`). Okuma ve yazma durur; kimlik ve mağaza bilgisi kartta "Gizli" görünür. **Webhook da pasife alınır** (sahip, 13 Kas): Trendyol'da resmi Pasife Alma servisiyle (aynı kayıt ve adres kalır, aktifleşince Aktife Alma ile açılır; reddedilirse ya da kayıt yoksa yeni kayıt yapılır; kota, ağ ya da sunucu hatasında aynı kayıt saatte bir yeniden açılmaya çalışılır, eski pasif kayıt Trendyol'da silinmeden panelde kapatılmaz), Shopify'da pasif durum olmadığı için abonelikler silinir ve aktifleşince yeniden kurulur; panel aradaki siparişleri okur. Shopify 8 ardışık hatada aboneliği sildiği için aktifleştirmede ve saatlik bakımda Shopify listesi kontrol edilir, kayıt yoksa dış yazma açıkken yeniden kurulur. Bağlantıyı Sil webhook'u siler; Hepsiburada webhook'u elle tanımlı olduğu için kapatılmaz (sahip kararı, 13 Kas; 2.6). |
| `HIDDEN` | Veriler Gizli | Ayarlar'daki veri görünürlüğü; doğrudan etkinleştirilemez (`MarketplaceConnectionService.cs` › `SetActiveAsync`). |
| `DELETED` | listede yok | **Bağlantıyı Sil** sonrası; ayarları ve satırı hemen ardından kaldırılır (2.7). |

Bağlantı penceresinin başlığı da aynı adları kullanır: kapatılmış bağlantı **Pasif**, hiç test edilmemiş ya da kimliği
değişmiş bağlantı **Test Edilmedi** (`integration-helpers.ts` › `connectionStatusLabel`); diğer durumlar ortak etiketlerden gelir.

**Etkinleştirince ne olur.** Pasif ya da taslak bağlantı etkinleşince bekleyen zamanlanmış işler iptal edilir ve **ilk
çekim planı** kuyruğa girer (`MarketplaceConnectionService.cs` › `SetActiveAsync`, `QueueActivationBootstrapAsync`). Menüdeki **Verileri Çek** aynı planı elle
başlatır (`IntegrationPages.tsx` › `ReferenceConnectionCard`). Plan (`MarketplaceConnectionService.cs` › `CreateInitialDataSyncPlan`):

1. Sipariş geçmişi tam okuma (`*_ORDER_RECOVERY_SYNC`).
2. İade tam okuma (`RETURN_SYNC`).
3. Referans listeleri: kategori ağacı (her platform; Shopify'da mağazanın ürün tipleri), Trendyol ve Pazarama'da marka
   listesi; eşlenmiş kategorilerin özellik/değer listeleri ardından.
4. **Ürün çekimi bu planda asla yok** (`MarketplaceConnectionService.cs` › `CreateInitialDataSyncPlan`): ürünler Ürünler › **Platformdan Ürün
   Aktar** ile, kendi seçenekleriyle gelir (3.11).

**Kim neyi bekler** (`FirstReads.cs`). Mağazanın yeni sipariş, durum, stok ve ürün çekimi işleri yalnız ilk sipariş okumasını bekler; iade
okumaları ilk iade okumasını da; Trendyol ve Pazarama'nın ürün çekimi kategori ve marka listelerini de; öteki pazaryerlerinin ürün çekimi (Shopify hariç)
kategori listesini yalnız o sırada okunuyorsa. Bekleyen iş 30 saniyede bir yeniden bakar
(`INITIAL_SYNC_PENDING`) ve kendiliğinden başlar; çekim penceresinde "Sırada, mağazanın ilk okuması bitince başlayacak" yazar
(`ProductImportRuns.tsx`). Kurulumun kendi çalışma alanı dışında ilk sipariş, iade ve soru okuması uzun iş sayılmaz, kendi türünün şeridinde
çalışır (`PriorityOf`); listeler İlk Çekim şeridinde kalır ve paketin iş sınırından yer almaz (`TenantJobShare.cs`).

Plana ek olarak etkinleştirmede yalnız okuma yapan iki iş daha kuyruğa girer: müşteri soruları ve finans okuması (ikisi de
Trendyol, Hepsiburada, N11 ve Pazarama'da; finans yalnız canlı mağazada) (`MarketplaceConnectionService.cs` › `ActivationReads`).
Önceki etkinleştirmenin hâlâ bekleyen okumaları iptal edilir, yenileri aynı işi yapar (`ActivationBootstrap.cs` › `CancelSupersededAsync`).

Kurulumun kendi çalışma alanı dışında iki kural daha vardır (`ActivationBootstrap.cs`): yalnız test edilmiş mağaza (`VERIFIED`) ilk kez
etkinleştirilince de plan kuyruğa girer, Verileri Çek daha önce basılmadıysa (`IsFirstOpeningAsync`; 31 Aralık 2026'dan sonra bağlanan mağazada kurulumun kendi alanında da böyledir); bir mağaza saatte en çok 3 kez baştan okunur,
dördüncü etkinleştirme 409 `READ_TOO_SOON` ile ne kadar bekleneceğini yazar ve mağaza pasif kalır (`WaitAsync`). Kapanan çalışma alanının yeniden açılması
beklemez.

İlk okuma derinliği: Hepsiburada **1 ay**, diğerleri **3 ay** (`ScheduleCadencePolicies.cs` › `PlatformHistoryLimits`); Hepsiburada iadeleri
30 gün (`SynchronizationPolicies.cs` › `HepsiburadaReturnHistoryPolicy`); Shopify iadeleri 180 gün (`.claude/skills/marketplace-docs/shopify.md` › "Windows and paging").

**Bağlantı testi ne okur** (hiçbir şey yazmaz):

- Hepsiburada: en çok bir sipariş kaydı. Kullanıcı adı reddedilirse Mağaza ID'yi kullanıcı adı olarak dener ve çalışanı
  saklar (`.claude/skills/marketplace-docs/hepsiburada.md` › "Connection").
- N11: ürün ve sipariş listesinden birer kayıt; anahtarın mağazaya ait olduğunu denetler.
- Pazarama: ürün, sipariş ve marka listesinden birer kayıt.
- PttAVM: mağaza bilgisi, ana kategori listesi, son iki günün siparişleri, stok listesinin ilk sayfası.
- Shopify: mağaza, izinler (`read_products`, `read_inventory`, `read_orders`, `read_customers`, `read_locations`; yazma için
  `write_products`, `write_inventory`, fatura linki için `write_orders`; 60 günden eskisi için `read_all_orders`), para birimi, depolar
  (`IntegrationPages.tsx` › `connectionTestHelp`). Test, Client ID ile açılmış bağlantıda önce yeni token ister; testten eski token
  hiçbir işte kullanılmaz (`ShopifyTokenCache.cs`), yani Shopify'da açılan izin testten sonra her yerde geçerlidir.
- Kimlik reddinden sonra otomatik yeniden test: 15 dk → 1 sa → 6 sa aralıklarla (`TrendyolAndConnectionPolicies.cs` › `ConnectionAutoRecoveryPolicy`).
  E-Faturam bağlantısı da aynı kuralla yeniden test edilir (`ScheduledJobProducer.cs` › `RetestFailedOperationalConnectionsAsync`,
  `RetestTransientDraftsAsync`): test oturum açar, sonra var olmayan bir faturanın durumunu okur (`TrendyolEFaturamHttpClient.cs` ›
  `TestConnectionAsync`); hiçbir şey yazmaz, fatura kesilmez ya da gönderilmez. Kendiliğinden yapılan test kullanımdaki
  E-Faturam bağlantısını devre dışı bırakmaz, yalnız hatayı yazar (`InvoicingJobProcessor.cs` › `TestConnection`). Taslak bağlantı için
  sıraya giren test, sırası geldiğinde bağlantı artık taslak değilse (ör. elle test edilip Aktif olduysa) test yapmadan biter; pazaryerlerinde de
  E-Faturam'da da böyledir (`MarketplaceJobProcessor.cs` › `ProcessAsync`, `InvoicingJobProcessor.cs` › `StillNeedsOwnTest`).

**Bağlantıyı Test Et nasıl çalışır** (9 Aralık 2026, ARC-007): düğme `POST /connections/{id}/test-jobs` çağırır. İstek testi bir iş olarak
(`*_CONNECTION_TEST`, tetikleyici **Kullanıcı**) açar ve işi baştan kendisine kiralı yazar (`JobLeaseService.cs` › `AddLeased`), o anda
çalıştırır ve işi testin sonucuyla kapatır (`ConnectionTestInlineRunner.cs` › `RunAsync`). Cevap eskisi gibi testin kendi sonucudur; fark, testin
artık **İşlem Takibi**'nde görünmesidir (Bağlantı Testi). Kurallar:

- **Tek deneme:** bir istek pazaryerine bir test yapar. Başarısız, reddedilmiş ya da zaman aşımına uğramış test iş listesinde başarısız bir iş olarak
  görünür; arkasından kendiliğinden ikinci bir deneme çalışmaz (kendiliğinden yeniden test yalnız yukarıdaki 15 dk / 1 sa / 6 sa merdiveniyle gelir).
  Worker'ın okuma amaçlı ikinci çağrısı yalnız istek testi bitiremezse olur: sunucu kapanır, süre sınırı dolar ya da işlemci beklenmedik bir istisna atarsa.
- **Aynı bağlantıda iki test:** art arda iki tık iki ayrı testtir (her istek kendi işini açar). Biri sürerken gelen ikinci istek "Bu bağlantıda aynı
  türde başka bir işlem sürüyor; test çalıştırılmadı" cevabını alır (ekranda **Bağlantı Testi Yapılmadı** uyarısı, "erişilemedi" denmez), pazaryerine hiçbir çağrı yapmaz ve açılan iş iptal edilmiş olarak kapanır; sonradan çalışmaz.
- **Worker ile çift çalışma yok:** iş hiçbir an sırada çalıştırılabilir durmaz (satır baştan istek tarafından kiralıdır; sıraya düşen iş Worker'ı hemen
  uyandırır, o yüzden böyle açılmaz). Worker testi kapıp sonucu ekrandan saklayamaz. Kimlik reddinden doğan 5 dakikalık kota beklemesi
  kullanıcının tıkını engellemez ve bu testler böyle bir bekleme bırakmaz.
- **Sunucu testin ortasında kapanırsa:** test yalnız okur ve sonucunu bağlantıya yazar, yani tekrar çalışması zararsızdır. Kiralama 2 dakikada
  dolar, Worker işi geri alıp bir kez daha çalıştırır (en çok 2 deneme). İstek süre sınırına takılırsa (503 `INLINE_BUDGET_EXHAUSTED`) iş sıraya geri alınır, sonucu İşlem Takibi'nde görülür.
- **Mağaza dizini** (`StoreClaims.cs`, tablo `integration.store_claims`): testi geçen canlı mağaza kurulumun dizinine, onu bağlayan çalışma alanının adına yazılır;
  mağaza adı ya da anahtar değil, anahtarlı özeti saklanır. Trendyol, Hepsiburada, Shopify ve PTT AVM mağaza kimliğiyle, n11 App Key'iyle ve satıcı numarasıyla
  (numara ilk üründen sonra gelir), Pazarama Client Id'siyle, E-Faturam hesap e-postasıyla tanınır. Stage mağazaları yazılmaz; bir çalışma alanı kendi mağazasını iki kez
  bağlayabilir. Testi dizinden önce geçmiş bağlantıları saatlik temizlik ekler, silinen bağlantı mağazayı hemen bırakır. Mağaza onu ilk bağlayan çalışma alanınındır; mağaza numarası bilinen bağlantıda anahtarını yenilemesi ya da ikinci bir
  bağlantı açması sırasını değiştirmez. Numarasız tanınanlarda (Pazarama Client Id, E-Faturam e-postası, numarası henüz gelmemiş n11) yeni kimlik yeni kayıttır. Aynı mağaza ikinci bir çalışma alanında bağlanırsa test ve İşleme Al
  `CONNECTION_USED_ELSEWHERE` ile biter (sunucu ayarı `shadow` yapılırsa yalnız günlüğe yazılır); açık kalmış olanı saatlik temizlik pasife alır, zilde o firmaya ve kurulumun yöneticisine yazar, açık olmayanın kaydını siler. Birden çok çalışma alanı varken numarası bilinmeyen n11 mağazası günde bir kendiliğinden test edilir (`docs/CI-CD-DEPLOY.md`, "Mağaza dizini").
- **Sorun kaydı açmaz (sahip kararı, 9 Aralık):** elle başlatılan testin başarısızlığı yalnız ekranda (cevapta) ve bağlantının son test durumunda
  görünür; iş İşlem Takibi'nde durur ama Entegrasyon Durumu'nun Sorun sütununa, Sorun Kayıtları'na ve zile **düşmez** (`OpenJobFailures.cs` › `Open`:
  tetikleyicisi Kullanıcı olan `*_CONNECTION_TEST` dışarıda tutulur). Worker'ın otomatik yeniden testleri bugünkü gibi sayılır.
- **Kimlik bilgisi kaydı da aynı testi bir iş olarak çalıştırır** (`ConnectionCredentialSave.cs` › `SaveAsync`): yeni anahtarlar bir işlemde saklanıp aynı işlemde test edilir (eskisi gibi:
  geçerse kalır; çalışan bağlantıda reddedilirse ya da doğrulanamazsa tümü geri alınır; bağlantıda başka bir işlem sürdüğü için test yapılamadıysa cevap pazaryerine sorulmadığını ve neyin kaydedilip kaydedilmediğini söyler), testin işi ise kimlik işleminin **dışında**, kendi bağlantısıyla yazılır; böylece geri alma işin kaydını silmez ve
  İşlem Takibi'nde görünür. İşin yükü boştur (`{}`), anahtar, parola ya da token hiçbir iş satırına, olaya ya da denetim kaydına girmez. Sunucu kayıt sırasında ölürse işlenmemiş anahtarlar işlemle birlikte
  gider; kira dolunca Worker işi alıp **kayıtlı** (eski) anahtarlarla testi bir kez daha çalıştırır (okuma, zararsız).
  - **Anahtar maskeleme:** pazaryerinin ret cevabı kendisine gönderilen anahtarı alıntılayabilir. İşin ve deneme kaydının hata metninde (kuyruktaki kopya) formda yazılan ve kayıtlı anahtarların değerleri (4 karakterden kısa olanlar hariç)
    `***` ile değişir; kullanıcıya dönen cevap metni eskisi gibi pazaryerinin yazdığıdır (`InlineRunSecrets.cs`, `InlineJobRunner.cs` › `RunAsync`). Aynı isteğin tekrarı için 24 saat saklanan cevap da maskelidir (Fatura Kes'in hata taşıyan sonuçları dahil); kayıtlı kimlik okunamazsa cevabın metni saklanmaz, yalnız durum kodu kalır (`JobErrorMask.cs` › `MaskedAnswerAsync`). Aynı maskeleme Bağlantıyı Test Et ve İşleme Al'ın işleri için de geçerlidir (kayıtlı anahtarlarla).
    **Worker'ın kendi koştuğu işler de maskelenir** (zamanlanmış okumalar, otomatik yeniden testler, gönderimler): bir işin her tamamlanışı tek bir yoldan geçer (`JobLeaseService.cs` › `MaskedAsync`, `JobErrorMask.cs` › `MaskedAsync`)
    ve hata metni, iş satırına, deneme kaydına ve onlardan türeyen uyarılara yazılmadan önce bağlantının kayıtlı anahtarlarından arındırılır. Kayıtlı kimlik yalnız hata metni ve bağlantı varsa okunur (sağlıklı bir kuyruk bu yüzden bedelsizdir);
    çözülmüş anahtar önbelleğe alınmaz, yalnız o çağrı boyunca yaşar. Bağlantısı olmayan iş ya da kayıtlı kimliği hiç olmayan bağlantı için maskelenecek bir şey yoktur, metin olduğu gibi yazılır.
  - **Maskelenen biçimler:** her anahtar yazıldığı gibi, kayıt işleminin normalize ettiği haliyle (Rotate'in kendi işlevleri: `N11CredentialFormat.Normalize`, `PttAvmPasswordValue`, kırpma), `Uri.EscapeDataString`,
    Base64, JSON-kaçışlı biçimde ve adaptörlerin Basic başlığını kurduğu çiftte (Base64 "ilk:ikinci"; Hepsiburada için mağaza kimliğiyle de) maskelenir; çözme ya da desen eşleştirme yoktur (`InlineRunSecrets.cs`).
    **Kayıtlı kimlik okunamazsa** (sorgu düşer ya da şifresi çözülemez) anahtarlar bilinmez; bu yüzden hata metni maskelenerek değil, hiç yazılmadan saklanır: yerine sabit bir cümle konur
    (`JobErrorMask.cs` › `Hidden`: "Hata metni gizlendi: kayıtlı kimlik okunamadığı için pazaryeri yanıtı saklanmadı."), hata kodu yerinde kalır ve bağlantı kimliği ile istisna TÜRÜ içeren,
    bağlantı başına dakikada en çok bir WARNING satırı yazılır (mesaj yazılmaz). Koruyucu amacı tek sabittir:
    `BoundSecret.cs` › `CredentialPurpose`.
  - **Bağlantı satırı kilidi:** işin satırı bağlantı satırına yabancı anahtarla bağlıdır; kimlik işlemi bağlantının *anahtar* sütunlarını (kimlik, kiracı) güncellerse iş ekleyen ikinci bağlantı o işlemin
    bitmesini (komut zaman aşımı 120 sn'ye kadar) bekler. Kayıt ve test bugün yalnız sıradan sütunları (sürüm, durum, son test ve hata) günceller, bekleme olmaz (`ConnectionCredentialSavePostgreSqlTests` ›
    `AJobRowIsAddedFromASecondConnectionWithoutWaiting_WhileTheCredentialTransactionUpdatesTheConnectionRow`); anahtar sütunu güncellemesi gerekirse iş önce eklenmelidir.
  - **Nadir yarım kalan hal:** iş SUCCEEDED yazıldıktan sonra kimlik işleminin commit'i düşerse (bağlantı kopması) iş başarılı görünür ama yeni anahtar kayıtsız kalır; kullanıcı hata cevabı alır ve yeniden kaydeder.
  - **Mimari kural (Infrastructure ve Worker dahil):** işlemci arayüzlerini yalnız sabit bir dosya listesi anabilir (sözleşmeler, işlemciler, kayıt, satır içi çalıştırıcılar, Worker; `ApiProcessorCallArchitectureTests.cs` › `Only_the_listed_files_name_a_job_processor_interface`); yeni bir doğrudan çağıran testi düşürür.
  - **Mimari kural:** API projesi iş işlemcisini (`IMarketplaceJobProcessor`, `IInvoicingJobProcessor`) hiçbir yerde anmaz (taban 0, `ApiProcessorCallArchitectureTests`); işi istek içinde yapmanın tek yolu satır içi çalıştırıcılardır
    (`ConnectionTestInlineRunner`, `InstantOrderReadRunner`; fatura adımları kendi kiralamasıyla `InvoiceInlineRunner`, o işlemciyi anmaz ve kuralın dışında değil içinde: API onu işlemci olarak çağırmaz).

## 2.2 Entegrasyonlar sayfası
_Son doğrulama: 9 Aralık 2026._

**Liste kartı** (`IntegrationPages.tsx` › `ReferenceConnectionCard`): mağaza kimliği, Kimlik Bilgileri, Ortam (Canlı / Test Ortamı),
**Dış Yazma** (Açık / Salt-okunur), alt köşede **Bağlantıyı Test Et** ve **Yönet**. Üç nokta menüsü (`IntegrationPages.tsx` › `ReferenceConnectionCard`; öğeler alfabetik sıralıdır):
Bağlantı Ayarlarını Aç · Bağlantıyı Aktifleştir / Bağlantıyı Pasife Al (kendiliğinden açılacak mağazada görünmez) · Bağlantıyı Sil · **Bağlantıyı Test Et** ·
Verileri Çek (pazaryerleri) · Verileri Sıfırla (E-Faturam hariç). Test düğmesi her yerde (menü, kart,
Mağaza ve Kimlik sekmesi) **Bağlantıyı Test Et** adını taşır.

**Yönet** bağlantı ayarları penceresini açar; sekmeler (`IntegrationPages.tsx` › `IntegrationDetailWorkspace`):

- **Genel Bakış**: Kimlik Bilgisi, Son Doğrulama, **Pazaryerine Yazma** özeti ("Otomatik: … · Manuel: …"), **Akış
  Sağlığı** (güncel akış / toplam), **Dikkat İsteyenler** (gecikmiş, hatalı ya da ilerlemeyen akışlar ve sahibin onayını
  ya da kararını bekleyen kontrol). Bekleyen Stok ve Fiyat Gönderimi, pazaryerinin yanıtını bekleyen bir stok ya da fiyat gönderimi sürerken
  sırasını bekler; bu süre gecikme sayılmaz, hata ve yarım saati aşan bekleme sayılır (`ConnectionSyncPolicies.cs` › `SyncPoliciesAsync`). Test bağlantısında üçüncü kutu "Test Ortamı İşlemleri: Hazır / Bloke" (`IntegrationPages.tsx` › `IntegrationDetailWorkspace`).
- **Veri Eşitleme**: zamanlanmış akışlar tablosu (Akış · Durum · Son Başarılı · Açık/Kapalı anahtarı), filtre çipleri
  Tümü / Dikkat / Bekleyen / Kapalı, grup başına "Tümünü Aç/Kapat" (`IntegrationPages.tsx` › `IntegrationDetailWorkspace`). Akışın adına
  tıklayınca sıklık penceresi açılır: **Otomatik Çalışma**, **Kontrol Sıklığı**, **Tekrar Payı**, **Seyrekleşme /
  Seyrek Sıklık**, imleç bilgileri, "Son 24 Saatte Deneme Limiti Dolan" iş sayısı ve **Şimdi Çalıştır** (`IntegrationPages.tsx` › `SyncPolicyEditorModal`).
  Yayın Kontrolü'nde Kontrol Sıklığı ve Tekrar Payı yoktur: her gece kendi saatinde bir kez çalışır. Tümünü Aç / Kapat'ta kaydedilemeyen akış
  olursa ekran her birini adı ve nedeniyle söyler; dış yazma kapalıyken açılamayan akış Tümünü Aç'ta atlanır; açılıp kapatılacak akışı olmayan grupta düğme yoktur.
  Pencere bağlantıya özgü sabit **başlangıç payını** (jitter) da yazar ("Yük dağılsın diye bu bağlantının çalışma anı sabit
  bir payla…"); akış açıklamaları bağlantının kendi pazaryerinin adını söyler (N11'deki, PttAVM'deki, Trendyol'daki…).
  Kurulumun kendi çalışma alanı (7. bölüm) dışında sıklığı yazılımın yöneticisi belirler: pencere sıklığı yalnız yazar, akış yalnız açılıp kapatılır
  (403 `SYNC_CADENCE_LOCKED`; `ConnectionSyncPolicies.cs` › `ChangesCadence`). Stok ve Fiyat Kontrolü'nde de yalnız açma, kapama, saat ve gün onundur;
  sıklık ve yöntem değişmez (`FullStockReconcileContracts.cs` › `GivenPace`). Sıklık, çalışma alanının paketinden gelir (7. bölüm, "Paketler").
  Kapalı akış veri çekmez; açınca kaldığı yerden devam eder. Trendyol, Hepsiburada ve Shopify'da aynı sekmede **Webhook**
  paneli de vardır (`IntegrationPages.tsx` › `InstantNotificationsPanel`).
  Akış penceresindeki "Açık Kuyruk İşi" ve "En Eski Açık İş" bekleyen, çalışan ve yeniden denenecek işleri sayar; engellenip durmuş iş kuyrukta değildir
  (`ConnectionSyncPolicies.cs` › `openJobStatuses`).
- **Pazaryerine Yazma**: **Dış Yazma Ana Anahtarı** ve altında **Otomatik Dış Yazmalar** (Fiyat Gönderimleri + Stok
  Gönderimleri) ile **Manuel Dış Yazmalar** (Kargo ve Etiket İşlemleri + İade Kararları; PttAVM'de kendi **Manuel Dış
  Yazmalar** akışı) (`IntegrationPages.tsx` › `IntegrationDetailWorkspace`). Yarısı açık kalan grup, açmak engelliyken de anahtarından
  kapatılır (`external-write-group-state.ts` › `externalWriteGroupState`). E-Faturam'da bu sekme "E-Faturam'a Dış Yazma" anahtarıdır:
  kapalıyken fatura kesilmez. Pazaryeri bağlantılarında sekme, yazmalar giderken durum
  yazmaz; yazmayı ekranda başka yerde görünmeyen bir neden tutuyorsa en üstte tek satırlık uyarı çıkar ("Gönderim durdu: …"):
  sunucunun genel gönderim ya da fatura iletme anahtarı kapalı, kayıtlı API bilgisi yok, Trendyol bağlantı bilgisi eksik, Hepsiburada
  giriş ayarı yanlış, Ürün Yayını ya da Fatura Linki için yazma izni doğrulanmamış, nedeni bulunamayan bir kapı. Kapalı bir anahtar, akış
  ya da zamanlama, duraklatılmış kontrol ve pasif bağlantı uyarı vermez; onlar kendi yerlerinde yazar (`write-hold.ts` › `writeHoldMessages`;
  `WriteHoldNotice.tsx` › `WriteHoldNotice`). Uyarı dokuz yazmanın teşhisini okur ve hiçbir şeyi değiştirmez (`WritePermission.cs` ›
  `WritePermission`; `WritePermissionService.cs` › `Lines`; uç `GET /connections/{id}/write-permission`).
  **Yazma kapıları: yolun kendi kapısı VE `WritePermission` (ARC-012).** Her gönderim yolunun yazma kapısı bir ailedir; yazma ancak
  yolun kendi kapısı da `WritePermission.cs` › `EvaluateStage` da izin verirse gider (`WriteGateDecision.cs` › `WriteGateDecision`).
  Kural yalnız daraltır: bugün reddedilen hiçbir yazma sonra geçmez. On iki aile: değişiklik kuyruğu (`ChangeEnqueue`), anlık gönderim
  kapısı (`AutomaticDispatch`), otomatik işin SUBMIT'i (`AutomaticSubmit`), bekleyen gönderim taraması (`CatchUpSchedule`), gece/saatlik
  kontrolün başlangıç kapısı (`FullReconcileStart`), teklif fiyat düzenlemesinin kuyruğu (`PriceChangeEnqueue`, `StockProjectionOutbox.cs` ›
  `EnqueuePriceChangesAsync`), ürüne özel Platformlarda Güncelle (`PanelSend`, `InventoryService.cs` › `EnqueueProductPriceInventorySyncAsync`;
  PTT AVM'nin kendi yolu dahil), elle gönderim işinin SUBMIT'i (`PanelSubmit`, `PriceStockService.SyncPriceInventory.cs` › `CheckSubmitGates`),
  ürün yayını işinin SUBMIT kapısı (`Publication`, `ProductJobService.cs` › `PublicationSubmitGate`), fatura linki kuyruğu (`InvoiceLink`,
  `WriteGateDecision.cs` › `InvoiceQueueAsync`; yalnız teslimi geri tutabilir, hiçbir faturayı kendiliğinden göndermez), kargo ve iade iş
  kapıları (`OrderAction`, `ActionJobService.cs` › `WriteGate`) ve gece/saatlik kontrolün zaman dilimi kararı (`FullReconcileSlot`,
  `WriteGateDecision.cs` › `ReconcileSlotAsync`: her dilim karara girer, ama yalnız gönderecek bir tur başlatacak dilim reddedilebilir;
  Gölge yöntemindeki saatlik tur ölçmeye devam eder). İki karar aynı satırlar üzerinden yerinde karşılaştırılır (`WriteGateLog.cs` ›
  `WriteGateLog`); her fark iki yönde de Error satırıdır (`write-gate mismatch … [bound]`, yol ve yön başına dakikada en çok bir satır);
  api ve worker beş dakikada bir (değişmişse) ve kapanışta "Write gate decisions by WritePermission" satırını yazar: kaç karar alındı,
  kaçı farklı, kaçı hata verdi ve yol başına sayılar (`paths since start`). Yolun kendi reddi bugünkü kod ve metinle gider; yalnız
  `WritePermission`'ın reddi yolun kodlarına eşlenir (bir dilimde `WritePermission`'ın ilk nedeni akış satırında görünür); değerlendirme
  hata verirse Error yazılır ve o çağrıda yolun kendi kararı geçerlidir. Gözlem: `/prod-logs errors --since 24h` ya da
  `/prod-logs logs worker --since 24h --grep "write-gate mismatch"` (api için aynısı). **Kayıt kapsayıcıdadır (21 Aralık 2026):** `WriteGateLog`
  kapsayıcının tekilidir (`DependencyInjection.cs` › `AddMarketplaceInfrastructure`, `WriteGateLogStartup` adıyla yazar); karar veren yol onu
  bağlamından okur (`WriteGateLog.cs` › `WriteGateLog.Of(db)`), beş dakikalık satır aynı örneği enjekte alır. Süreç genelinde statik yok (eski
  `Configure`/`Current`/`Use` silindi); kapsayıcısız bağlam (geçiş aracı, kira yazımları, tasarım zamanı fabrikası, teklif modelinin kendi
  bağlantıları) her seferinde kaydedicisiz yeni bir kayıt alır, bunların hiçbiri bir yazma kapısına ulaşmaz. Testler kaydı akışın
  bağlamlarının taşıdığı kapsayıcıya koyar (`PostgreSqlTenantIsolationFixture.UseServices`; `WriteGateLogContainerTests`).
  **Geçmiş.** F1 (10 Ara 2026) gölge karşılaştırmasıydı: yollar kendi kapılarıyla karar verir, aynı soruyu ayrı bir bağlantıda,
  örnekleyerek `WritePermission`'a da sorup farkı sayardı; hiçbir karar etkilenmezdi. F2 (sahip onayı 13 Ara, canlı 14 Ara) ölçülen beş
  aileyi bağladı (10-13 Ara: 33.485 karşılaştırma, 0 fark). F3 (19 Ara) fiyat düzenlemesi kuyruğunu ve iki panel ailesini bağladı (15-18 Ara
  fark satırı 0). F4 (19 Ara) son dört aileyi bağladı: gölgenin 16-19 Ara günlüğünde fark 0 (ürün yayını SUBMIT'i 11 karşılaştırma,
  zaman dilimleri 366: 18 derin tur ve 348 saatlik tur; fatura linki bu günlerde 0, 10 Ara'dan beri 5; kargo ve iade işi bu sürede hiç
  çalışmadı, 0). Az ya da hiç ölçülmeyen ailelerin eşitliğini `WriteGateBindingTests` bütün girdi uzayında ve aile × durum × beklenen
  karar tablosunda kanıtlar (`WriteGateBindingTests.F4.cs`). Her aile bağlanınca gölge, işlem sonrası karşılaştırması ve anahtarları
  silindi; ölçüm kaydındaki (`ShadowCodeRegistryArchitectureTests`) girdisi de kalktı.
  Her ailenin anahtarı `MarketplaceSync:WriteGates:<Aile>:UseWritePermission`; canlıda `production.env`'deki `MARKETPLACEHUB_WRITE_GATE_<AİLE>`
  satırıyla gelir (compose yalnız adı geçen değişkenleri geçirir; boş = kodun varsayılanı, `true`/`false` onu ezer, başka bir değer yazım
  hatası sayılır ve kapalıdır, yani yolun kendi kapısı karar verir; açılışta etkin değerler bir Information satırında, yazım hatası adıyla bir Warning satırında yazılır).
  **Anahtarı canlıda değiştirmek sahibin onayladığı bir sunucu adımıdır:** `production.env` satırı yazılır, sonra konteynerler yeniden
  OLUŞTURULUR (yeniden yayın ya da `docker compose up -d`); `docker restart` ortam değişkenini değiştirmez.
  **Yapılandırmanın yeri (21 Aralık 2026):** anahtarları her yol host'un yapılandırmasından okur: kendi yapılandırması enjekte edilen yollar
  (iş servisleri, zamanlayıcı, gece kontrolü, fatura kuyruğu, Platformlarda Güncelle) onu doğrudan geçirir; kendi yapılandırması olmayan
  değişiklik kuyruğu (`StockProjectionOutbox.cs`) onu bağlamından okur (`WriteGateDecision.cs` › `WriteGateSwitches.Of(db)`: kapsayıcının
  tekili, `DependencyInjection.cs` › `AddMarketplaceInfrastructure` aynı yapılandırmayla kurar). Süreç genelinde değişen statik yok
  (eski `WriteGateDecision.Configure` silindi); kapsayıcısız bağlam (geçiş aracı, kira yazımları) her ailenin kod varsayılanını (bağlı) alır.
  Testler anahtarı akışın bağlamlarının taşıdığı kapsayıcıya koyar (`PostgreSqlTenantIsolationFixture.UseServices`; `WriteGateSwitchesContainerTests`).

- **Faturalama**: **Bu Bağlantıda Fatura Oluşturma**. Kapalıyken fatura düğmeleri pasif olur ve bekleyen gönderimler
  durur; mevcut faturalar etkilenmez (`IntegrationPages.tsx` › `IntegrationDetailWorkspace`). Her pazaryeri bağlantısında açılabilir
  (`MarketplaceInvoiceCreationPolicy.cs` › `UpdateRefusal`). Trendyol'da da tek anahtar budur: Trendyol ya da başka bir program satıcının faturasını
  zaten kesiyorsa kapalı kalmalıdır, yeni bağlantıda kapalı gelir (`ConnectionCredentialWrites.cs`). "Portalda İptal Ettim" ve "Sağlayıcı Reddetti"
  kapalıyken yalnız eski kaydı kapatır. Yalnız Sahip ve Yönetici değiştirir, değişiklik denetim kaydına yazılır.
  Aynı bölümde **Fatura Takibi** durur: **Bu Bağlantıda Fatura Takibi**, yeni ve eski her bağlantıda açık gelir. Faturalarını panelin dışında
  kesen mağaza kapatır; o mağazanın faturasız siparişleri fatura bekleyen ve süresi yaklaşan sayılmaz (4.4). Anahtar yalnız sayımı ve listeyi
  değiştirir: fatura kesmez, göndermez, iptal etmez; kesilmiş faturalar, faturanın pazaryerinden okunması ve ihracat siparişinin kargo etiketi
  kuralı aynı kalır. Fatura Oluşturma açıkken takip hep açıktır ve kapatılamaz; mağazanın kendi seçimi saklanır, Fatura Oluşturma kapanınca
  yeniden geçerli olur (`MarketplaceInvoiceTrackingPolicy.cs` › `IsTracked`, `UpdateRefusal`; `InvoiceTrackingPanel.tsx`). Yalnız Sahip ve
  Yönetici değiştirir, değişiklik denetim kaydına yazılır.
- **Masraflar** (yalnız Shopify): bir siparişin mağazaya maliyeti: Sipariş Başına Kargo, Kart Kesintisi (%), Kart İşlem Ücreti,
  Shopify Kesintisi (%) ve İade Kargosunu Ödeyen. Raporlar Shopify siparişlerinin kârını bunlarla hesaplar (5.3); beşi birlikte
  kaydedilir, yalnız Sahip ve Yönetici değiştirir, değişiklik denetim kaydına yazılır (`StoreOrderCostsService.cs` › `SaveAsync`; ekran
  `OrderCostsPanel.tsx`). Kurulumun kendi mağazası kaydetmedikçe raporların kullandığı tutarları gösterir; başka mağazada alanlar boştur.
- **Masraflar** (Trendyol, Hepsiburada, N11, Pazarama, PttAVM; başlığı **Masraf Sayıları**, `StoreCostFiguresPanel.tsx`): her firma her mağazası için kendi anlaşmasını yazar: komisyon (%),
  sipariş başına kargo (₺, tek yön), hizmet bedeli (Trendyol, Hepsiburada ve Pazarama'da sipariş başına ₺; N11 ve PttAVM'de satışın %'si) ve iade
  kargosunu ödeyip ödemediği. Hepsi KDV dahildir ve hepsi isteğe bağlıdır: boş alan panelin tahminidir (kutuda gri yazar; **Tahminlere Dön** kutuları boşaltır), yeni firma bütün alanları boş başlar.
  Pazaryerinin gerçekten kestiği tutar her zaman önce gelir (sıra 5.3'te; `OwnStoreCosts.cs` › `OwnStoreCosts`). Yalnız Sahip ve Yönetici değiştirir,
  denetim kaydı eski ve yeni tutarı yazar; bir firmanın tutarı başka firmayı etkilemez (`StoreCostFiguresService.cs` › `SaveAsync`; tablo
  `integration.store_cost_figures`, bağlantı başına bir satır). Uçlar: `GET` ve `PUT /connections/{id}/cost-figures` (cevap panelin kendi tahminini de
  yazar), `GET /connections/cost-figures` (tutar girilmiş mağazalar ve o pazaryerinde tek mağaza olup olmadığı). Shopify bağlantısında bu uçlar 404 döner.
- **Mağaza ve Kimlik**: mağaza bilgileri (yalnız Kayıt Adı / Hepsiburada'da Mağaza Adı değişir) ve kimlik yenileme formu
  ("API Bilgileri" / "Hepsiburada Servis Kimlik Bilgileri" / "Shopify Uygulama Yetkisi") + **Bağlantıyı Test Et**. Kimlik
  kaydedilince panel yeni bilgileri aynı istekte dener: çalışan bağlantıda pazaryerinin kabul etmediği anahtar kaydedilmez, mağaza eski anahtarla çalışmaya devam eder;
  geçerse aktif kalır, açılmamış mağaza açılır (`ConnectionCredentialSave.cs`; pasif ya da verisi gizli bağlantı öyle kalır).
  E-Faturam'da belge türü bilgisi: kurumsal ve e-Fatura mükellefi TEMELFATURA, diğerleri EARSIVFATURA.
- **Araçlar** (yalnız N11, Pazarama, PttAVM ve test bağlantıları): N11 yayın ayarları (gönderim şablonu, hazırlık günü),
  N11/Pazarama/PttAVM fiyat-stok gönderim paneli (**Değişen Tüm Ürünleri Gönder**; bağlantı etkin ve dış yazma ana anahtarı açık değilken,
  N11'de ayrıca fiyat ya da stok gönderimi kapalıyken düğme kapalıdır ve nedenini yazar), Pazarama satış durumu paneli (yalnız Sahip ve Yönetici; 3.4), Hepsiburada SIT fiyat-stok, **Test
  Siparişi Oluştur** (yalnız Trendyol ve Hepsiburada test bağlantısı; Hepsiburada'da ikisi de yalnız yazma anahtarları açıkken gider) (`IntegrationPages.tsx` › `IntegrationDetailWorkspace`).

**Akış grupları** (`IntegrationPages.tsx` › `IntegrationDetailWorkspace`):

| Grup | Akış (ekran adı) | İç ad |
|---|---|---|
| Sipariş Akışları | Sipariş Çekimi · Sipariş Geçmişi Taraması · Açık Sipariş Takibi | `ORDERS`, `ORDER_RECOVERY`, `ORDER_LIFECYCLE` |
| İade Akışları | İade Çekimi · Açık İade Takibi | `RETURNS`, `RETURN_LIFECYCLE` |
| Kontrol Akışları | Güncel Sipariş Kontrolü (son 24 saat) / Geniş Sipariş Kontrolü (son 90 gün) (Shopify'da 90 günlük olan üç günde bir çalışır; pencere yine 90 gündür) · Güncel İade Kontrolü (son 24 saat) / Geniş İade Kontrolü (son 90 gün) (Orta kademe 3 Ara 2026'da kalktı: iş üretmez, ekranda görünmez, kayıtlı satırı silinmez; bir bağlantıda kısa ve günlük kapalı, orta açıksa orta çalışmayı sürdürür, `ScheduledJobProducer.PolicyCatalog.cs` › `RetiredMediumReconcileRuns`) · Bekleyen Stok ve Fiyat Gönderimi · Stok ve Fiyat Kontrolü (gece turu; ayrı satır, bkz. 2.5) · Yayın Kontrolü (gece çalışır) | `ORDER_RECONCILE_*`, `RETURN_RECONCILE_*`, `STOCK_RECONCILE_SHORT`, `LISTING_VERIFY` |
| Faturalama Akışları | Fatura Durumu Takibi | `ORDER_INVOICE_RECONCILIATION` |
| Finans Akışları | Cari Hesap ve Masraf Çekimi | `FINANCE` |
| Referans Veri Akışları | Kategori ve Marka Listeleri | `REFERENCE_DATA` |
| Diğer Akışlar | Kargo Bilgisi Takibi · Müşteri Soruları | `ORDER_CARGO_INFO`, `QUESTIONS` |

Yazma izinleri (`PRICE_WRITE`, `STOCK_WRITE`, `SHIPMENT_WRITE`, `RETURN_WRITE`, `MANUAL_WRITE`) bu tabloda görünmez;
Pazaryerine Yazma sekmesindedir. Birini açmak ya da kapatmak denetim kaydına kimin, ne zaman yaptığıyla yazılır
(`EXTERNAL_WRITE_POLICY_SWITCHED`; `ConnectionSyncPolicies.cs` › `AuditSwitch`). Bağlantının kendi değişiklikleri de aynı kayda
yazılır (`ConnectionAuditTrail.cs`): API bilgilerinin değişmesi (`CONNECTION_CREDENTIAL_CHANGED`; anahtarın değeri yazılmaz,
reddedilip kaydedilmeyen anahtar satır bırakmaz), dış yazma ana anahtarı, fatura oluşturma, fatura takibi, ad ve N11 ayarları eski ve yeni
değeriyle (`CONNECTION_SETTINGS_CHANGED`), etkinleştirme ve pasife alma (`CONNECTION_ACTIVATED`, `CONNECTION_DEACTIVATED`).

## 2.3 Akışların sıklığı
_Son doğrulama: 9 Aralık 2026._

**Nasıl çalışır.** Worker 10 sn'de bir zamanı gelen akışlara bakar (`SchedulerLeaderLoops.cs` › `RunSchedulerAsync`; aralık `Worker:SchedulerScanSeconds`, varsayılan 10). Bir akış "zamanı geldi"
sayılır: son kuyruğa koyma + Kontrol Sıklığı + o akışın sabit kayması (jitter, 0..n sn) ≤ şimdi
(`ScheduledJobProducer.cs` › `IsDue`). Yalnız `ACTIVE` ya da `VERIFIED` bağlantılar ve **Otomatik Çalışma** açık akışlar
kuyruğa girer; ilk sipariş okuması sürerken o bağlantıya zamanlanmış iş, ilk iade okuması sürerken iade işi üretilmez (`ScheduledJobProducer.cs` › `EnqueueDueAsync`).
Aynı bağlantı ve kilit grubunda bekleyen/çalışan iş varsa yenisi eklenmez (yoğun sipariş akışının arkasına en çok birer
yeni sipariş, açık sipariş ve arka plan işi girebilir, `ScheduledJobProducer.cs` › `EnqueueDueAsync`).

- **Kontrol Sıklığı** 30 sn – 3 gün arasına sıkıştırılır (`ScheduledJobProducer.cs` › `EnqueueDueAsync`). Kullanıcının seçebileceği alt/üst sınırlar pazaryeri ve akışa
  göre değişir (ör. Trendyol Siparişler 60 sn–1 sa; açık kayıt taramaları en geç 6 saat; günlük uzlaştırma 6 sa–3 gün)
  (`ScheduleCadencePolicies.cs` › `SyncCadencePolicy`).
- **Elle okumalar arasında bekleme** (`ManualReadWait.cs`; kurulumun kendi çalışma alanı dışında): Şimdi Çalıştır, sipariş, iade ve soru senkronizasyonu,
  kategori ve marka listesi. Açık okuma varken yeni iş açılmaz, o iş döner. Bitmiş okumadan sonra akışın sıklığı kadar (saatlik ya da daha seyrekse bir saat)
  beklenir; erken basışta 409 `READ_TOO_SOON` "… az önce okundu; 3 dakika sonra yeniden okunabilir." yazar. Hatayla biten okuma beklemeye sayılmaz; tek siparişi
  numarasıyla okumak beklemez. İade Senkronizasyonu bütün iadeleri okur; açık olan daha küçük bir okuma onun yerine geçmez, arkasına sıraya girer.
  Stok ve Fiyat Kontrolü elle en çok saatte bir başlatılır; okurken durdurulan kontrolü sürdürmek mağazayı baştan okuduğu için o da saatte birdir
  (`FullStockReconcileService.cs` › `StartAsync`, `ResumeCoreAsync`). Pazaryeri Karşılaştırması da saatte birdir, seçilen modellerinki de (mağazanın
  bütün ilanlarını okur) (`MarketplaceComparisonService.cs` › `StartAsync`). Verileri Çek de öyle (`MarketplaceConnectionService.cs` › `EnqueueInitialDataSyncAsync`).
- **Tekrar Payı**: okuma penceresinin geriye taşması; kaçan kayıt güvenliğidir.
- **Jitter** panelde görünmez; kaydederken panel değeri olduğu gibi geri yollar (`IntegrationPages.tsx` › `saveSyncPolicy`;
  değer her bağlantı ve akış için sabit hesaplanır, `ScheduledJobProducer.PolicyCatalog.cs` › `StableJitterSeconds`).
- Kullanıcı Kontrol Sıklığını değiştirip kaydederse akış "kullanıcı tanımlı" olur ve uygulama varsayılanları ona bir daha
  dokunmaz; yalnız aç/kapa yapmak bunu değiştirmez (`ScheduledJobProducer.PolicyCatalog.cs` › `MarksUserDefined`, `ShouldUpgradeToDefault`).
  Kurulumun kendi çalışma alanı dışındaki akışlar bu işarete bakmadan her zaman paketin hızındadır: saat başı geçişi satırı ona eşitler (`WorkspaceReadPaces.cs` › `ApplyAsync`).
- **Aralığı 1 gün ya da daha uzun akışlar yalnız 14:00–17:00 İstanbul arasında** çalışır; bir gün kaçarsa sonraki fırsatta
  (`ScheduleCadencePolicies.cs` › `DailyScheduleWindowPolicy`). İstisnalar: Yayın Kontrolü (gece çalışır) 03:00–06:00 İstanbul
  (`ListingVerificationPolicy.cs` › `WindowStart`); Kategori ve Marka Listeleri her bağlantı için kimliğinden türeyen sabit
  bir anda 06:00–10:00 İstanbul arasında okunur (`SchedulerTimingPolicies.cs` › `ReferenceReadSchedulePolicy`).
- Sipariş akışı kod varsayılanı 180 sn'dir, altı pazaryerinde 120 sn'ye indirilir (`ScheduledJobProducer.PolicyCatalog.cs` › `DefaultPolicies`;
  `ScheduledOrderPollingCadencePolicy.cs` › `UnnotifiedOrderIntervalSeconds`). İade akışının kod varsayılanı da 180 sn'dir, ama iade okuması hiçbir
  zaman 10 dakikadan sık yapılmaz; canlı değer 10 dk (`ScheduledJobProducer.PolicyCatalog.cs` › `DefaultPolicies`; `ScheduleCadencePolicies.cs` › `ReturnCadencePolicy`).

**Canlı varsayılanlar** (canlı: `integration.connection_sync_policies`, 12 Kas 2026; hiçbiri kullanıcı ayarı değil).
"—" = o pazaryerinde akış yok.

| Akış | Trendyol | Hepsiburada | N11 | Pazarama | PttAVM | Shopify |
|---|---|---|---|---|---|---|
| Sipariş Çekimi | 2 dk | 2 dk | 2 dk | 2 dk | 2 dk | 2 dk |
| Sipariş Geçmişi Taraması | 15 dk | 15 dk | 15 dk | 15 dk | 15 dk | 1 sa |
| Açık Sipariş Takibi | 30 dk | 2 dk | — | 2 dk | 15 dk | 30 dk |
| Kargo Bilgisi Takibi | 30 dk | — | — | — | — | — |
| Güncel / Geniş Sipariş Kontrolü (son 24 saat / son 90 gün) | 1 sa / 1 gün | — | 1 sa / 1 gün | — | — | 45 dk / 3 gün |
| Fatura Durumu Takibi (HB ve Shopify: faturası bekleyen, onaysız ya da bilinmeyen paket her turda, faturalı ve onaylı paket günde bir; okunamayan siparişler bağlantı başına tek sorun kaydında toplanır, zil yalnız küme büyüyünce, okuma düzelince kendiliğinden kapanır; 4 Ara 2026) | 15 dk | 30 dk | — | — | — | 6 sa |
| İade Çekimi | 10 dk | 10 dk | 10 dk | 10 dk | 10 dk | 10 dk |
| Açık İade Takibi | 30 dk | 30 dk | — | — | — | — |
| Güncel / Geniş İade Kontrolü (son 24 saat / son 90 gün) | 1 sa / 1 gün | — | — | — | — | — |
| Müşteri Soruları | 2 dk | 2 dk | 2 dk | 2 dk | — | — |
| Cari Hesap ve Masraf Çekimi | 6 sa | 6 sa | 6 sa | 6 sa | — | — |
| Kategori ve Marka Listeleri (1 – 3 gün arası seçilebilir, günde birden sık okunmaz; `ScheduleCadencePolicies.cs` › `SyncCadencePolicy`; Trendyol ve Pazarama marka listesi haftada bir, elle yenileme her an; listeyi belirgin küçülten okuma kabul edilmez, 4 Ara 2026) | 1 gün | 1 gün | 1 gün | 1 gün | 1 gün | — |
| Bekleyen Stok ve Fiyat Gönderimi | 15 dk, hepsinde; **yalnız otomatik fiyat-stok yazması açık bağlantıda iş üretir**. Eski Orta ve Günlük Stok Uzlaştırması (3 Ara 2026; şimdiki adı Bekleyen Stok ve Fiyat Gönderimi) iş üretmez ve ekranda görünmez; kayıtlı satırları silinmez. Bekleyen Stok ve Fiyat Gönderimi satırı kapalı ama eski Orta/Günlük satırlarından biri açıksa, satır bir kez kaydedilene kadar akış çalışır (`ScheduledJobProducer.PolicyCatalog.cs` › `StockRetryEnabled`) |||||
| Yayın Kontrolü (gece çalışır) | her gece 03:00–06:00, hepsinde |||||
| Fiyat / Stok Gönderimleri (izin) | Açık, hepsinde (sahip, 30 Kas 2026) |||||
| Kargo ve Etiket İşlemleri / İade Kararları (izin) | Açık | Açık | Açık | Açık | **Kapalı** | Açık |
| Manuel Dış Yazmalar (PttAVM izni) | — | — | — | — | Açık | — |

Tekrar Payı canlıda: Siparişler 10 dk, Sipariş Geçmişi Taraması 10 dk, İade Çekimi 15 dk, diğerleri 0. İzin
akışları zamanlama değil **izin anahtarıdır** (aralık 0); değiştirmek sahip/yönetici yetkisi ister.

**Seyrekleşme** (sessizken aralığın büyümesi, `ScheduleCadencePolicies.cs` › `SyncCadencePolicy`):

- **Webhook** (Trendyol, Hepsiburada, Shopify sipariş akışları): anlık bildirimler sağlıklıyken sipariş okuması 8 dk'lık
  güvenlik ağına, kurtarma ve açık sipariş taraması 1 saate uzar (Hepsiburada'nın açık sipariş taraması uzamaz). 6 saat
  sessizlik ya da 24 saatte 2 boşluk webhook'u sağlıksız sayar ve normal sıklığa dönülür (`TrendyolAndConnectionPolicies.cs` › `WebhookPollingPolicy`).
- **Sessiz** (Müşteri Soruları): uzun süre yeni soru gelmezse seyrekleşir.
- **İadeler**: açık iade yoksa 20 dk (1 gün sessiz), 30 dk (1 hafta sessiz); Hepsiburada webhook'u iadeleri de getirdiği
  için onda 30/60 dk.

**İmleç** (bir okumanın kaldığı yer; `integration.sync_cursors`): bağlantı + kaynak başına son okunan konum, son deneme ve
başarı, son ilerleme. Sıklık penceresinde "İmleç Durumu", "Son İmleç İlerlemesi", "Durgunluk Takibi Başlangıcı".
Sınıflama: hiç başarı yok → Bilinmiyor; son tur 0 kayıt → Veri Yok; imleç üç tur süresi kadar ilerlemediyse → Takıldı
(`SynchronizationPolicies.cs` › `MarketplaceCursorProgressPolicy`). Bir iş denemelerini bitirip durursa (DEAD), incelemeye düşerse ya da
bir günden uzun engelli kalırsa zile bildirim düşer (`JobFailureAlertContracts.cs` › `JobFailureAlertPolicy`; 7.4): aynı bağlantı, iş
türü, hata kodu ve gün için bir kez; **Fatura Kesimi** ve **Fatura Durumu** işlerinde ayrıca her fatura için bir kez (16 Ara 2026;
`JobFailureAlertContracts.cs` › `PerInvoiceJobTypes`). Fatura zillerinin günlük payı ayrıdır: en çok 10 zil, fazlası fatura sayısıyla tek
özette; diğer işlerin 30'luk payı ve zil listesindeki yeri bundan etkilenmez (`JobFailureAlertContracts.cs` › `InvoiceDailyCap`). İncelemeye düşen fatura işi, faturanın sonucu
bu arada belli olduysa çalmaz; sonucu belirsiz ya da sizi bekleyen faturanın kendi bildirimi yazılamadıysa çalar
(`JobFailureAlertContracts.cs` › `ReviewStands`).

## 2.4 Pazaryerleri tek tek: neler çekilir
_Son doğrulama: 9 Aralık 2026._

Ortak kurallar:

- Trendyol onaylı ürün sayfası aynı `variantId`'yi birden çok kez taşırsa sayfa okunur ve bilgi düzeyinde günlüğe yazılır: her kopyanın
  `variantId`, `contentId`, barkod, arşiv, satışta, stok ve değişiklik zamanları (yalnız teşhis; veri değişmez; canlıda görüldüğü
  `.claude/skills/marketplace-docs/trendyol.md`'de) (`TrendyolHttpClient.Catalog.cs` › `RepeatedVariants`).
- Sipariş okumasının Trendyol, Shopify, N11, Pazarama, PttAVM ve Hepsiburada için ayrı kolu vardır; sipariş kolu olmayan bir
  platformdaki bağlantının (bugün E-Faturam) sipariş işi hiçbir okuma yapmadan **Engellendi** biter (`ORDER_SYNC_PLATFORM_UNSUPPORTED`);
  eskiden tanınmayan her kod Trendyol okumasına düşerdi (8 Ara 2026; `OrderReadService.OrderSync.cs` › `ORDER_SYNC_PLATFORM_UNSUPPORTED`).
- Zaman: ofsetsiz metin saat = Türkiye saati (UTC+3, yaz saati yok). Trendyol ve N11 epoch-ms'leri belgede GMT+3 denir
  ama bilerek düz UTC epoch gönderilip okunur (`.claude/skills/marketplace-docs/SKILL.md` › "Shared across all of them"). Veritabanına hep UTC yazılır.
- Kota: API ve tüm Worker'lar tek PostgreSQL jeton kovasını paylaşır (6.6).
- **Bir kaydın alanı yoksa durum çıkarılmaz; bilinmeyen bilinmeyen kalır** (ör. fatura linki yok ≠ faturasız).

**Trendyol** (REST, Basic; `.claude/skills/marketplace-docs/trendyol.md`)
- Bağlantı: `apigw.trendyol.com/integration/` (test `stageapigw…`); User-Agent "{sellerId} - {Entegratör}" yoksa 403
  (`.claude/skills/marketplace-docs/trendyol.md` › "Connection"). API sürümü yalnız V2.
- Kota: belge 10 sn'de uç başına 50; kod 10 sn'de toplam 50, eşzamanlı 8. Sipariş uçları dakikada 30–100 (kademe; kod en
  düşük 30'dan öğrenir), %40'ı ön plana ayrılır (`.claude/skills/marketplace-docs/trendyol.md` › "Limits"). Ön plan
  payı kayan penceredir: bir okumanın birkaç isteği jeton beklemeden art arda gider, pay dolunca sonraki istek pencereyi
  bekler (`SharedRateLimiter.cs` › `WaitSlidingAsync`). Böylece okuma mağazanın sipariş kilidini kısa tutar; o sırada gelen
  Trendyol bildirimi okumanın bitmesini bekler. Sipariş kontrolü kilidi 10 saniyelik dilimlerde bırakır
  (`OrderReadService.OrderReconciliation.cs` › `SliceBudget`).
- Sipariş: stream `order/sellers/{id}/orders/stream`, istek başı en çok 14 gün, 3 ay geriye, sayfa ≤200; ilk okuma 3 ay,
  sıcak okuma 10 dk örtüşür (`.claude/skills/marketplace-docs/trendyol.md` › "Windows and paging"). Paket durumu: stream her değişikliği getirir; açık paket taraması 30
  dk'lık güvenlik ağı.
- **Yalnız iadesinden tanınan sipariş** (kaydında Trendyol'un son değişiklik zamanı yoktur) bir aydan eskiyse, yenilenince akışta sipariş
  tarihinin 6 gün öncesi ile 6 gün sonrası arasında aranır. Akış son değişikliğe göre süzer: teslim ya da iade gibi son değişikliği sipariş
  tarihinden 6 günden geç olan sipariş "bulunamadı" çıkabilir (`TrendyolAndConnectionPolicies.cs` › `TrendyolLookupPolicy.StreamWindow`).
- İade: `claims`, `claimItemStatus` başına ayrı imleç; yalnız TR vitrini (`.claude/skills/marketplace-docs/trendyol.md` › "Windows and paging"). **Webhook iade
  taşımaz** (`.claude/skills/marketplace-docs/trendyol.md` › "Job types").
- Soru: varsayılan son 7 gün, istek ≤14 gün, sayfa ≤50.
- Finans: `settlements`, `otherfinancials`, kargo faturası kalemleri; pencere ≤15 gün; ilk okuma 90 gün, 3 gün örtüşme
  (`.claude/skills/marketplace-docs/trendyol.md` › "Windows and paging", "Job types"). Canlı aralık 6 saat.
  Satırları okunamayan kargo faturası yalnız kendisi bekler: tek sorun kaydı açılır, öteki kayıtlar okunur, fatura günde bir
  yeniden sorulur ve okununca kayıt kapanır (`TrendyolFinanceSyncJobHandler.cs` › `OfTheCargoInvoice`).
- Ürün/referans: onaylı ve onaysız ürünler (v2), kategori/marka/özellik/değer listeleri. **Marka için pazaryerine ad
  sorgusu yapılmaz**: içe aktarmada ilanın `brand.id` değeri bağlantıdaki marka eşlemesinden bulunur; yoksa aynı katalog
  anahtarlı panel markası ya da yeni bir panel markası açılıp eşlenir (sahip, 12 Kas 2026;
  `.claude/skills/marketplace-docs/trendyol.md` › "Quirks").
- Kargo/etiket: ortak etiket `common-label` (ZPL); paket işlemleri: tedarik edilemedi, takip bilgisi, kargo firması
  değiştir (paket başına 5 dk'da bir), böl (`.claude/skills/marketplace-docs/trendyol.md` › "Endpoints", "Quirks").

**Hepsiburada** (REST, birden çok sunucu, Basic; `.claude/skills/marketplace-docs/hepsiburada.md`)
- Kota: katalog dakikada 180 **IP başına** (tüm hesaplar paylaşır; istekler 0,4 saniye arayla gider, dakikada en çok 151), sipariş 600, listing 100, soru 60 (`.claude/skills/marketplace-docs/hepsiburada.md` › "Limits").
- Ürün güncellemenin kendi sınırı var: dakikada 100, yine **IP başına**. Güncelleme isteği katalog sayacından başka bu ortak sayaca da yazılır
  (`HepsiburadaRateLimitHandler.cs`; Admin Paneli › Sunucu › Kuyruk ve Kota'da "Ürün Güncelleme" satırı). Güncellemeye 0,9 saniyede bir, dakikada en çok 67
  izin verilir, fazlası sırasını bekler (`MARKETPLACEHUB_HEPSIBURADA_PRODUCT_UPDATE_QUOTA` `enforce`; `shadow` yalnız sayar).
- Tek adresin bütün çalışma alanlarına yetmesi (`MARKETPLACEHUB_HEPSIBURADA_CATALOG_SHARING` `on`; `off` iken hiçbiri çalışmaz; `HepsiburadaAddress.cs`): (1) kurulumun
  kendi mağazası 3 dakika katalog isteği göndermezse öteki çalışma alanları payının iki katını kullanır (birlikte dakikada 60 yerine 120); kendi mağazanın ilk isteği
  bunu en geç 10 saniyede geri alır. (2) Hepsiburada kotayı reddederse (429) bütün süreçler 30 dakika yarı hızla gider (dakikada 75). (3) Bir çalışma alanının okuduğu
  kategori alanı ve değer listesi, 24 saatten yeniyse, ötekilerin işine de yeter: ortak depodan alınır, Hepsiburada'ya yeniden sorulmaz; listenin okuma zamanı değişmez
  (`SharedReferenceReuse.cs`). Kurulumun kendi mağazası ve ekrandan adıyla istenen liste hep Hepsiburada'dan okunur.
- Güvenli pay: sayım dakika başına göre değil, hangi andan başlanırsa başlansın 60 saniyeye göredir. Olağan durumda bir dakikada en çok 151 katalog isteği (sınır 180) ve
  67 ürün güncelleme (sınır 100) gider. Bir süreçten aynı anda en çok 3 katalog isteği yolda olur, en çok 2'si öteki çalışma alanlarının (`HepsiburadaCatalogPlaces.cs`):
  Hepsiburada'ya yol bir süre tıkanıp sonra açılınca birikenler sonraki dakikanın üstüne binmez. Yanıtsız bırakılan isteğin yeri bir dakika daha dolu sayılır. İzlenen yönlendirme de bir istek sayılır. Altı süreç, tıkanan yol ve yanıt
  vermeyen ortak sayaç aynı dakikaya denk gelse bile en çok 175 ve 97 istek ulaşır.
- Ortak sayaç yanıt vermezse her süreç dakikada bir katalog isteği ve bir ürün güncelleme gönderir.
  Bekleyen istek 5 saniyede bir ortak sayacı yeniden dener; öteki çalışma alanları birlikte en çok iki sıradan birini alır, gerisi kurulumun mağazasına kalır.
- Saat: İstanbul yerel saatini ofsetsiz yazar; sorgular da İstanbul saatiyle (`.claude/skills/marketplace-docs/hepsiburada.md` › "Time").
- Sipariş: pencere ≤24 sa, limit ≤100; yalnız açık/paketlenmemiş ve 1 ay içi. Paketler limit ≤10; gönderilen/teslim/
  teslim edilemeyen listeleri en çok 5 dk'da bir. İptal listesi: son gün 15 dk'da bir, 30 gün günde bir
  (`.claude/skills/marketplace-docs/hepsiburada.md` › "Windows and paging"; `ScheduleCadencePolicies.cs` › `HepsiburadaCancellationPolicy`, `HepsiburadaPackagePolicy`).
- İlan listesi (Pazaryeri Karşılaştırması, Stok ve Fiyat Kontrolü, gece ilan kontrolü, ürün içe aktarma) 10'luk sayfayla okunur. Bağlantı
  Özeti'ndeki **Sayfa Boyutunu Dene** (kurulumun kendi çalışma alanında, sahip ve yönetici) ilk 100 ilanı 10'luk, 50'lik ve 100'lük sayfayla okur; aynı ilanları aynı sırayla veren
  en büyük boyut bağlantıya kaydedilir ve sonraki okumalar onunla başlar. Deneme Hepsiburada'ya, kataloğa, bağlara, stok ve fiyata yazmaz;
  sonucu pencerede ve denetim kaydında (`HEPSIBURADA_LISTING_PAGE_PROBE`) görünür. **10'luk Sayfaya Dön** boyutu geri alır. Süren okumanın
  boyutu değişmez; Hepsiburada boyutu reddederse (400/422) aynı yerden 10'la sürülür ve 10 kaydedilir. Toplamı gelmeyen ya da toplamdan önce boş
  gelen sayfa liste sonu sayılmaz: sayfa yeniden denenir, düzelmezse okuma başarısız olur. 10'dan büyük sayfada okunan ilan sayısı toplamı
  tutmazsa görülmeyen bağlı varyant "Okunamadı" olur (`HepsiburadaListingWalk.cs` › `HepsiburadaListingWalk`;
  `HepsiburadaListingPageProbe.cs` › `HepsiburadaListingPageProbe`; `hepsiburada-listing-probe.tsx` › `HepsiburadaListingProbeButton`).
- Fatura durumu: sipariş detayında `hasInvoice`, yoksa eksik-fatura listesi.
- İade: durum başına `claims`, limit ≤100; ilk 30 gün, artımlı ≥2 gün geri, her saatin ilk turu tam (`.claude/skills/marketplace-docs/hepsiburada.md` › "Windows and paging").
- Finans: muhasebe kayıtları, 60 günlük okuma.
- Etiket: ZPL/PDF/PNG/JPG; kargo firması değiştir.
- Webhook: Basic auth; 5 sn'de cevap, saatte 20'den fazla yavaş cevap kara listeye alır; API'den yapılan değişiklik
  webhook olarak geri gelmez. Kurulum bilgileri Hepsiburada'ya metin olarak iletilir (`webhook-setup.ts` › `webhookSetupText`).

**N11** (REST + SOAP; `.claude/skills/marketplace-docs/n11.md`)
- Test ortamı yok. Kota (dakikada): sipariş 600, ürün 120, kategori 30, SOAP 60, soru listesi 1.
- Sipariş: `shipmentPackages`, `sender=ALL` (n11depom paketleri için), sayfa ≤100, sorgu ≤15 gün (kod 14), 1 Kasım
  2024'ten öncesi yok; sipariş tarihi alanı yok, paket geçmişindeki ilk kayıt kullanılır (`.claude/skills/marketplace-docs/n11.md` › "Windows and paging", "Quirks").
- İade: SOAP, sayfa 20 sabit, yalnız talep tarihiyle; her tur son 2 gün, 45 gün yeniden okuma 30 dk'da bir.
- Finans: `N11_SETTLEMENT_SYNC`, 45 gün geri – 30 gün ileri. **Etiket yok, webhook yok.**

**Pazarama** (REST, OAuth2; `.claude/skills/marketplace-docs/pazarama.md`)
- Token 1 saat; satıcı panelinde yeni anahtar üretmek eskisini hemen geçersiz kılar. Test ortamı yok.
- Kota: fiyat/stok ve ürün oluşturma arası 10 sn (kod 12,5 sn); sipariş 60/dk.
- Sipariş: yalnız **sipariş tarihiyle** süzer, istek ≤1 ay (kod 28 gün); ilk 3 ay, sıcak okuma 2 gün, kurtarma 7 gün (sipariş
  listede bir gün sonra görünebilir). Açık siparişler kapanana ya da 45 gün olana kadar 3 dk'da bir numarayla okunur
  (`.claude/skills/marketplace-docs/pazarama.md` › "Windows and paging").
- İade: her tur 2 gün, 45 gün yeniden okuma 30 dk'da bir; durum "talep/yolda/ulaştı" ayrımı yapmaz.
- Finans: son 60 günün siparişleri tek tek. **Etiket yok, webhook yok.**

**PttAVM** (SOAP; `.claude/skills/marketplace-docs/pttavm.md`)
- REST API kullanılmıyor; test ortamı yok. Bozuk bir alan yanlış şifreyle aynı hatayı verir (`.claude/skills/marketplace-docs/pttavm.md` › "Connection").
- Kota belgelenmemiş; kod dakikada 30; aynı istek 5 dk içinde tekrar edilemez.
- Sipariş: sayfalama yok (pencerenin tamamı tek cevap), kod 35 gün; ilk 3 ay, artımlı 2 gün; açık sipariş taraması 15 dk.
- **İade servisi yok**: "iade" satırları okunur, iade işlemleri reddedilir; her tur 2 gün, 6 saatte bir 3 ay.
- **Soru, finans, etiket yok.**

**Shopify** (GraphQL Admin 2026-10; `.claude/skills/marketplace-docs/shopify.md`)
- Sipariş: imleçle, sayfa 100; ilk 3 ay, `read_all_orders` izni yoksa yalnız son 60 gün.
- İade: siparişin `returns` listesi; ilk/tam okuma 180 gün.
- **Soru, finans, referans akışı ve etiket API'si yok.**
- Webhook konuları: orders/create, updated, cancelled, fulfilled, partially_fulfilled, refunds/create, products/delete
  (`ShopifyHttpClient.Webhooks.cs` › `WebhookTopics`); 8 ardışık hata aboneliği siler.
- Sipariş CSV'si (Siparişler › Shopify Siparişlerini Aktar): 4.1.

**Trendyol E-Faturam** (fatura sağlayıcı; `.claude/skills/marketplace-docs/efaturam.md`): pazaryeri değildir; okuma akışı, Veri Eşitleme ve Tam
Sıfırlama yok. Kalan kontör okunamaz; yetersiz bakiye yalnız fatura oluştururken hata olarak görünür (`.claude/skills/marketplace-docs/efaturam.md` › "Remaining credit").
Bağlantı testi yalnız kimlik reddedilirse bağlantıyı **Test Edilmedi**'ye düşürür; ağ, zaman aşımı, sunucu ya da istek sınırı hatası son hata
olarak yazılır, bağlantı çalışmaya devam eder (`InvoicingJobProcessor.cs` › `TestConnection`).

## 2.5 Pazaryerine yazma: kapılar
_Son doğrulama: 10 Aralık 2026._

Bir yazma işinin gitmesi için **hepsi** açık olmalı:

1. **Sunucu genel yazma bayrağı** (`FeatureFlags:ExternalWrites`; ekranda yok, kapalıysa kart "Salt-okunur" der,
   `MarketplaceConnectionService.cs` › `WritesEnabled`).
2. **Dış Yazma Ana Anahtarı** (bağlantı başına). Kapatılınca bağlı otomatik akışlar da kapanır ve bekleyen fiyat-stok
   işleri iptal edilir (`MarketplaceConnectionService.cs` › `DisableExternalWriteAutomationAsync`). Pazaryerinin aldığı, yalnız sonucu
   beklenen fiyat-stok işi iptal edilmez: sonucu okunur, reddedilen satırlar bildirilir (`SentPriceStockJobs.cs` › `AwaitsAnswer`).
   PttAVM'nin yanıtı ürünün bütün olarak yeniden gönderilmesini gerektiriyorsa bu gönderim kuyruğa girmez; bildirim, gönderim açılınca
   **Stok ve Fiyatı Yeniden Gönder** ile gönderilmesini söyler (`PttAvmWholeResend.cs` › `PttAvmWholeResend`).
   Ad, fatura ya da N11 ayarını kaydetmek bu anahtara dokunmaz, sunucu genel yazma bayrağı kapalıyken de
   (`MarketplaceConnectionService.cs` › `UpdateAsync`).
3. İşin türüne göre izin: otomatik fiyat/stok için **Fiyat Gönderimleri ve Stok Gönderimleri** birlikte
   (`PriceStockSendPolicies.cs` › `AutomaticPriceStockWriteGate`); kargo/etiket için **Kargo ve Etiket İşlemleri**, iade kararı için **İade
   Kararları** (PttAVM'de **Manuel Dış Yazmalar**).
4. Canlı bağlantı **Bağlı ve Aktif** olmalı; **Bağlı, Aktifleştirilmedi** bağlantı pazaryerine yazmaz
   (`ExternalWriteGate.cs` › `AllowsProductionWrite`).

**Yeni mağazanın ilk fiyat ve stok gönderimi** (sahip kararı, 31 Aralık 2026; `FirstSendService.cs`, bağlantıda `FirstSendState`). Otomatik gönderim açık görünür
ama yarım veriyle başlamaz; Fiyat ve Stok Gönderimleri satırları o ana kadar kapalı tutulur, bu yüzden otomatik hiçbir yol göndermez:

| Aşama | Ekranda | Ne bekler |
|---|---|---|
| `ORDERS` | İlk okuma bitince başlar | Mağazanın ilk sipariş okuması başarıyla bitsin (`ActivationBootstrap.cs` › `OrdersReadAsync`); Tam Sıfırlama'dan sonra Verileri Çek'in sipariş okuması sayılır |
| `PRODUCTS` | İlk okuma bitince başlar | Sahibi Ürünler › **Platformdan Ürün Aktar** ile ürün listesini çeksin, çekim başarıyla bitsin ve en az bir ürün eşleşsin. Tek ürünü koduyla ya da yalnız seçenekleri çekmek sayılmaz. Panelde ürün varsa Ürün Eşleme kendiliğinden başlar (aşağıda) |
| `SCHEDULED` | Saat 15:40 başlar ya da Onayınızı bekliyor | 1 saat (`ConnectionOpeningContracts.cs` › `FirstSendPolicy`); fiyatı çok uzağa giden ürün varsa ya da mağazanın çoğu tükenecekse sahibinin başlatmasını. Zil sayıları yazar; **Pazaryerine Yazma** sekmesindeki **İlk Fiyat ve Stok Gönderimi** kartı değişecek ürünleri eski ve yeni fiyat, stok ile listeler |
| `STARTING` | Açık | İki satır açılır ve ilk gönderim olan Stok ve Fiyat Kontrolü kuyruğa girer |
| `OFF` | Kapalı | İlk gönderimden önce kapatıldı; açılana kadar hiçbir şey kendiliğinden başlamaz |

- Kartta **Hemen Başlat** bir saati beklemez, **Otomatik Gönderimi Kapat** hiçbir şey göndermeden `OFF` yapar. Mağazanın dış yazma anahtarını kapatmak ve
  İşlem Takibi'ndeki **Tüm Otomatik Yazmaları Durdur** da aynısını yapar. Yeniden açılınca hemen gönderilmez, aşama `ORDERS`'tan yürür; "kapalıyken değişen gönderilmez" kuralı ilk gönderimden
  sonra başlar. Sahibinin elle başlattığı gönderim ve ürün yayını beklemez. Beklerken yeni bir ürün çekimi başlarsa aşama `PRODUCTS`'a döner. Başarısız okuma beklemeyi uzatır, süreyle bitmez.
- Listede pazaryerindeki değeri bilinmeyen beden de değişecek sayılır; eski değeri boş yazar (`FirstSendService.cs` › `ChangesAsync`). Eşleşen üründe panelin fiyatı ve stoğu gider.
- **Fiyatı çok uzağa giden ürün**: pazaryerinde görülen fiyatın yarısından aza ya da iki katından çoğa gidecek bir ürün varsa (`FirstSendPolicy` › `FarOff`) gönderim
  kendiliğinden başlamaz; kart bunları listenin başında gösterir, zil onay ister, yalnız **Hemen Başlat** başlatır. Bir saat dolunca fiyatlara yeniden bakılır.
- **Mağazanın çoğu tükenecekse**: mağazada satılan bedenlerin yarısından fazlası, en az 5 beden, gönderimle 0 stoğa inecekse (`FirstSendPolicy` › `Empties`) gönderim yine
  sahibini bekler; kart ve zil kaç bedenin tükeneceğini yazar. Pazaryerinin stoğunu bildirmediği beden satılıyor sayılır.
- **Panelde ürün varken bağlanan mağaza**: siparişler okununca, mağazanın ürün listesi hiç okunmadıysa ve firmada aktif ürün varsa panel **Ürün Eşleme**'yi kendisi başlatır
  (`FirstSendService.cs` › `MatchAsync`); yalnız bağlantı ve teklif açar, paneldeki ürüne, fiyata ve stoğa dokunmaz. İlk gönderimi bekleyen ya da ondan önce kapatılmış mağazada her ürün okuması ve eşleme, mağazadaki stoğu
  ve fiyatı o mağazanın teklifine not eder (`FirstSendObservations.cs`); yukarıdaki iki kontrol ve kartın eski değerleri buna bakar. Firmanın herhangi bir mağazasında ürün okuması sürerken beklenir;
  okuma başarısız olursa bir gün sonra yeniden denenir (`FirstSendPolicy` › `MatchAgain`), iptal edilirse bir daha başlamaz. Bu iş sürerken istenen ürün çekimi
  reddedilmez, arkasında sıraya girer. Eşleşen bir şey çıkmazsa liste okunmuş sayılır: sonradan panelden yayınlanan ürünle ilk gönderim başlar.
- **Öteki firmaların önceden bağlanmış mağazaları** (sahip kararı, 31 Aralık 2026; `ConnectedStoreCatchUp.cs`, saatte bir): yazma anahtarlarına kimsenin
  dokunmadığı etkin mağazada yazmalar yeni mağazadaki gibi açılır ve ilk gönderim `ORDERS`'tan yürür. Sahibinin açtığı ya da kapattığı bir yazma ya da firmada **Tüm Otomatik
  Yazmaları Durdur** varsa hiçbir şey değişmez; siparişleri henüz okunmamış mağaza okununca ele alınır. Kurulumun kendi mağazaları bunun dışındadır.
- Değişecek bir şey yoksa bir saat beklenmez, gönderim açılır. Pazaryeri panele yazma yetkisi vermediyse yazmalar eskisi gibi kapalı kalır (`NewStoreWrites.cs` › `GrantedAsync`).

**Fiyat/stok — otomatik gönderim bütün bağlantılarda açık** (sahip, 30 Kas 2026; öncesinde 30 Eki'den beri kapalıydı).

- (canlı, 2 Ara 2026) 6 pazaryeri bağlantısının hepsinde Fiyat ve Stok Gönderimleri açık; ana anahtar açık.
- Açılırken (yeniden açılırsa da): açıldığı an tüm teklifler "gönderilmiş" sayılır; kapalıyken yapılan değişiklikler geriye dönük **gönderilmez**.
  Açılışta pazaryerinin onayladığı fiyat kaydı silinir (`AutomaticPriceStockWrites.cs` › `MarkCurrentValuesSentAsync`), bu yüzden zamanlanmış
  Stok ve Fiyat Kontrolü açılıştan sonra hiç gitmemiş fiyatı, kapalıyken değişmiş olsun olmasın, ilk kez gidecek fiyat sayar ve pazaryerindekinden
  farklıysa stokla birlikte gönderir; fiyat koruması onu kontrolün pazaryerinde okuduğu fiyatla karşılaştırır, okunmuş fiyat yoksa gönderir
  (`ReconcilePriceGuard.cs` › `FarOff`). Ana anahtar kapatılınca otomatik gönderim de kapanır
  (Shopify hariç); ana anahtarı açmak onu açmaz.
  Açma onayı bunu yazar: açıldığı anda bir şey gönderilmez, ilk zamanlanmış kontrol pazaryerinde farklı olan stok ve fiyatı paneldekine çevirir
  (`integration-helpers.ts` › `automaticWritesBaselineWarning`; `PriceStockSendPolicies.cs` › `AutomaticPriceStockWriteGate`).
- **Teklifsiz bağlı beden — panel fiyatı** (sahip kuralı, 18 Kas 2026: "teklif kaydı yoksa panel fiyatı ve stoğuyla
  gönder; Özel Fiyat açıksa kendi fiyatıyla"). Bir bağlantıda otomatik fiyat/stok yazması açılırken, pazaryeri ilanına bağlı
  ama orada teklifi olmayan aktif bedenlere **panel fiyatıyla teklif açılır** (`FollowsPanelPrice = true`, KDV modelden,
  güvenlik stoğu bağlantı varsayılanı) ve açılan teklif de "gönderilmiş" sayılır: **açılışta pazaryerine hiçbir şey
  gitmez**; bedenin bir sonraki stok ya da fiyat gönderiminde, en geç bütün teklifleri gönderen ilk **Stok ve Fiyat Kontrolü (gece turu)**'nda stokla birlikte geçerli fiyat da gider. Yazması zaten açık bağlantıda aynı işi Entegrasyonlar ›
  Otomatik Dış Yazmalar altındaki **Eksik Teklifleri Aç** yapar (yalnız sahip/yönetici; denetim kaydı
  `CHANNEL_OFFERS_OPENED_AT_PANEL_PRICE`). Panel satış fiyatı yoksa ya da 0'sa, liste fiyatı satıştan küçükse ya da
  KDV boşsa teklif **açılmaz** ve sayı gösterilir. Altı pazaryerinin hepsinde açılır. Trendyol, Hepsiburada ve Shopify'da
  Ürünler'deki Eşleştirmeyi Dene de yalnız bağladığı bedenler için aynısını yapar (`ModelMatchJob.cs`). Aynı üçünde Ürün Eşleme de,
  bağlantının otomatik fiyat/stok yazması açıksa, o çalışmada bağladığı bedenlerin teklifini açar; yazma kapalıysa teklifler açılışta
  açılır (`MappedVariantOffers.cs`). Yazması açık bağlantıda geriye kalan teklifsiz bedeni (kuraldan önce bağlanmış, fiyatı ya da KDV'si sonradan
  girilmiş) 15 dakikalık **Bekleyen Stok ve Fiyat Gönderimi** kendisi tamamlar, kimsenin düğmeye basması gerekmez (sahip kararı, 31 Ara
  2026; `PanelPriceOffers.cs` › `OpenMissingAsync`); bu teklifler de "gönderilmiş" sayılır. Tek istisna: beden
  bağlandıktan sonra panel stoğu değişmişse (satış, sayım) o beden bekliyor açılır ve ilk uygun turda gider, pazaryeri satılmış ürünü satmasın. 50'den çok teklif birden
  açılacaksa bu, mağazanın ilk gönderimi demektir: tur önce Pazaryeri Karşılaştırması ile mağazanın bugünkü fiyatlarını okutur (yazmaz), bitince her
  teklife bilinen son fiyat olarak saklar (gönderim günlüğündeki önceki fiyat). Panel fiyatı bunun yarısından az ya da iki katından fazla olan tek varyant bile varsa
  hiçbiri açılmaz. Okumanın fiyatını göstermediği varyant o okumayla açılmaz; geriye 50 ya da daha az kalırsa sonraki tur onları fiyatsız açar. Bir kez böyle okunmuş
  mağazada az sayıda eksik teklif de en çok bir günlük okumaya bakar. Okuma günde en çok bir kez yapılır, başarısızsa 6 saat sonra yeniden denenir. Uzak fiyat, okunamayan mağaza ya da 50'den çok gösterilmeyen varyant için zil haftada en çok bir kez
  haber verir (`LateOfferPrices.cs`). Yazması kapalı bağlantıda tur teklif açmaz. Bağını
  kopardığın bedene teklif açılmaz (`PanelPriceOffers.cs` › `OpenAsync`, `PanelPriceOfferPolicy.cs` › `OpensOffers`, `AutomaticPriceStockWrites.cs` › `MarkCurrentValuesSentAsync`).
- **Bağı tutulan varyanta gönderim yok** (sahip kararları, 20 ve 21 Ara 2026; `ListingSendHold.cs`, `SaleClosedPriceStock.cs`): fiyat-stok
  gönderiminin her yolu (anlık gönderim, 15 dakikalık Bekleyen Stok ve Fiyat Gönderimi, saatlik ve gece kontrolü, Tam Stok Uzlaştırma,
  teklif yazma modeli, panelden gönderim ve Stok ve Fiyatı Yeniden Gönder) aynı kuralı sorar (`StandardPriceInventoryBuild.cs`). Bütün
  pazaryerlerinde: bağı kara listede okunan ilan. Trendyol'da ayrıca (`PlatformProfile.SendsOnlyConfirmedLinks`, `SaleReasonsNotSent`):
  arşivde okunan ilan ("Trendyol'da Satışa Kapalı (arşivde)"); bağı NOT_FOUND olan ya da son görülmesinden sonra tekil sorguda bulunamayan
  varyant ("Trendyol'da Bulunamadı (son görülme <gün>)"); bağı hiç olmayan, sahibin kaldırdığı (UNLINKED) ya da elle yazılıp henüz
  okunmamış (UNVERIFIED) varyant ("Trendyol'da Eşleşmedi"). Otomatik yollar bu varyantları sessizce atlar; panelden gönderimde satır
  satır bu sözlerle "fiyat ve stok gönderilmez" yazar. Şüpheli (SUSPECT, tek işaret), yalnız stok 0 yüzünden kapalı ve satış durumu
  okunmamış ilan eskisi gibi gider; satışta olan bağlı varyant, platform fiyat kaydı olmasa da panel fiyatıyla gitmeye devam eder.
  Hiçbir şey yazılmaz: sonraki katalog okuması ilanı görüp satışta okuyunca bir sonraki gönderim onu yine taşır (sahibin kaldırdığı bağ
  yalnız onun işlemiyle döner). İstisna: Satışa Aç, arşivdeki ilanın borçlu olduğu fiyat ve stoğu arşivden çıkarmadan önce gönderir
  (`PriceInventoryJobPayload.SaleOpening`). "Ürün bulunamadı" reddi varyant başına salt okunur tekil sorgu kuyruğa koyar (yayını süren
  varyant bu sorguya girmez, onu kendi onay kontrolü sorar: 3.13); panel bunu hiçbir zaman "silindi" diye yazmaz. Neden: 20 Aralık 21:02 UTC gece uzlaştırması Trendyol'a 31 satır
  gönderdi, hepsi "ürün bulunamadı" ile döndü (24'ü sahibin Trendyol'dan kaldırdığı MZ048, 7'si arşivde); bu satırların hiçbiri artık gitmez.
- **Stokla birlikte geçerli fiyat** (sahip kararı, 18 Kas 2026: "stokla beraber fiyatı da gönderelim"): her stok
  gönderiminde (sipariş, elle stok, Excel, iade, uzlaştırma; otomatik ve elle) bütün pazaryerlerinde stokla birlikte o
  pazaryerinin **geçerli fiyatı** da gider; ilk kez gidecek fiyat da (pazaryerinin o kod için hiç onaylamadığı fiyat) onay beklemeden gider
  (sahip kararı, 28 Ara 2026: panel fiyatları ve stokları esastır). Geçerli fiyat: Özel Fiyat açıksa teklifin kendi fiyatı; değilse kayıtlı panel
  fiyatı; kayıtlı panel fiyatı yoksa (18 Kas'ta canlıdaki 3.721 bedenin hepsi) teklifin kayıtlı fiyatı. Fiyat, Trendyol'un
  son onayladığı değerle aynı olsa da gider (pazaryerinde elle değiştirilmiş olabilir; panel kaynaktır). Geçerli fiyat
  boş, 0 ya da liste < satış ise fiyat gitmez: Trendyol, Hepsiburada, Shopify, N11 ve Pazarama'da stok tek başına gider
  ve günlük satırı "Fiyat gönderilmedi…" notunu taşır; PttAVM fiyatsız stok almadığı için satır gönderilmez ve sayılır.
  Trendyol'un 0 TL kuralı geçerli fiyata göre işler: kayıtlı fiyatı 0 olan teklif, kayıtlı panel fiyatı varsa o fiyatla
  gider; yoksa eskisi gibi gönderilmez. **Pazarama istisnası**: Pazarama elindeki değere eşit fiyatı reddeder (bir satır
  bütün partiyi elle incelemeye düşürür), bu yüzden fiyat yalnız son onaylanan (yoksa kayıtlı) değerden farklıysa stokla
  birlikte gider. "Bilinen değer": son onaylanan; yoksa pazaryerinden okunan ya da panel fiyatı kayıtlı fiyatı çekmeden
  önceki fiyat (Doldur ve içe aktarma bunu saklar, yazma açılırken silinmez); böylece Doldur'dan sonraki ilk stok
  hareketinde yeni fiyat Pazarama'ya gider, sonra aynı değer tekrar gönderilmez; günlükte önceki fiyat olarak görünür.
  İçe aktarma, panel fiyatı kayıtlı bedende Özel Fiyat'ı kapalı teklifin kayıtlı fiyatını panel fiyatı tutar, okunan
  fiyatı bilinen değer olarak saklar (fark bir sonraki stok hareketinde gider); Özel Fiyat açıksa teklif pazaryerinin
  fiyatını alır. **Mevcut Ürünleri Güncelle** kapsamında **Fiyatları Güncelle** işaretliyse (onaylı üzerine yazma) mevcut bedenin panel fiyatını o pazaryerinin
  okunan fiyatıyla günceller (0/boş okunan fiyat güncellemez); Özel Fiyat'ı kapalı öbür teklifler yeni panel fiyatına
  çekilir, eski fiyatları bilinen değer olarak kalır, fark her bedenin bir sonraki stok hareketinde gider; çekim fiyat işi
  açmaz. Özel Fiyat açık teklifte yalnız o teklif güncellenir, panel fiyatı değişmez. Onay penceresi bunu söyler. PttAVM yayını ve fiyat-stok gönderimi taban/farkı aynı geçerli fiyat fonksiyonundan hesaplar.
  Shopify fiyatı reddederse stok yine yazılır (`SHOPIFY_STOCK_ONLY_APPLIED`), fiyat sonraki gönderimde
  yeniden denenir. Fiyatı yazıp stoğu reddederse satır reddedilmiş sayılır ve kendiliğinden yeniden gönderilmez, ama yazılan fiyat gönderilmiş
  olarak kaydedilir; Gönderim Günlüğü ve Sorunlar "Fiyat yazıldı, stok reddedildi" yazar (`SHOPIFY_STOCK_REJECTED_PRICE_WRITTEN`). Shopify gönderimi yarıda kesilirse (iş yine de Başarılı biter) kesilen her kod için bir **gönderilmedi** sorun kaydı
  (`PRICE_INVENTORY_NOT_SENT`) açılır ve kesilen kısım otomatik gönderimde bir saat sonra yeniden gider (sahibin kendi gönderimi hemen);
  kayıt, sonraki bir yanıt o kodun stoğunu geçirince kapanır: fiyat reddedilip yalnız stok yazıldığında (`SHOPIFY_STOCK_ONLY_APPLIED`)
  ve teklif barkodu değiştikten sonra yeni kodla gönderildiğinde de (eski koddaki kayıt teklifine bağlı olduğu için) kapanır;
  panel o kod için pazaryerinin en son onayladığı stoğa ve fiyata döndüyse gönderilecek bir şey kalmaz, kaydı 15 dakikalık tarama kapatır
  (onaylanan değer gönderim kararının baktığı yerden, teklifin yazma kaydından okunur; son gönderimin sonucu bilinmiyorsa, iki gönderim çakıştıysa ya da kayıt okunamadıysa uyarı açık kalır; "fiyat yazıldı, stok gönderilmedi" kaydı yalnız stoğa bakar; teklifi silinmiş kayıt da kapanır)
  (`PriceStockLineIssues.cs` › `CloseNotSentAsync`, `CloseEqualNotSentAsync`; `PriceStockSendPolicies.cs` › `AutomaticResendAfter`).
  Bütün pazaryerlerinde bir kodun fiyat-stok ret kaydı, sonraki bir gönderimi pazaryeri kabul edince kapanır; bekletilen bir kısmı olan
  gönderim (fiyatsız giden stok gibi) ret kaydını kapatmaz (`PriceStockLineIssues.cs` › `CloseRefusalsAsync`).
  Gönderilmiş işaretleri kayıtlı teklif fiyatından hesaplanır: yalnız panel fiyatı değişince
  kendiliğinden gönderim olmaz, fiyat bir sonraki stok ya da fiyat gönderimiyle gider. Gönderim günlüğünde önceki
  değerler: aynı kod için onaylanan → yoksa günlükteki son kabul edilen → bilinmiyorsa boş (yanlış göstermek boş
  göstermekten kötü). Yazma açılırken onay penceresi, kapalıyken fiyatı değişmiş ve ilk stok hareketinde ya da Stok ve Fiyat Kontrolü'nde
  fiyatı gidecek teklif sayısını gösterir. Risk: pazaryerinde kampanya için elle değiştirilmiş fiyat, o bedenin ilk stok hareketinde
  panelin fiyatıyla ezilir (`PanelPriceOfferPolicy.cs` › `InForce`; `TrendyolWriteComposers.cs` › `PriceInventoryComposer`).
- **Trendyol fiyatı reddederse stok yine gider** (sahip kararı, 27 Kas 2026; "fiyat stokla birlikte" kuralının tek
  istisnası): Trendyol bir satırı yalnız fiyatı yüzünden reddederse o satırın stoğu da yazılmaz ve her gönderim aynı
  satırı tekrar taşırdı (fazla satış riski). Artık satır, zaten olacak bir sonraki gönderimde (stok hareketi, uzlaştırma,
  panelden gönderim) **yalnız stokla** gider; reddedilen fiyat bekler. İşlem Takibi'nde `TRENDYOL_PRICE_REFUSED` sorunu
  açık kalır ("Stok fiyatsız gönderilmeye devam ediyor; fiyat … değişene kadar gönderilmeyecek"); sorun, reddedilen kodu,
  fiyat işaretini ve iki fiyatı parmak izi olarak tutar (migration yok). Gönderilecek fiyat değişince (panel fiyatı, Özel
  Fiyat, yeni kod) satır yine fiyat+stokla gider; Trendyol bir fiyatı kabul edince sorun kapanır. O varyant için panelden
  tek varyant gönderimi fiyatı yine dener; sorunu elle kapatmak da fiyatı bir kez daha denetir. Varyant, teklif, kod ya da
  bağlantı silinince günlük bakım sorunu kapatır; 30 günlük "eskimiş sorun" kapatması bu sorunu kapatmaz. Eski bir
  gönderimin geç gelen kabulü yeni reddedilen fiyatın işaretini kaldırmaz. Yalnız açıkça fiyata ait ret sayılır: her ret
  nedeni fiyatı anar ve stok, barkod/ürün, onay/arşiv/kilit, sınır/limit/sıklık, "sonra deneyin", hata ya da yetki anmaz; başka her ret bugünkü gibi işler. Bu değişiklik kendiliğinden
  gönderim başlatmaz, otomatik yazma anahtarına dokunmaz (`TrendyolPriceRefusal.cs` › `TrendyolPriceRefusal`; `TrendyolWriteComposers.cs` › `PriceInventoryComposer`; `PriceStockService.cs` › `ReconcileStock`).
- **Panel fiyatı ilk pazaryerinden** (sahip kararı, 18 Kas 2026): bir varyant ilk kez bir pazaryerinden içe aktarılırken
  panel liste ve satış fiyatı o pazaryerinin fiyatıyla kaydedilir (fiyat boş ya da 0 ise yazılmaz); sonraki çekimler
  mevcut panel fiyatını değiştirmez (`PanelPriceOfferPolicy.cs` › `ImportedPanelPrices`). Kayıtlı panel fiyatı olmayan mevcut
  bedenler kendiliğinden doldurulmaz. **Panel Fiyatlarını İlk Pazaryeri Fiyatından Doldur** (Ürünler › Ürünleri İçe /
  Dışa Aktar; yalnız sahip/yönetici): önizleme kaç bedenin hangi pazaryerinden dolacağını, kaçının boş kalacağını (0 TL,
  teklifsiz) ve pazaryeri başına kaç teklifin kayıtlı fiyatının değişeceğini (toplam/ortanca/en büyük fark) gösterir;
  onayda önizlemedeki sayı tutmazsa hiçbir şey yazılmaz. Yalnız boş panel fiyatlarını doldurur, Özel Fiyat'ı kapalı
  teklifleri panel fiyatına çeker (fiyat geçmişi, gönderilmiş işaretleriyle birlikte), pazaryerine hiçbir şey göndermez ve iş
  açmaz; ikinci çalıştırma 0 değişiklik yapar; denetim kaydı `PANEL_PRICES_FILLED_FROM_FIRST_MARKETPLACE`. İçe aktarmanın
  yazdığı panel fiyatı Ürün Hareketleri'ne düşer.
- **Panel fiyatını izleyen teklif**: panel fiyatı sahip tarafından değişince (ürün düzenleyici, Hızlı/Toplu fiyat, Ürün
  Excel'i) Özel Fiyat'ı kapalı tekliflerin fiyatı panel fiyatına çekilir ve yazması açık bağlantıya gider. Özel Fiyat açık
  (`false`) teklif değişmez. Tek kural (sahip kararı, 18 Kas 2026): seçimi hiç kaydedilmemiş (`NULL`) teklif de panel
  fiyatını izler; panel fiyatı ilk kez kaydedildiğinde de çekilir, böylece ekranda görünen = gönderilecek olan. Deploy, açılış, stok değişimi ve taramalar hiçbir teklif fiyatını değiştirmez. Entegrasyonlar'daki satır
  "panel fiyatından farklı N teklif" sayısını gösterir (`GET /connections/{id}/panel-price-offers`).
- **Elle gönderim kapalı değildir**: Yayınla, **Hızlı Güncelle**, **Platformlarda Güncelle** ve toplu **Platformlara
  Güncelle** elle yazma sayılır; yalnız 1. ve 2. kapıya bakar (sahip, 9 Kas 2026; `PriceStockSendPolicies.cs` › `PanelPriceStockSendPolicy`).
- Otomatik açıkken nasıl işler: panel stokta mutlak efendidir, pazaryerine mutlak sayı gider. Bir değişiklik, kendisinden
  sonra başlayan bir sipariş okuması bitene kadar bekler (en çok 10 dk; webhook sağlıklıysa 2 dk), böylece araya düşen
  sipariş önce stoktan düşer (`PriceStockSendPolicies.cs` › `OrderFreshnessGatePolicy`). Stoğu o mağazada 0'a indiren azalış beklemez, hemen gider: 0 hiçbir
  pazaryerinde sayıyı yükseltmez (`OrderFreshnessWait.cs` › `SoldOutAsync`); PttAVM bekler, çünkü oraya ürünün öteki seçenekleri de gidebilir. PttAVM'de varyantlı
  bir ürünün ürün kodu panelde yoksa değişikliği sessizce geçilmez: ürün başına bir sorun kaydı açılır ve değişiklik bekler
  (`PriceStockOfferIssueCodes.PttAvmProductCodeMissing`); ürünü taşıyan ilk gönderim kaydı kapatır.
  Ürün kodunu onay kontrolü açma isteğinden yazar; kodsuz kalan bağa, PttAVM listesi ile panelin başarılı açma isteği
  aynı kodu gösteriyorsa Yayın Kontrolü yazar (`PttAvmCreatedProductCodes.cs`), sonraki geçiş ürünü gönderir. Bir PttAVM
  ürününün iki seçeneği aynı renk ve beden adıyla gidecekse yalnız o ürün istekten çıkar ve sorun kaydı açılır
  (`PTTAVM_VARIANT_NAME_REPEATED`); ad düzelip ürün gönderilince ya da kaydın bağı kesilir, bulunamaz veya reddedilirse kapanır. Gönderilemeyenleri Bekleyen Stok ve Fiyat Gönderimi
  yeniden dener.
- **Bekleyen Stok ve Fiyat Gönderimi** (3 Ara 2026; eski Kısa / Orta / Günlük Stok Uzlaştırması tek akışta): 15 dakikada bir,
  imi geride kalan (gönderilemeyen ya da sonucu belirsiz kalan) stok ve fiyatları bir parti olarak yeniden gönderir.
  Pazaryerinden okuma yapmaz, yalnız panelin gönderim imlerine bakar. İlk kez gidecek fiyatı da gönderir
  (sahip kararı, 28 Ara 2026); boş, 0 ya da kurala uymayan fiyat yine gitmez, stok tek başına gider
  (`PriceStockService.cs` › `ReconcileStock`; `TrendyolWriteComposers.cs` › `PriceInventoryComposer`). **Pazarama**: hiç gitmemiş bir fiyatı son
  derin okuma (en çok 26 saat önce) Pazarama'da aynı görmüşse istek atılmaz, fiyat gönderilmiş sayılır; Pazarama eşit fiyat yüzünden bütün
  isteği reddeder. Okuma başladıktan sonra o teklifin fiyatı gönderildiyse (ya da cevabı o sırada bekleniyorduysa) veya barkodu değiştiyse okuma sayılmaz ve fiyat gider (`TrendyolWriteComposers.cs` › `PazaramaObservedPricesAsync`).
  **Panelden yayınlanan ürünün fiyatı bir daha gönderilmez** (22 Ara 2026): altı pazaryeri de fiyatı yayın isteğinin
  içinde alır; pazaryeri varyantı kabul edip yayına alınca o istekteki satış ve liste fiyatı (PttAVM'de stok hariç, ötekilerde
  stok da) gönderilmiş sayılır, stok yine bir kez olağan yolla gider (`JobProcessing/CreatedOfferPrices.cs`,
  `OfferWriteCreated.cs`). Yazılmayan durumlar, fiyat sonraki otomatik gönderimle gider: reddedilen ya da sonucu bilinmeyen varyant, mağazada
  zaten bulunan barkod, yayından sonra fiyatı panelde değişen varyant, yayından sonra fiyatı gönderilmiş teklif. Pazarama toplu
  sonucunda kabul edilen kodları tek tek saymaz: orada fiyat ancak onay okumasında aynı görünürse yazılır. Hepsiburada aralık dışı ya
  da biçimsiz fiyatı reddetmez, ürünü 0 fiyat ve 0 stokla açar: orada fiyat, ürün doğrulama taraması ilanı aynı fiyatla
  gösterince yazılır; varyant o taramadan önce yayında sayılmış olsa da (takip numarasıyla ya da beş dakikalık bakım geçişiyle) böyledir. Taramada
  fiyat 0, başka ya da boşsa yazılmaz, sonraki tarama yeniden bakar. Ürün aktarımı hiçbir fiyatı gönderilmiş saymaz (`VariantLinkBookkeeping.cs` › `MarkVariantLinksSeen`, `OwnCreatedListingLinks.cs`). PttAVM'de kanıt model
  ailesinin yanıtıdır: tek satırlık sonuç bütün renk ve bedenler için sayılır. Teklifin kaydı ile yazma modelinin satırı birlikte
  yazılır; biri yazılamazsa ikisi de yazılmaz ve fiyat sonraki otomatik gönderimle gider.
- **Stok ve Fiyat Kontrolü (gece turu)** (sahip, 30 Kas – 2 Ara 2026): bağlantının ACTIVE ve taslak olmayan **bütün**
  tekliflerinin stoğunu, imlerine bakmadan, geçerli fiyatla birlikte gönderir; turlar hâlinde (her tur bir
  `STOCK_RECONCILIATION` işi, İşlem Takibi'nde "Stok ve Fiyat Kontrolü Turu") normal fiyat-stok gönderim hattından
  geçer. Veri Eşitleme › Stok ve Fiyat Kontrolü (gece turu) satırından elle başlatılır ya da her gece zamanlanır (İstanbul
  saatiyle 01:10 Trendyol, 01:25 Hepsiburada, 01:40 N11, 01:55 Pazarama, 02:10 PttAVM, 02:25 Shopify). Zamanlanmış
  çalışma ilk kez gidecek fiyatı da gönderir. **Fiyat koruması** (sahip, 2 Ocak 2027) kaç fiyatın değiştiğine değil her fiyatın farkına bakar: toplu fiyat değişikliğini kontrol
  kendisi gönderir. Panel fiyatı, kontrolün pazaryerinde okuduğu fiyatın (okunmadıysa pazaryerinin son onayladığı fiyatın) yarısından az ya da iki katından çoksa, ya da sıfırsa
  kontrol yalnız o fiyatı göndermez; stoğu ve öteki fiyatlar gider, zil ürünü iki fiyatıyla yazar (**Fiyat Farkı Çok Büyük, Kontrol Edin**; aynı fiyat için bir kez, yeni eklenen ayrıca). Koruma yalnız kontrolün kendi gönderimindedir:
  seçeneğin stoğu değişince (satış, sayım) o gönderim geçerli fiyatı da taşır, yani yanlış bir fiyat beklemeden düzeltilmelidir. Liste fiyatı da onu alan
  pazaryerlerinde aynı ölçüye girer; PttAVM'de stok fiyatsız gitmediği için kontrol ürünün tamamını göndermez. Gönderimden hemen önce yeniden bakılır. Durdur, Devam Et, Çalışmayı Bitir; gönderilemeyen kalırsa
  **Eksik Bitti** ve **Eksikleri Gönder** (`ReconcilePriceGuard.cs` › `HoldPlanAsync`, `HoldAtSendAsync`; `PriceStockService.FullStockReconcile.cs` › `FullStockChainAsync`; saatler `FullStockReconcileContracts.cs` › `DefaultTime`, ölçü `AbsurdPrice`).
- **Pazaryerinde bulunamayan seçenek** (sahip, 25 Ara 2026): gece turu önce pazaryerinin listesini okuyorsa (**Gölge** ve **Yalnız Farkı
  Gönder**), art arda iki güvenilir gece okumasında görülmeyen bağlı seçenek bulunamadı sayılır. İlk gece bilinmiyor sayılır ve gönderilir;
  ikinci geceden başlayarak stok ve fiyat gitmez, zil haber verir. İki okuma arasında en az 12 saat olmalıdır; aradaki bir gece seçeneği
  görürse ya da okuması güvenilir değilse sayım baştan başlar (`FullStockReconcileNotListed.cs` › `JudgeAsync`). **PttAVM** ürünü bütün
  aldığı için gönderim sürer; bulunamayan seçenek yalnız bildirilir. Gecenin özet satırı "pazaryerinde bulunamayan 27 seçeneğe
  gönderilmedi" (PttAVM'de "pazaryerinde bulunamayan 27 seçenek") yazar, hangileri olduğu Stok ve Fiyat Kontrolü penceresindeki
  **Pazaryerinde Bulunamayan Seçenekler** listesindedir. Zil küme değişince haber verir, aynı küme her gece yeniden çalmaz
  (`FullStockReconcileNotListed.cs` › `NotifyAsync`). Bu seçenekler Kapanmayan Fark'a sayılmaz.
- **Bulunamadı sayılmayanlar**: okuma başarısız ya da yarımsa, liste okuma sırasında kaydıysa, pazaryerinin bir sayfası eksik geldiyse
  (okunamayan ürün, PttAVM'nin alınamayan varyant listesi) veya liste son 7 günün en büyük güvenilir okumasından %10'dan fazla kısaysa
  hiçbir seçenek bulunamadı sayılmaz. Panelde gönderimi, onayı ya da reddi süren ilan da sayılmaz: bu okuma yalnız onaylı ilanları
  ister. Bunlar bilinmiyor kalır ve gönderilir. **Tam Gönderim** listeyi okumadığı için bulunamayanı ayıramaz. Saatlik tur bulunamayan
  seçeneğe göndermez; stok ya da fiyat değişince yapılan anlık gönderim bu kuralın dışındadır. Saatlik turun **İlanı Yok** sayısı bağlı
  ilanı olmayan teklifleri de sayar, gecenin Pazaryerinde Bulunamayan sayısı saymaz; iki sayı bu yüzden farklı çıkar.
- **Kanıtlanamayan teklif**: kanıt okuması bitti ama ürünü pazaryerinin listesinde görmediyse nedeni "Kanıtlanamadı: ürün pazaryeri
  listesinde yok" yazar ve gecenin özet satırı kaç tanesinin böyle olduğunu söyler; ürün listede olup değeri okunamadıysa "kanıt
  okumasında değer yok" yazar (`NightlyReconcilePolicy.cs` › `NotProvenNotListed`). Hiçbiri Kapanmayan Fark'a sayılmaz.
- **Kapanmayan fark** (Sorunlar › Gece Kontrolünde Kapanmayan Fark, bağlantı başına tek kayıt): okumanın gördüğü ama kapanmayan farklar üst üste
  iki gece sürerse açılır; pazaryeri başka değer gösteriyorsa, reddettiyse, sonucu belirsizse, parti gitmediyse ya da teklif gönderime
  alınamadıysa sayılır (`NightlyReconcilePolicy.cs` › `CountsAsProblem`). Özeti gecenin açık bıraktığı ilk üç model kodunu yazar,
  fazlasını sayar (`FullStockReconcileIssues.cs` › `OpenModelsAsync`). Farkı okuyup kapandığını gören gece, elle
  başlatılan Gölge ya da Yalnız Farkı Gönder kontrolü ya da açık fark bulmayan saatlik tur kaydı kapatır. Elle başlatılan kontrol bağlantının bütün
  listesini okuduysa kapatır; kayıt açmaz, sayısını değiştirmez (`FullStockReconcileIssues.cs` › `CloseByManualAsync`). Pazaryerini okuyan bir kontrol
  zamanlanmamışsa (Kapalı ya da saatlik turu olmayan Tam Gönderim) kaydın özeti farkın artık kontrol edilmediğini, en son ne zaman bakıldığını ve ne
  yapılacağını yazar; okuyan bir yöntem zamanlanınca bu not kalkar. Dış yazma ya da otomatik
  fiyat-stok yazması kapalıysa Gölge gecesi de başlamaz; özet o zaman kontrolün neden çalışamadığını yazar, yazma açılınca günlük bakım notu
  kaldırır (`FullStockReconcileIssues.cs` › `WithScheduleAsync`). Yöntemi Tam Gönderim'e almak, Tam Gönderim gecesi ya da kaydın yaşı kapatmaz: gönderip geri okumayan
  gece farkın kapandığını bilemez (`OperationalIssueRetentionService.cs` › `ResolveStaleAsync`). Saatlik turun okuyamadığı bir teklif (mağazada ilanı yok, yanıtta stok yok) kaydı ancak gecenin
  saydığı farklardansa açık tutar; kapanan kaydın özeti ilanı olmayanları okunamayanlardan ayrı yazar (`FullStockReconcileIssues.cs` › `CloseByHourlyAsync`). Farkı **okuyamayan gece kapatmaz**, kayıt "okunamadı, kapandığı bilinmiyor" diyerek açık kalır,
  kaç gece sürerse sürsün. Gece satırları ve kontrollerin okuma özetleri (her saat çalışan kontrolünkiler de) 30 gün saklanır
  (`MarketplaceComparisonRetention.cs` › `NightlyDefault`): satırları silinmiş farkın hangi varyantta olduğu bilinmez, yalnız sayısı taşınır; o fark
  kapansa bile hiç okunamayan başka varyant varken kayıt açık kalabilir (`FullStockReconcileIssues.cs` › `UnansweredAsync`). Gece ve saatlik tur,
  gördüğü farkı teklifin kendisi gönderilemediği için gönderemezse
  (fiyat, para birimi, eksik kod) o teklifin **Gönderilemeyen Teklif** kaydını da hemen açar; teklifi taşıyan ilk gönderim kapatır
  (`FullStockReconcileRuns.cs` › `RecordRefusedAsync`).
- **PttAVM "değişiklik yok" derse**: gönderim kabul edilmiş sayılır ve bu yüzden yeniden gönderilmez, ama gönderilen değer PttAVM'de bilinen son
  değerden farklıysa satır **Doğrulanmadı** görünür; nedeni iki değeri ve PttAVM'nin yanıtını yazar. Bilinen son değer, son okumanınki ya da o okuma
  başladıktan sonra bu yanıt olmadan kabul edilen gönderiminkidir; okuma da gönderim de yoksa son onaylanan değerdir. Yanıtı gelmeden yenisiyle
  değişen gönderim (Yeni Sürüm Geldi) PttAVM değeri aldıysa kanıttır, "değişiklik yok" dediyse değildir; yanıtı saklanmamış eski satırdan sonra
  PttAVM'deki değer bilinmez, satır Doğrulanmadı sayılmaz. Arada PttAVM siparişi, iptali ya da iadesiyle değişmiş stok farklı sayılmaz
  (`PttAvmUnprovenAnswers.cs` › `NotesAsync`). İki yanıt daha Doğrulanmadı görünür: PttAVM aynı fiyatı daha önce kabul etmiş ama ondan sonraki okuma
  başka fiyat göstermişse yeniden "güncellendi" demesi (`PttAvmUnprovenAnswers.cs` › `ShownOtherwiseAsync`; ilk kez gönderilen fiyat böyle sayılmaz)
  ve yanıtın ürünün kilitli olduğunu söylemesi (`PttAvmPriceInventory.cs` › `SaysLocked`). Satır PttAVM'nin kendi sözünü de yazar. Doğrulanmadı, "alındı, doğrulanmadı" demektir: gönderim kayıtlarının özetinde ve işin ayrıntısında
  ne başarılı ne sorunlu sayılır, kendi sayısı ve süzgeci vardır (`PriceStockSendLogContracts.cs` › `Unconfirmed`); Gidenler ve Değişenler'de Kabul
  Edilen'e girer. Sorun kaydı açılmaz; farkı okuyan gece açar.
- **Saatlik tur** (sahip planı 5 Ara 2026; isteğe bağlı): Stok ve Fiyat Kontrolü satırının Zamanlama'sı Saatte Bir, 2 Saatte Bir ya
  da 4 Saatte Bir seçilirse seçilen saatteki tur günün derin kontrolü olarak kalır, aradakiler **Saatlik Tur**'dur; derin kontrol
  saatinde başlayamazsa (worker kapalıysa) iki saat içinde yine başlar (`FullStockReconcileContracts.cs` › `DueSlot`). PttAVM'de stoğu
  okunamadığı için sunucu bunu reddeder. Saatlik tur pazaryerini okur ve panelle karşılaştırır. **Gölge (Yalnız Ölç)** (varsayılan)
  hiçbir şey göndermez, yalnız ne göndereceğini kaydeder; **Yalnız Farkı Gönder** güvenle gidebilecek farkları normal gönderim
  hattından gönderir, ayrı kanıt okuması yapmaz. Aynı değer üst üste üç kez gönderilip yansımazsa ya da pazaryeri reddederse saatlik tur o teklifi
  bırakır (**Pazaryeri Farklı Gösteriyor**); yarıda kesilen ya da yüklemesi başarısız olan gönderim ret sayılmaz, diziyi ne artırır ne bozar; günün derin kontrolü günde bir dener, paneldeki stok ya da fiyat değişince saatlik tur
  yeniden gönderir (`HourlyReconcilePolicy.cs` › `NotReflectedStreak`). Kontrol kapatılıp yeniden açılınca kapatmadan önceki zamanlama ve saatlik
  yöntem geri gelir; ikisi sunucuda saklandığı için hangi cihazdan açıldığı fark etmez (`FullStockReconcileService.cs` › `SetScheduleAsync`;
  `full-stock-reconcile.ts` › `reopenedSchedule`). Saklanmış zamanlaması olmayan kapalı kontrol Günde Bir açılır. Turun özetinde ilanı olmayan teklifler (**İlanı Yok**: bütün liste güvenilir biçimde okundu ve bağlı ilan görülmedi, ya da teklifin
  bu mağazada bağlı ilanı yok) okunamayanlardan (**Okunamadı**: ilan var ya da olabilir, değeri okunamadı) ayrı sayılır; ikisi de saatlik turda
  gönderilmez. Okunan ilan sayısı son güvenilir okumaya göre çok düştüğü için duran turda görülmeyen bağlı ilan İlanı Yok değil
  Okunamadı sayılır; liste okuma sırasında kaydıysa ya da pazaryerinin bir sayfası eksik geldiyse de öyle (`MarketplaceComparisonJob.cs`).
  Panelde gönderimi, onayı ya da reddi süren bağlı ilan görülmezse saatlik tur onu yine İlanı Yok sayar (gece turu saymaz). Bu ayrımdan önceki turlarda İlanı Yok "—" görünür, Okunamadı ikisinin toplamıdır (`HourlyNotListed.cs` › `UnlinkedAsync`;
  `HourlyReconcilePolicy.cs` › `Decide`). Okuma bir öncekinden belirgin biçimde az ilan görürse ya da **stok** farkı sayısı sınırı
  aşarsa (varsayılan: en çok 100 teklif ya da %2, en az 10) hiçbir şey gönderilmez; fiyat farkı sayıya girmez, her biri fiyat korumasından geçer. Değişikliği hâlâ kuyrukta
  bekleyen fiyat farkı ikinci kez gönderilmez ve uyarı açmaz; yanında stok farkı varsa stok beklemeden gider, satırı aynı fiyatı taşır (`ReconcilePriceGuard.cs` › `QueuedPrices`); art arda üç başarısız tur "art arda başarısız"
  sorun kaydı açar. **Fark Sınırında Duran Kontrol** (Sorunlar, bağlantı başına tek kayıt; yalnız **Yalnız Farkı Gönder** turunda): fark sınırını
  aşan tur gönderimsiz biter ve ilk duruşta zil ile telefon bir kez haber verir. Kayıt kaç teklifte stok farkı bulunduğunu, tavanı ve yolu yazar: fark
  gerçekse **Şimdi Çalıştır** ile **Yalnız Farkı Gönder** başlatılır (elle başlatılan çalışmada fark sınırı yoktur; fiyat koruması
  yine geçerlidir). Duruş sürerken yeniden çalmaz, sayısı güncellenir; tavanın altındaki ilk tur
  kapatır. 24 saat içinde yeniden açılırsa kayıt açılır, zil çalmaz (`ReconcileCaps.cs` › `JudgeAsync`; `OperationalIssueSync.cs` ›
  `SyncReconcileCapsAsync`; `OperationalIssueAlerts.cs` › `Cooldown`). Okuma süresi 10 dk (Hepsiburada 20 dk). **"Aynı" çıkan ilanlar satır olarak yazılmaz**: okuma bunları sayfa başına tek
  kompakt kayıtta tutar (defter, `catalog.marketplace_comparison_same_pages`); ikinci ilan, Pazaryerinde Yok, sayımlar, farkların
  planı ve önceki turun yargısı iki kaynağı birlikte okur. Plan kaydedilip evre okumadan çıkınca defter silinir, yalnız sayısı okumada
  ve çalışmada kalır; Pazaryeri Karşılaştırması'nda o okumanın **Aynı** çipi "yalnız sayısı saklanır" der, satır listelemez. Derin
  (gece) okuma bütün satırları tutar. `MarketplaceSync:FullStockReconcile:Hourly:KeepSameRows=true` eski davranışı (satır olarak
  tutma) geri getirir (`FullStockReconcileHourly.cs` › `DropSameRowsAsync`; `MarketplaceComparisonSameLedger.cs` › `MarketplaceComparisonSameLedger`;
  `HourlyReconcilePolicy.cs` › `HourlyReconcilePolicy`; `marketplace-comparison.ts` › `outcomeChips`).
- **Günlük Stok ve Fiyat Özeti**: saatlik turun gönderip kapattığı farklar her sabah **08:30**'da (İstanbul; gece kontrolleri, 03:00-06:00 ilan
  kontrolü ve 05:30 yedeği bitmiş olur) tek bildirimle anlatılır (zil ve telefon): "Dün (23 Aralık) 37 fark gönderildi ve kapandı, 2 fark kapanmadı."
  Ayrıntı'da mağaza mağaza sayılar vardır. Sayı yoksa bildirim yok; worker öğlene (12:00) kadar kapalıysa o gün atlanır. Yalnız rapordur,
  hiçbir şey göndermez. Günde bir tane olduğu için sorun ve iş uyarılarının günlük payından düşmez.
  - **Gönderildi ve kapandı**: turun gönderdiği ve o gün (00:00-24:00) sonraki okumada kapandığı görülen fark (`CLOSED`, `CLOSED_PANEL_MOVED`).
    Aynı beden günde iki kez farklı çıkıp kapandıysa iki fark sayılır.
  - **Kapanmadı**: o günkü son yargısı "kapanmadı" olan (**Kapanmayan fark** ile aynı kural) ya da üç kez gönderilip yansımadığı ya da reddedildiği için saatlik
    gönderimi durdurulan ve günün son güvenilir okumasında hâlâ duran teklif.
  - İki sayıya da girmeyen: doğrulama ya da fiyat onayı bekleyen, sonucu okunmayan (derin kontrolden hemen önceki turun gönderdikleri
    dahil), yargılanan bir gönderim olmadan kaybolan fark, derin kontrolün kendi farkları ve fark sınırında duran turun beklettiği farklar
    (`BREAKER_HELD`). O gün başka sayı yoksa özet gelmez; durumu **Fark Sınırında Duran Kontrol** kaydı anlatır.
  (`ReconcileDigestPolicy.cs` › `DayDue`; `ReconcileDigestNotices.cs` › `StoresAsync`; `WorkerUpkeepLoops.cs` › `RunIssueSyncAsync`).
- **Duraklayan kontrol sonraki kontrolleri kilitlemez**: bir bağlantıda aynı anda tek açık çalışma olabilir (sürüyor ya da
  duraklatıldı); açık çalışma varken zamanı gelen kontrol atlanır. Panelin başlattığı bir çalışma (zamanlama, yeni mağazanın ilk gönderimi,
  Hemen Başlat ile başlatılan da; yeniden açılan firmanın gönderimi) kendiliğinden duraklarsa (partinin
  yarısından fazlası reddedildi ya da belirsiz kaldı, parti gönderilemedi) sahip 2 saat içinde Devam Et ya da Çalışmayı Bitir demezse
  çalışma kendiliğinden kapanır (**İptal Edildi**, duraklama nedeni korunur) ve sıradaki kontrol başlar
  (`MarketplaceSync:FullStockReconcile:Hourly:StuckMinutes`, varsayılan 120 dakika). Kapatma hiçbir şey göndermez; kalanı sıradaki günlük kontrol gönderir. Sahibin başlattığı ya da
  Durdur ile durdurduğu ya da Devam Et dediği derin çalışma onu bekler; o sürede kontroller atlanır. Saatlik tur, Devam Et denmiş olsa da
  duraklı ya da sürüyor halde aynı sürenin sonunda kapanır. **Eksik Bitti** bitmiş bir
  çalışmadır, hiçbir kontrolü engellemez (`FullStockReconcileRuns.cs` › `StuckRule`, `StartedByPanel`).
- **Duran Stok ve Fiyat Kontrolü** (Sorunlar, bağlantı başına tek kayıt): çalışma kendiliğinden duraklayınca ya da kapatılınca hemen; hangi
  nedenle olursa olsun zamanlaması açık bağlantıda kontrol eşik süresince tamamlanmayınca da açılır (saatlik 4, 2 saatte bir 6, 4 saatte bir
  12, günlük 30 saat, haftalık 7 gün 6 saat). Sonraki tamamlanan kontrol kaydı kapatır; yazması ya da zamanlaması kapatılan bağlantının kaydı
  çözüldü sayılmadan kapanır (`ReconcileStallPolicy.cs` › `ReconcileStallPolicy`; `ReconcileStalls.cs` › `ReconcileStalls`;
  `OperationalIssueSync.cs` › `SyncReconcileStallsAsync`).
- **Liste kayması ve "Okunamadı"** (9 Ara 2026): Hepsiburada ilanları sıra numarasıyla sayfalanır (sıralama ya da imleç yok); 8 Aralık'ta
  bir ilan iki kez okunup komşusu hiç okunmadığı için bağlı bir varyant "Pazaryerinde Yok" göründü. Bir okumada aynı
  `hepsiburadaSku` ikinci kez gelirse düşürülür; sıra numarasıyla okunan her pazaryerinde (Hepsiburada, n11, Trendyol, PttAVM) tekrar
  gelen ilan, sayfalar arasında değişen toplam ya da eksik gelen sayfa (okunamayan ürün, alınamayan PttAVM varyant listesi), okumanın `ListShifts` sayacına (karşılaştırma okuması kaydında; ekranda sayaç yok) yazılır. Sayı 0'ın üstündeyse
  okumanın görmediği bağlı varyant "Pazaryerinde Yok" değil **Okunamadı** olur ("Okunamadı: pazaryeri listesi okuma sırasında
  kaydı ya da eksik geldi…" notuyla). Derin (gece) tur gönderir (`UNREADABLE_SENT`), saatlik tur
  tutar (`HOURLY_UNREADABLE_HELD`), kanıt okuması kanıtlanmamış sayar. Okumanın hatası boş kalır, ek pazaryeri isteği yapılmaz
  (`MarketplaceComparisonPolicy.cs` › `ListShifted`; `MarketplaceComparisonJob.cs` › `ListShifts`).
- **Trendyol'da ilan barkoddur** (9 Ara 2026): Trendyol tek `variantId` altında 2-53 barkod listeler (canlıda 18 variantId, 198 fazla satır;
  bağlı olan dışındakilerin hepsi panelce bilinmez). Bağlantının barkodundan farklı bir barkodlu ilan artık o varyantın ikinci ilanı
  değil, ayrı ilandır: Karşılaştırma'da **Panelde Eşleşme Yok** görünür (stoğu varsa işaretlenir). Bağlı varyantın satış durumu da kendi
  barkodundan okunur. Gönderimler değişmedi (bağlantının barkoduna gider) (`MarketplaceComparisonJob.cs` › `Match`;
  `ListingSaleStateReads.cs` › `ListingSaleStateReads`).
- **Stok farkının yanındaki not** (Pazaryeri Karşılaştırması): "Fiyat-stok gönderimi yolda" yalnız o teklifin stoğu süren bir işte gidiyorsa,
  "Panel stoğu değişti, gönderim bekliyor" sıradaki gönderimi bekliyorsa yazar. Teklifin açık bir Gönderilemeyen Teklif kaydı varsa (kodu eksik
  PttAVM ürününde bütün bedenlerinde) "Bu teklif gönderilemiyor, nedeni Sorunlar'da" yazar (`MarketplaceComparisonJob.cs` › `NoteStockDifferences`).
- **Panelin stok göndermediği ilanda fazla stok**: panelde satış fiyatı olmadığı için teklifi açılmamış ya da teklifi duraklatılmış bir ilan
  o okumada satışta görünür ve pazaryerindeki stoğu panelinkinden fazlaysa, bütün kataloğu okuyan karşılaştırma (saatlik/gece okuması da) o ilan için bir
  **Gönderilemeyen Teklif** kaydı açar: iki stoğu, nedeni ve ne yapılacağını yazar. Kayıt ilan başına bir kez açılır; her okumada yeniden açılmaz.
  İlan satıştan ya da pazaryerinden kalkınca, stok farkı bitince ya da teklif etkinleşince sonraki böyle okumada kendiliğinden kapanır; ilanı ya da
  stoğu okunamayan kayıt açık kalır. Mağazanın otomatik gönderimi kapalıyken yeni kayıt açılmaz; açık olan, sonraki bütün katalog okumasına kadar
  durur. **Sorun Yok** denince ilanın kodu değişmedikçe yeniden açılmaz. Panelden satışa kapatılan, panelde arşivlenmiş ya da eşleşmesi olmayan,
  pazaryeri stoğu panelinkini aşmayan ilan için kayıt açılmaz; PttAVM'nin karşılaştırma okuması satış durumunu yazmadığından orada da açılmaz.
  Hiçbir şey gönderilmez, teklif açılmaz (`UnsentOversellNotices.cs` › `ApplyAsync`).
- **Karşılaştırma okuması satış durumunu da yazar** (19 Ara 2026): Trendyol, Hepsiburada, N11, Pazarama ve Shopify'da Pazaryeri
  Karşılaştırması ve Stok ve Fiyat Kontrolü'nün saatlik/gece okuması, sayfada adı geçen bağlı varyantların satış durumunu gece
  doğrulamasıyla aynı kuralla kaydeder; bağlantının sağlığına, görülme zamanına ve gönderimlere dokunmaz. Önce gün içinde
  yayınlanan ürün (canlı 18 Ara: MZ048, Hepsiburada) gece doğrulamasına kadar "bilinmiyor" kalıyordu. PttAVM (modelin durumu)
  yazmaz. Shopify'da ürün etkin (ACTIVE) ve Online Store kanalında yayındaysa satışta, taslak ya da arşivdeyse kapalıdır; etkin
  ama Online Store'da yayında olmayan ürün bilinmiyor kalır, başka bir kanal satıyor olabilir (`ShopifyCatalogSaleState.cs`;
  `PlatformProfile.ListsVariantSaleState`; `VariantLinkBookkeeping.cs` › `RecordSaleStatesOnly`).
  **En yeni okuma kazanır**: okuma zamanı sayfanın istendiği andır; bağlantının son okumasından ya da sahibin son satış
  isteğinden (`PanelSaleRequestedAt`) önce istenmiş sayfa o bağlantıya yazmaz. Durum bildirmeyen ya da eşleşmeleri çelişen okuma
  bilinen durumu silmez (gece doğrulaması ve satış durumu işinin geri okuması da aynı kuralla yazar;
  `VariantLinkBookkeeping.cs` › `RecordVariantSaleStates`).
- Platform sınırları: Trendyol aynı isteği 15 dk tekrar kabul etmez, barkod başına stok ≤20.000; Hepsiburada sonuçta yalnız
  reddedilen SKU'ları sayar; N11'de `listPrice ≥ salePrice`, n11depom SKU'su yalnız fiyat alır; Pazarama mevcut değere eşit
  fiyat/stoğu reddeder, %70+ indirim onaya düşer; PttAVM aynı istek 5 dk tekrar edilemez.

**Ürün yayınlama/güncelleme** (ayrıntı 3.13):

- Trendyol: oluşturma v2; onaylı ürün içerik, varyant ve teslimat güncellemeleri ayrı (null gönderilmez: null alanı
  siler); onay bekleyen ürün bütün olarak; toplu sonuç 2 dk'da bir 10 dk, sonra 5/15/30 dk, 4 saatte durur
  (`.claude/skills/marketplace-docs/trendyol.md` › "Quirks").
- Hepsiburada: her varyant ayrı ilan, `VaryantGroupID` ile gruplanır.
- N11: aynı model kodu tek ürün. Pazarama: `groupCode` ile tek ürün.
- PttAVM: onay adımı yok; **varyant listesi olmadan gönderim tüm varyantları siler** (`.claude/skills/marketplace-docs/pttavm.md` › "Quirks").
  PttAVM ürünü listeleyip hiç varyantını vermezse ne güncelleme ne de yeni varyant ekleyen yayın gider; iş nedeniyle reddedilir
  (`PttAvmProductUpdate.cs` › `UnreadOnCreate`).
- Shopify: her seferinde tüm varyant listesi gider (listede olmayanı siler).
- Panelin ürün kartı kazanır; profili olmayan kart için **Platformlarda Güncelle** reddedilir, önce ürün çekimi gerekir.

**Kargo, etiket, paket işlemleri** (Manuel Dış Yazmalar):

| | Etiket | Paket/kargo yazma | İade kararı |
|---|---|---|---|
| Trendyol | Ortak etiket (ZPL) | durum, tedarik edilemedi, takip, kargo değiştir, böl | satır bazında onay/ret |
| Hepsiburada | ZPL/PDF/PNG/JPG (SIT'te yok) | paketle, aç, kargo değiştir; satıcı iptali günde ≤100 | kabul / ön onay / ret, talep bütün olarak |
| N11 | yok | işleme alma, böl/birleştir | onay; ret için geri gönderim kargo bilgisi |
| Pazarama | yok (anlaşmalı kargo kodu PZ…) | kalem durumu, paket böl, iptal talebi kararı | onay/ret |
| PttAVM | yok | yok | yok (iade servisi yok) |
| Shopify | yok | takip bilgisi | iade bütün olarak onay/ret |

## 2.6 Webhook (anlık bildirim)
_Son doğrulama: 9 Aralık 2026._

- Yalnız Trendyol, Hepsiburada, Shopify. Adres `POST|PUT /api/v1/hooks/{bağlantı}/{route-token}[/…]`
  (`MarketplaceEndpoints.cs` › `ReceiveWebhook`); bağlantı `ACTIVE`/`VERIFIED` olmalı (`MarketplaceWebhookService.cs` › `ReceiveAsync`).
- Trendyol: aboneliği panel kendisi açar (tüm durumlar); satıcı başına en çok 15, URL'de "Trendyol" geçemez; yalnız sipariş
  paketi taşır, iade taşımaz.
- Hepsiburada: panel bilgileri üretir, satıcı Hepsiburada'ya iletir; şifre yalnız o an gösterilir. "Önceki Tanımı Geri
  Yükle" ve "Test Mağazasının Tanımını Kullan" var (`IntegrationPages.tsx` › `InstantNotificationsPanel`). Sipariş **ve** iade olaylarını taşır.
- Sınırlar: bağlantı başına dakikada 1200, gönderen ağ başına 4800 (`WebhookRateLimits.cs` › `PerConnectionPerMinute`, `PerAddressPerMinute`).
- Başka satıcıya ait teslimat 200 ile cevaplanır, kaydedilir, işlenmez (`WEBHOOK_MERCHANT_MISMATCH`). Aynı teslimat ikinci
  kez gelirse yeni iş açılmaz (`MarketplaceWebhookService.cs` › `ReceiveAsync`).
- Trendyol başarısız teslimatlar yüzünden webhook'u pasif yapabilir; Worker açılıştan 1 dk sonra ve saatte bir pasif
  webhook'ları yeniden etkinleştirir (`WorkerUpkeepLoops.cs` › `RunWebhookUpkeepAsync`). Webhook Trendyol'un listesinde hiç yoksa panel
  kendiliğinden yenisini açmaz; bağlantının sorunlarına "bulunamadı, kapatıp yeniden açın" yazar (`WebhookPendingNotes.cs` › `ListedAsync`).
- **Yeni Trendyol mağazası** webhook'uyla birlikte açılır: mağaza etkinleşirken dış yazması açıksa ve hiç webhook'u olmadıysa panel **Webhook'u Aç**'ın
  çağrısını kendisi yapar (`NewStoreWebhook.cs`). Trendyol kabul etmezse mağaza yine açılır, siparişler düzenli okunur; nedeni Webhook bölümünde ve bağlantının
  sorunlarında yazar, panel saatte bir yeniden dener, **Webhook'u Aç** düğmesi durur. Sahibinin kapattığı webhook yeniden açılmaz. Öteki firmaların
  31 Aralık 2026'dan önce bağlanmış, yazması açık ve hiç webhook'u olmamış Trendyol mağazasında da panel açar (`ConnectedStoreCatchUp.cs`). Hepsiburada ve Shopify'da,
  test ortamında ve kurulumun kendi mağazalarında webhook'u sahibi açar (`NewStoreWebhook.cs` › `AskAsync`, `WaitsAsync`).
- **Webhook'u Kapat**: siparişler zamanlanmış okumayla gelmeye devam eder.
- **Bağlantıyı Pasife Al** (sahip kararı, 13 Kas 2026): **Trendyol ve Shopify**'da dış yazma açıksa açık webhook'u pazaryerinde de kapatır
  (**Webhook'u Kapat**'ın çağrısıyla) ve kapatılan tanımı `PAUSED` olarak saklar; **Bağlantıyı Aktifleştir** webhook'u
  (**Webhook'u Aç**'ın çağrısıyla; Shopify'da aynı imza anahtarıyla) yeniden açar. Dış yazma
  kapalıysa ikisi de pazaryerine gitmez: kayıt orada olduğu gibi kalır, pasifken gelen bildirimler işlenmez, ekran notla uyarır.
  Etkinleştirme açılışı her durumda aradaki siparişleri okur. **Hepsiburada**'da kayıt elle yapıldığı için panelden kapatılmaz: pasifken gelen bildirimler işlenmez, bağlantı
  aktifleşince yeniden alınır; pencere bunu söyler (`InstantNotificationService.cs` › `PauseForInactiveConnectionAsync`, `ResumeAfterActivationAsync`;
  `MarketplaceConnectionService.cs` › `ConnectionWebhookAsync`; pencere metni `integration-helpers.ts` › `disconnectDialogDescription`). Kapatma ya da açma pazaryerinde
  başarısız olursa bağlantı değişikliği yine yapılır, ekran notla uyarır ("Webhook'u Kapat/Aç'a basın") ve Worker kaydı
  saatte bir yeniden dener; bağlantı durumu değişirse kayıt kapanır (`InstantNotificationService.cs` › `RetryConnectionWebhooksAsync`; `WorkerUpkeepLoops.cs` › `RunWebhookUpkeepAsync`;
  `MarketplaceConnectionContracts.cs` › `WebhookNotice`). Bildirimin başlığı bağlantının gerçek durumundan ve `WebhookNoticeCode`'dan
  gelir (`integration-helpers.ts` › `connectionActiveFeedback`).
- **Bağlantıyı Sil** ise silmeden önce Trendyol ve Shopify aboneliğini aynı **Webhook'u Kapat** çağrısıyla kapatır;
  çağrı olmazsa silme yine yapılır ve "webhook kaydını pazaryeri tarafında silin" notu gösterilir; Hepsiburada'da kayıt
  elle yapıldığı için panelden kaldırılamaz, notu aynı şekilde söyler (`OperationalDataMaintenanceService.cs` ›
  `CloseMarketplaceWebhookAsync`; `MarketplaceConnectionContracts.cs` › `WebhookNotice`).

## 2.7 Verileri Sıfırla, Tam Sıfırlama ve Bağlantıyı Sil
_Son doğrulama: 9 Aralık 2026._

Entegrasyonlar'da kart menüsünde iki silme yolu vardır. Bağlantının **ayarları** (stok kuralları,
eşitleme kuralları, fatura kuralları) bir sıfırlamada asla silinmez (10).

| | **Verileri Sıfırla › Tam Sıfırla** (`CONNECTION_FULL_RESET`) | **Bağlantıyı Sil** |
|---|---|---|
| Nerede | Kart menüsü › Verileri Sıfırla (E-Faturam'da yok) | Kart menüsü › Bağlantıyı Sil |
| Onay | Bağlantı adını yazmak ve oturum parolasını girmek (doğrulayıcı kod açıksa o da) | Bağlantı adını yazmak ve oturum parolasını girmek (doğrulayıcı kod açıksa o da) |
| Çalışma | Arka plan işi; önce bağlantının tüm eşitleme kilitlerini alır (en çok 2 dk bekler, yoksa 30 sn sonra yeniden) (`OperationalDataMaintenanceService.FullReset.cs` › `RunFullResetAsync`) | Önce bağlantının eşitleme kilitlerini alır (en çok 5 sn bekler; süren iş varsa hiçbir şey silinmez, `CONNECTION_DELETE_DEFERRED`); sonra veri tek işlemde, anında silinir (`OperationalDataMaintenanceService.cs` › `DeleteHeldConnectionAsync`); ardından ayarları, anahtarları ve satırın kendisi kaldırılır (`MarketplaceEndpoints.Resets.cs` › `DeepDeleteConnectionAsync`; `ConnectionLeftovers.cs` › `PurgeAsync`) |
| Kesilmiş faturalar | **Silinir** (E-Faturam'da ve GİB'de geçerli kalır; pazaryerine gönderilen link açılmaz) (`ConnectionFullResetPanel.tsx` › `ConnectionFullResetPanel`) | Mali fatura varsa **silme reddedilir** (`ISSUED_INVOICES_KEPT`, `OperationalDataMaintenanceService.cs` › `IssuedInvoicesKept`); test sağlayıcının faturaları sayılmaz |
| Sipariş, iade, soru, ürün bağları, kanal fiyatları, eşleştirmeler, kategori/marka listeleri, imleçler, iş geçmişi | Silinir | Silinir |
| Eşleme şablonları, varsayılan özellik değerleri (Platform Varsayılanları) | **Silinir** (sahip kararı 12 Kas 2026, `OperationalDataMaintenanceService.FullReset.cs` › `DeleteFullResetRecordsAsync`) | Silinir (`ConnectionLeftovers.cs` › `PurgeAsync`) |
| Komisyon tarifeleri, promosyon ve reklam dosyaları | Silinir (`OperationalDataMaintenanceService.FullReset.cs` › `DeleteFullResetRecordsAsync`) | Silinir (`ConnectionLeftovers.cs` › `PurgeAsync`) |
| Finans hareketleri, kargo faturası kalemleri, hakediş/ödeme kayıtları | Silinir (`OperationalDataMaintenanceService.FullReset.cs` › `RunFullResetAsync`) | **Kalır**; bu kayıtlar bağlantıyı andığı sürece bağlantı satırı ayarsız ve anahtarsız bir "mezar taşı" olarak durur (`ConnectionLeftovers.cs` › `ConnectionLeftovers`, `PurgeAsync`) |
| Ürünler | Yalnız bu bağlantıdan içe aktarılıp başka bağlantıda kullanılmayanlar; ortak ya da panelde oluşturulan ürün kalır, yalnız bağı gider | Bağlantının ürünleri; başka bağlantıda da bağı olan ürün kalır, orada yalnız bir bedeninin bağı olsa bile (`OperationalDataMaintenanceService.cs` › `DeleteProductsAsync`) |
| Kimlik bilgileri, Dış Yazma ve Fatura Oluşturma seçimleri, eşitleme akışları, Stok ve Fiyat Kontrolü zamanı, stok kuralları, webhook aboneliği | **Korunur** (`ConnectionDataInventory.cs` › `Kept`) | Silinir; bağlantı listeden kalkar |
| Stok | Siparişlerin düşürdüğü stok geri eklenmez; yeniden çekilen sipariş ikinci kez düşürmez | Silinen siparişlerin stoğu geri eklenmez |
| Pazaryerine/E-Faturam'a yazma | Yok | Yalnız webhook: Trendyol ve Shopify aboneliği kapatılır, olmazsa ya da yarım kalmış bir webhook açma isteği varsa not gösterilir (2.6); başka yazma yok |
| Açık sorunlar | Bağlantıya/siparişe/faturaya ait açık sorunlar "Çözüldü" yapılır; bekleyen webhook kapatma/açma kayıtları (saatlik bakımın iş listesi) kalır (`OperationalDataMaintenanceService.FullReset.cs` › `DeleteFullResetRecordsAsync`) | — |

- Tam Sıfırlama sonrası: "Otomatik eşitleme açıksa kayıtlar yeniden çekilir" (`ConnectionFullResetPanel.tsx` › `fullResetFinishedFeedback`). Eski
  finans/kargo kayıtları pazaryerinin süre sınırı nedeniyle geri gelmeyebilir; yeniden çekilen siparişler faturasız
  görünür — **aynı siparişe ikinci fatura kesilmemeli** (`ConnectionFullResetPanel.tsx` › `ConnectionFullResetPanel`).
- **Bağlantıyı Sil onay metni** artık bunu söyler: sipariş, iade, fatura, ürün sorusu, eşleştirme, komisyon
  tarifesi, promosyon dosyası, reklam raporu, fiyat-stok gönderim kaydı ve ayarlar silinir; yalnız
  bu mağazada olan ürünler stok ve fiyatlarıyla gider, başka mağazada da satılan ürün stoğu ve oradaki eşleştirmesiyle
  kalır; finans ve hakediş hareketleri silinmez; kesilmiş mali fatura varsa bağlantı silinmez. Pencere silinecek ve kalacak
  ürün sayısını onaydan önce yazar, sayılamazsa onay açılmaz. Silinen siparişlerin stoğu geri eklenmez; aynı mağaza yeniden
  eklenirse henüz kargolanmamış siparişleri stoktan bir kez daha düşülür, pencere bunu da yazar (`IntegrationPages.tsx` › `ReferenceConnectionCard`;
  `OperationalDataMaintenanceService.cs` › `DeletePreviewAsync`).
- Bağlantıyı Sil'de ayarların hemen silinmesi bir hata yüzünden yarım kalırsa saatlik temizlik tamamlar
  (`LeftoverSweep.cs` › `ConnectionLeftovers.SweepDeletedConnectionsAsync`).
- Verileri Sıfırla penceresindeki kapsam satırları (Siparişler, Faturalar, Eşleştirmeler, İşlem Takibi Kayıtları …) yalnız
  silinecek kayıt sayısını gösterir: hepsi seçili ve kilitlidir, alt küme seçilemez (`connection-data-reset.ts` › `connectionFullResetItems`;
  `ConnectionFullResetPanel.tsx` › `ConnectionFullResetPanel`).
- Sistem Ayarları › Veri'de birden çok bağlantı birlikte Tam Sıfırlanabilir (7.2 b).

## 2.8 Trendyol yurt dışı vitrinleri (cross-border)
_Son doğrulama: 9 Aralık 2026._

- Trendyol siparişleri her vitrin (`storeFrontCode`) için ayrı okunur. Kodun listesi: TR, DE, SA, AE, GR, SK, RO, CZ, BG, KW
  ve AZ (`TrendyolAndConnectionPolicies.cs` › `TrendyolStorefrontPolicy`; AZ belgedeki mikro ihracat ülke kodlarından alınıp 12 Kas'ta eklendi); belge
  ayrıca QA, OM, BH'yi sayar, bunlar sipariş gelince okunur.
- Okuma sıklığı: TR ve son 1 günde siparişi olan vitrinler her turda; son 90 günde siparişi olanlar 30 dk'da bir; diğerleri
  6 sa (listedekiler) ya da 24 sa (liste dışı); 400/404 alan liste dışı vitrin 30 gün bekletilir.
- **Ülke kuralı** (sahip): SA, AZ, BG, RO, GR, AE siparişleri Trendyol'un **İstanbul ihracat deposuna** gider ama raporlarda
  ve dünya haritasında **vitrinin ülkesinde** sayılır; il dağılımına girmez. Kod TR dışındaki her vitrini böyle sayar
  (`ReportBuilder.cs` › `ReportBuckets.Country`). İadeden kurulmuş ve vitrini hiçbir okumada görülmemiş sipariş "Bilinmiyor" sayılır.
- **Tek mikro ihracat kuralı** (`MicroExportRule.cs` › `MicroExportRule.Classify`, sahip kararı 27 Kas 2026, C-11.9): fatura, liste etiketi, satır
  işareti, Bölge / Mikro İhracat filtreleri ve kart aynı kuralı okur; üç cevap verir: Mikro İhracat, Yurt İçi, Bilinmiyor.
  Belgeli sinyaller: paketin üst düzeyindeki `micro` (true/false) ve `3pByTrendyol` (true ise ihracat ortaklığı, mikro
  ihracat sayılır); okunan vitrin yalnız çelişki gösterir (TR'de mikro ihracat ya da SA/AE/AZ/RO/BG/GR… vitrininde
  `micro=false`). `micro` yoksa, değeri true/false değilse, alan iç içe ya da iki kez geçiyorsa veya sinyaller çelişiyorsa
  sonuç **Bilinmiyor**: satırda sarı **Belirsiz** işareti (ipucu kuralın gerekçesi) çıkar, sipariş Fatura Bölgesi'nde
  **Belirsiz** seçeneğindedir (Türkiye + Mikro İhracat + Belirsiz = tümü), fatura onayı beklenirken kargo etiketi basılmaz,
  fatura türü tahmin edilmez ve fatura
  `INVOICE_MICRO_EXPORT_UNKNOWN` gerekçesiyle sahibin incelemesini bekler. Trendyol dışı pazaryerleri hep Yurt İçi'dir.
  Ülke fatura adresinden, yoksa vitrinden okunur (`OrderSnapshotReader.cs` › `MicroExportCountry`).
- Hakediş: Azerbaycan ödemeleri ayrı şirket (10,99 TL KDV'siz platform bedeli, stopaj yok); Avrupa ayın 4. pazartesisi ödenir.

## 2.9 Platform farkları tablosu
_Son doğrulama: 9 Aralık 2026._

| | Trendyol | Hepsiburada | N11 | Pazarama | PttAVM | Shopify |
|---|---|---|---|---|---|---|
| Protokol / kimlik | REST, Basic + User-Agent | REST, Basic | REST+SOAP, appkey | REST, OAuth2 | SOAP | GraphQL, token |
| Test ortamı | Var | Var (SIT) | Yok | Yok | Yok | Yok |
| Sipariş saati | epoch, UTC gibi | İstanbul yerel | epoch / TR | TR yerel | İstanbul | UTC |
| Sipariş penceresi | 14 gün/istek | 24 sa/istek | 14 gün | 28 gün, sipariş tarihine göre | 35 gün, sayfasız | imleç; izinsiz 60 gün |
| İlk okuma | 3 ay | 1 ay | 3 ay | 3 ay | 3 ay | 3 ay |
| Webhook | Var (iade yok) | Var (sipariş + iade) | Yok | Yok | Yok | Var |
| Soru | Var | Var | Var | Var | Yok | Yok |
| Finans / Hakediş | Var | Var | Var | Var | Yok | Yok |
| Etiket | Ortak etiket ZPL | Var | Yok | Yok | Yok | Yok |
| Ürün ailesi | renk = ayrı içerik | her varyant ayrı ilan | model kodu = tek ürün | groupCode | model kodu = tek ürün | tek ürün, tüm varyantlar |
| Satış durumu alanı | `onSale` | `isSalable` | `saleStatus` | `productStatus` (canlıda hiç gelmedi) | `Aktif` | `status` |
| Elle yazma izni | Kargo/İade | Kargo/İade | Kargo/İade | Kargo/İade | Manuel Dış Yazmalar | Kargo/İade |

## 2.10 Platform profili ve pazaryeri kodları
_Son doğrulama: 10 Aralık 2026._

Pazaryerleri arasında düz veri olarak değişen sayılar tek yerde durur (`PlatformProfile.cs` › `PlatformProfile`): Tam Stok ve Fiyat Uzlaştırmanın parti büyüklüğü, partiler arası en kısa bekleme, saatlik parti sınırı,
günlük koşunun başlangıç saati (İstanbul yerel), okumanın varyant bazında stok verip vermediği (`ReadsStockPerVariant`: PttAVM'de hayır, bu yüzden yalnız bütün ürün gönderimi koşar ve saatlik tur yoktur),
faturanın pazaryerine yalnız panelin bağlantısıyla gidip gitmediği (`InvoiceLinkPanelOnly`: n11, Pazarama ve PttAVM) ve ekranda görünen ad. Tablo kodda durur, veritabanında değil: bir platformun çalışma sayıları o platformun sürümüne aittir.
Yalnız bir kararın okuduğu değerler buradadır; platforma göre değişen algoritmalar (besteciler, bağdaştırıcılar, geçmiş politikaları) kendi platformunda kalır. Karşılığı bilinmeyen kod `PlatformProfile.Of` ile gürültülü durur
(başka platformun davranışını almaz); `TryOf` null döner. Değerleri `PlatformProfileTests` sabitler.

Pazaryeri kodları (`"TRENDYOL"`, `"N11"` …) tek yerde yazılır: `PlatformProfile.cs` › `PlatformCodes` (kod sabitleri, ör. `PlatformCodes.Trendyol`). `TRENDYOL_EFATURAM` bir pazaryeri değil fatura sağlayıcısıdır, profili yoktur.

- **Yeni pazaryeri eklenirken:** önce `PlatformCodes` ve `PlatformProfile.All` (yeni bir kayıt); sonra platformun kendi adaptör klasörü ve bileşenleri. Kodun öteki yerleri profilden okur (`FullStockReconcileContracts.cs`, `MarketplaceDisplayNames.cs`,
  `MarketplaceInvoiceLinkPolicy.cs`, `FullStockReconcileRuns.cs` › `Platforms` listesi), yani yeni kaydın bu yerlere ayrıca yazılması gerekmez; `PlatformProfileTests` yeni satırın değerlerini de sabitlemelidir.
- **Yeni kodda ham kod yasak:** adaptör klasörleri dışında `"TRENDYOL"` gibi ham bir kod yazılmaz; `PlatformCodes.<Ad>` ya da profil kullanılır. `PlatformCodeLiteralArchitectureTests` ham kodları dosya başına sayar ve sayının yalnız azalmasına izin verir;
  tabanda olmayan yeni bir dosyada sıfırdan fazlası testi düşürür, bir dosya çevrilince tabanı düşürülür.
- **Platform dalları yalnız azalır:** `PlatformBranchArchitectureTests` platform koduna göre karar veren yerleri dosya başına sayar (`==`/`!=` karşılaştırması, `Equals` çağrısı, `is` deseni,
  `switch` kolu, `case` etiketi; desen, kol ve etiket kaç kod adlandırırsa adlandırsın bir sayılır). Değer olarak geçen kod (argüman, üçlü ifade sonucu, başlatıcı), sabit kod kümeleri (`Contains`),
  yorum ve metin, `PlatformProfile.cs` ve adaptör klasörleri sayılmaz; testler taranmaz. Taban `tests/MarketplaceHub.Application.Tests/ArchitectureTests/PlatformBranchBaseline.txt`
  (13 Aralık 2026: 1.087 yer, 159 dosya). Artış testi düşürür: dal profile (veri alanı) ya da platformun adaptörüne taşınır, kalması gerekiyorsa taban satırı üstüne `# neden` yazılarak elle yükseltilir.
  Düşüş yalnız yazdırılır; `MARKETPLACEHUB_WRITE_PLATFORM_BRANCH_BASELINE=1` ile koşulan test tabanı düşürerek yeniden yazar (yükseltmez).
- **Bilinen sınırlama / sonraki faz:** ham kodların büyük kısmı (en çok `MarketplaceConnectionService.cs`) tabanda durur; çevirmeler dosya dosya, tabanı düşürerek yapılır ve platforma göre dallanan koşullar uygun olduğunda profile taşınır.
  Bu bir plandır, tarihli bir söz değil; her çeviri kendi küçük değişikliğidir ve davranışı değiştirmez.

## 2.11 Teklif yazma modeli (gölge ve ayna)
_Son doğrulama: 21 Aralık 2026._

**Amaç.** Bir teklifin (kanal teklifi) fiyatının ve stokunun pazaryerine "gönderildi" bilgisi bugün birden çok kayıtta tutulur: teklif satırındaki `LastSent*` alanları, gönderim günlüğü satırları ve sonuçları.
Hangi değerin gönderileceği, neyin yolda olduğu ve neyin onaylandığı sorusu bu kayıtların birlikte okunmasıyla cevaplanır. Teklif yazma modeli bu bilgiyi her teklif için tek satıra
(`inventory.offer_write_states`; `OfferWriteModels.cs` › `OfferWriteState`) indirmeyi hedefler: stok ve fiyat için ayrı birer şerit, her şeritte istenen değer (D), en çok bir gönderimde-olan değer (F) ve onaylanmış değer (C).
Şeridin durum kuralları saf işlevlerdir, veritabanına dokunmaz (`OfferWriteStateMachine.cs`).

**Fazlar.**
- **F0, gölge (kodda, açık; bugün modelin arka plan yazıcısı):** fiyat/stok hattı kendi kaydını yazdıktan SONRA olanları modele katlar. ARC-001 çıkışına dek hattın "gönderilsin mi" kararını modelin cevabıyla
  karşılaştırıp farkları `integration.offer_write_shadow_diffs` tablosuna da yazardı; bu ölçüm kaldırıldı (aşağıda "Çıkış"). Gölge çağıranın işlemine dokunmaz (kendi bağlantısı ve işlemi, kısa kilit ve ifade zaman aşımı), arka planda koşar, her hatayı yakalayıp sayar
  (`OfferWriteModel.cs` › `OfferWriteModel`; sayaçlar beş dakikada bir bir satır: "Offer write shadow, …"). Anahtar `MarketplaceSync:OfferWriteModel:Shadow` (varsayılan açık, on saniyede bir okunur; kapalıyken hiçbir sorgu çalışmaz).
  Modeli olmayan etkin tekliflerin satırlarını worker her açılışta tamamlar (`OfferWriteStateSeeder.cs`; yarıda kalırsa bir sonraki açılış sürdürür; bitince "Offer write state seeding finished" satırı).
- **F1, ayna (canlıda 10 Aralık 2026 21:06 UTC'den beri AÇIK; 19 Aralık 2026'dan, F3'ten beri kodda da varsayılan AÇIK):** yoklanan cevabın kaydı sırasında modelin "onaylandı" değeri, `LastSent*` ile AYNI işlemde yazılır (`OfferWriteModel.InTransaction.cs`, `OfferWriteModelSave.cs` › `OfferWriteModelSave`);
  yalnızca arka plan katlamasının sonradan yazması yerine. Hâlâ hiçbir karar modelden okunmaz. Ayna kendi SAVEPOINT'inde, kısa kilit ve toplam 2 sn bütçeyle çalışır; hata, alınamayan kilit ya da başka yazarın oynattığı satır durumunda
  geri alınır, satırlar işaretsiz kalır ve arka plan katlaması eskisi gibi alır, hattın kendi kaydı etkilenmez. Sayaçları beş dakikada bir "Offer write shadow mirror, …" satırındadır: hattın işleminde
  katlanan gönderim günlüğü satırı, arka plan katlamasına bırakılan, kullanılabilir işlemi olmayan kayıt, başarısız ve bütçesini aşan ayna.
  ARC-001 çıkışına dek ayrıca aynanın `LastSent*` ile ayrıştığı şeritler `MIRROR_DIVERGED` ölçüm satırı ve bu satırdaki "diverged from LastSent*" sayısıydı, her saat de bir tarama ("Offer write shadow mirror scan")
  modelin onaylı değeriyle `LastSent*` arasında ayrışan ve 2 saattir belirsiz kalan şeritleri sayardı (10 Aralık 2026'dan beri canlıda 0 ayrışma). Bunlar kaldırıldı (aşağıda "Çıkış"); taramanın kalıcı
  sayısı aşağıdaki "kodsuz teklif" taramasıdır.
- **Belirsiz şeritler (`AMBIGUOUS`), 11 Aralık 2026 planı, E ve A seçenekleri; yalnız model satırları, pazaryerine giden yazmalar, `LastSent*` ve gönderim işleri değişmez:**
  - **Aynı değerli çift gönderim belirsizlik değildir (E):** şeritte tek bir başka gönderim yoldayken aynı değeri (stokta aynı sayı; fiyatta aynı satış VE liste fiyatı; ondalık yazımı fark etmez) taşıyan yeni gönderim
    `DUPLICATE` evresiyle yazılır (`OfferWriteStateMachine` › `Submit`): hangisi son inerse pazaryeri aynı değeri tutar, bu yüzden sonucu `CONFIRMED` olur (`Applied`). Eski gönderim unutulmaz (`OverlapPending`):
    ondan sonra farklı bir değer giderse o yine örtüşmedir. Farklı değerli örtüşme, zaten bekleyen bir örtüşmenin üstüne gelen üçüncü gönderim ve karşılaştırılamayan değer (son bir günde birden çok para
    birimiyle giden fiyat; bilinmeyen bilinmeyen kalır) eskisi gibi `AMBIGUOUS` bırakır. Örtüşmenin aynı değerli olup olmadığı model satırının evresinde görülür (`DUPLICATE` ya da `OVERLAPPED`). Gerekçe: 11 Aralık ölçümünde
    son 7 günün 51 örtüşmesinin 51'i aynı değerliydi (zamanlanmış uzlaştırma sürerken elle stok değişikliği).
  - **Derin gece okuması belirsizliği kaldırır (A; K4'ün dar hali):** yalnız derin gece koşusunun okuması (`FullStockReconcileNightly` › `PlanFromReadAsync`; saatlik döngü DEĞİL) okumanın başlangıç zamanını
    geçirir; `AMBIGUOUS` bir şeridi okuma, onaylı değerin aynısını onaylandığı adreste gördüyse, okuma şeridin son gönderiminin (gönderim günlüğündeki son gönderme ya da cevap; cevabı gelmemiş ya da modele
    katlanmamış gönderim varsa hiç) bitmesinden en az 15 dakika SONRA başladıysa (`ReadAfterSendMargin`: pazaryerinin okuma API'si gecikmeli ya da önbellekten cevap verebilir, payın içinde kalan
    şerit `AMBIGUOUS` kalır ve sonraki gece yeniden denenir) ve yolda iş yoksa şerit `OBSERVED` olur (`OfferWriteStateMachine` › `VerifiedByRead`, `OfferWriteModel.ReadVerify.cs`). Değer, sürüm, kod
    ve zaman yazılmaz; `UNKNOWN` ve `NONE` şeritlere dokunulmaz; tek varyantlı olmayan (ikinci ilan) ya da okunamayan hücreler bir şey kanıtlamaz. Okumanın başka değer gördüğü şerit `AMBIGUOUS`
    kalır (gerçek fark: model onu şüpheli sayar, F4'ün şüphe kuralıyla gider). Kararın izi model satırıdır (`OBSERVED` durumu, `ObservedRunId`); ARC-001 çıkışına dek ayrıca koşu ve şerit başına bir
    `AMBIGUOUS_VS_OBSERVED` ölçüm satırı yazılırdı.
    Gerekçe: canlıdaki belirsiz şeritlerin hepsinde panel = onaylı = `LastSent*` ve okumalar fark görmemişti; bu geçişle o şeritler bir sonraki derin gece okumasında kendiliğinden kalkar, tek seferlik veri
    değişikliği ya da migration gerekmez.

**Anahtar `MarketplaceSync:OfferWriteModel:Mirror`:** 19 Aralık 2026'dan (F3) beri kodda ve compose'da varsayılan AÇIK (`MARKETPLACEHUB_OFFER_WRITE_MIRROR`, boşken `true`). Aşağıdaki "kapalıyken" cümleleri testler ve acil geri dönüş içindir: `production.env` içinde `MARKETPLACEHUB_OFFER_WRITE_MIRROR=false` ve kapsayıcıların yeniden oluşturulması (`docs/CI-CD-DEPLOY.md`). Kapalıyken yoklanan cevabın kaydı düz `SaveChangesAsync`'tir, tek bir ek ifade çalışmaz ve modeli yalnız
F0'ın arka plan katlaması yazar; yani yol, ayna koduna hiç girilmemiş gibi, eski haliyle çalışır. Açıkken kayıt, açık bir işlem içinde yapılır (çağıranın işlemi yoksa burada açılır): ayna katlar, sonra tek commit olur.
Kapalıyken hiçbir platform modelden karar vermez. Ayna anahtarı yalnız gölge açıkken işler (gölge kapalıysa ayna da çalışmaz).

**Çıkış (ARC-001; gölge ve aynanın ölçümü).** Eski ve yeni kararı karşılaştıran ölçüm, aynanın ayrışma taraması ve onların sayaçları
21 Aralık 2026'da sahibin kararıyla silindi (20 Aralık 02:19 UTC'den beri canlıdaki 27.291 model kararının hepsi sahibin kuralıyla
açıklandı; yanlış değer gönderen ya da göndermesi gerekirken göndermeyen karar 0). Ölçüm tablosu `integration.offer_write_shadow_diffs`
iki sürümde gitti (genişlet-daralt, `docs/CI-CD-DEPLOY.md`); son adım `20261221010004_DropOfferWriteShadowDiffs` migration'ıdır, `Down`
tabloyu boş olarak geri kurar (yedek durumu: `docs/RUNBOOK-GERI-ALMA.md` §13). Modelin kendisi (yazıcı, anahtarlar, karar, derin okumanın
kararı, aynı işlemdeki yazım) kalır. `ShadowCodeRegistryArchitectureTests` tablosunda bu iki aile (`offer-write-shadow`,
`offer-write-mirror`) yoktur; `shadow-code-growth-gate.sh` tablodan çıkan aileyi gösterir, dosyaları silinmeden hiçbir ailenin
izlemediği satır bırakan çıkış commit mesajında `Shadow-code-growth: <aile> <neden>` satırı ister.
- **Canlıda izlenen satırlar (worker günlüğü):** "Offer write model decisions" (beş dakikada bir, değiştiyse: modelin verdiği, eski yola düşen, kodsuz, okuma hatası ve kabul edilen nedenle
  atlanan kararlar), "Offer write shadow" (arka plan katlamasının hata, yeniden deneme, iptal, düşen ve kapanışta kesilen sayıları), "Offer write shadow mirror" (aynı işlemdeki yazımın sayaçları)
  ve saatlik "Offer write model hourly scan: N offers without a code (PLATFORM n, …) in M ms" (`OfferWriteCodeScan.cs` › `OfferWriteCodeScanner`; açılıştan 10 dk sonra, sonra saatte bir; yalnız
  bilgi satırı). Gözlem: `/prod-logs logs worker --since 24h --grep "Offer write"`.
- **Belirsiz şerit durumu:** canlıda 12 Aralık 2026 21:42 UTC'den beri `AMBIGUOUS` şerit 0'dır; yeni belirsiz şerit çıkarsa model
  satırında görünür ve F4'ün şüphe kuralıyla gider (yukarıda "Belirsiz şeritler").
- **F2, ilk dilim (sahip onayı 13 Aralık 2026, önce Trendyol):** anahtar `MarketplaceSync:OfferWriteModel:DecideFrom:<PLATFORM>` (`MODEL` ya da `LEGACY`; başka bir değer `LEGACY` sayılır; boş ya da yoksa kodun varsayılanı, aşağıdaki F3 maddesi). Yalnız gölge ve ayna açıkken işler; bu dilimde yalnız Trendyol'un otomatik yapımları (anlık gönderim ve 15 dakikalık tarama; panelden gönderim ve SUBMIT yeniden yapımı değil) okur.
  Açıkken her teklifin "stok/fiyat gönderilsin mi" kararı modelden (`OfferWriteDecision.cs`, `OfferWriteModelDecider.cs`) gelir, ama yalnız eski kararla aynıysa; ayrışırsa ya da model satırı okunamazsa o teklif için eski karar kullanılır ve "fell back to legacy" sayacına girer (ARC-001 çıkışına dek nedeni bir `MODEL_DECISION` ölçüm satırına da yazılırdı). Tek istisna: pazaryeri kodu olmayan teklif hiç gönderilmez (`NeedsSend`).
  Yani bu dilimde giden değerler ve alanlar eski yolla bayt bayt aynıdır; sayaçlar worker günlüğünde "Offer write model decisions" satırındadır. Açmak ve kapatmak (geri dönüş dahil) canlıda sahibin onayladığı bir sunucu adımıdır: `production.env` içinde `MARKETPLACEHUB_OFFER_WRITE_DECIDE_FROM_<PLATFORM>=MODEL` ya da `=LEGACY` (boş ya da yok: kodun varsayılanı; compose altı platformun değişkenini `deploy/compose/compose.production.yaml` ile geçirir) ve worker kapsayıcısının yeniden OLUŞTURULMASI (Deploy iş akışının `redeploy` girdisiyle yeniden yayın ya da `docker compose up -d`); ortam değişkenleri yalnız kapsayıcı oluşturulurken alınır, düz bir `docker restart` eski ortamı korur.
  F3 notu: anahtar ve karar okuması `OfferWriteModel.Decision.cs` içindedir; 20 Aralık 2026'dan beri modelin kalıcı kodudur (aşağıda "Kalıcı yer").
- **F2, 2. dilim (kabul anahtarı):** `MarketplaceSync:OfferWriteModel:Accept:<PLATFORM>` (canlıda `MARKETPLACEHUB_OFFER_WRITE_ACCEPT_<PLATFORM>`; boş ya da yok: hiçbir neden kabul edilmez, bugünkü davranış). Modelden karar veren bir platformda, eski yolun göndereceği ama modelin "gerek yok" dediği şerit, nedeni bu listedeyse gönderilmez ve settle edilmez (işaretleri bekler kalır).
  Kabul edilebilen yalnız iki neden vardır (`OfferWriteDecision.AcceptableReasons`): `IN_FLIGHT_CARRIES_VALUE` (aynı değer hâlâ sürmekte olan bir işte yolda; işi biten gönderim yolda sayılmaz) ve `VALUE_ALREADY_CONFIRMED` (yalnız FİYAT şeridinde; stok şeridi her durumda gönderilir, çünkü onaylı değer bizim son uygulanan gönderimimizdir, pazaryerinin bugünkü değeri değil: pazaryerinin kendi stok değişikliği onaylı değere hiç yansımaz; değeri pazaryeri modele kendisi onayladı; `LastSent*`'tan tohumlanmış `LEGACY` değer `VALUE_EQUALS_LEGACY` sayılır ve kabul edilmez). Listedeki başka her ad yok sayılır ve worker başlarken uyarıyla adı verilir.
  Hiçbir neden şu tekliflerde kabul edilmez: yeniden gönderim (gece/saatlik uzlaştırmanın düzeltmesi, panelden yeniden gönder; bütün yapımlarda), model satırı okunamayan ya da olmayan, kodsuz, ilk fiyatı (`FirstEverPrice`), sahibin ya da yapımın tuttuğu fiyatı, Trendyol'un reddettiği fiyatı olan. Fiyat şeridinde ayrıca, o kodda onaylı fiyatın iki kaydı ayrıştığında (`LastSent*` model satırından başka bir satış ya da liste fiyatı tutuyorsa) hiçbir neden kabul edilmez; stok şeridi kendi cevabını korur (`OfferWriteModelDecider.cs` › `PriceRecordsDisagree`, 20 Aralık 2026). Nedeni: "Fiyat ve Stokları Güncelle" pazaryerinden okuduğu fiyatı modele haber vermeden `LastSent*`'a yazar; model 120'yi onaylı tutarken pazaryeri 99 gösteriyorsa, panel fiyatı 120'ye geri alındığında fiyat "zaten onaylı" diye atlanmaz, eski yol gibi gider. Sayaç: "Offer write model decisions" satırının sonundaki "left out by an accepted reason"; atlanan şeritler işin yükünde de durur (`PriceInventoryJobPayload.ModelChoices`, `SkippedStock`/`SkippedPrice`). Değiştirmek, `production.env` satırı ve kapsayıcının yeniden oluşturulmasıdır (sahip adımı).
- **F2, 3. dilim (öteki beş platform):** n11, Pazarama, PTT AVM, Hepsiburada ve Shopify yapımları da aynı kuralla modelden karar verir (`DecideFrom:<PLATFORM>`; kodun varsayılanı F3 maddesinde): bunlarda satır bütün olarak gider, bu yüzden karar satır düzeyindedir (`OfferWriteModelDecider.LineDue`); yalnız işaretleri güncel olmayan teklif sorulur. Saatlik "Offer write model hourly scan: N offers without a code (PLATFORM n, …)" satırı pazaryeri kodu olmayan ("Kod Yok") etkin teklifleri sayar (`OfferWriteCodeScan.cs`; ARC-001 çıkışına dek ayna taramasının sonundaydı); model bunları hiç göndermez.
- **F3, ilk adım (19 Aralık 2026):** anahtarın boş ya da hiç olmadığı platformda karar kodun varsayılanından gelir (`OfferWriteModel.Decision.cs` › `ModelByDefault`): bu listedeki platformların otomatik yapımları modelden karar verir, öteki platformlar eski yoldadır. Geri dönüş yine sunucu adımıdır: `MARKETPLACEHUB_OFFER_WRITE_DECIDE_FROM_<PLATFORM>=LEGACY` ve kapsayıcının yeniden oluşturulması. Kabul anahtarı (2. dilim) değişmedi: boşken hiçbir neden kabul edilmez, yani ayrışan her teklifte eski karar kullanılır ve giden değerler eski yolla bayt bayt aynıdır. İlk okuyucu modele geçti: ayna açıkken gönderim günlüğünün "önceki değerleri" (`PriceStockSendLogRecorder` › `ModelConfirmed`) teklifin model satırındaki onaylı değerlerden okunur (her şerit onaylandığı kodda); model satırı olmayan teklifte `LastSent*` okunmaya devam eder. 19 Aralık 2026'da canlıda 19.574 etkin teklifin hepsinde model satırı vardı ve onaylı değer ile kod `LastSent*` ile birebir aynıydı.
- **F4, model tek karar kaynağı (sahip kararı 20 Aralık 2026: "Panel, pazaryerinde zaten onaylı ya da yolda olan stok/fiyatı yeniden göndermesin mi?" "Evet, göndermesin"):**
  - Otomatik yapımlarda (anlık gönderim ve 15 dakikalık "Bekleyen Stok ve Fiyat Gönderimi") karar modelindir (`OfferWriteDecision.Choose`, `ChooseLine`). Modelin "gönderilmeli" dediği şerit, eski yol "gönderilmiş say" dese bile gider (onayı bilinmeyen değer, `UNKNOWN`/`AMBIGUOUS`, onaylı sayılmaz; yolda başka değer varken aynı değer de gider). İşaretleri güncel olan teklif de, şeridi böyle şüpheliyse ve yolda işi yoksa sorulur ve gider (`OfferWriteModelDecider.InDoubt`); sınır: aynı değeri son 24 saatte şüphesi yüzünden 3 kez yeniden gönderilmiş şerit (`MaxUncertainRetries`; yalnız modelin o şeridi şüphesi yüzünden gönderdiği ve aynı değeri taşıyan gönderimler sayılır, işin kaydındaki seçimden okunur (`OfferModelChoice.DoubtStock`/`DoubtPrice`): `UNKNOWN` biten de, uygulanıp eski bir işin hiç sonuç bildirmemesi yüzünden `AMBIGUOUS` kalan da. Olağan gönderimler hiç sayılmaz: gün içinde değişen değer, bir fiyat değişikliğiyle satırda giden aynı stok, sahibin başlattığı gönderim. Değer değişince sayaç sıfırlanır. Sınırı dolan şerit, öteki şerit henüz sınır içindeyken de yeniden gönderilmez) bir daha yalnız şüphesi yüzünden gönderilmez, gece okuması pazaryerinin değerini okuyup gerçek farkı gönderir (pazaryerinin hiç cevap vermediği bir değer her 15 dakikada sorulmaz). Sınır gölgenin kendi bağlantısı ve zaman aşımıyla okunur; okunamazsa o yapımda şüphe yüzünden hiçbir şey gönderilmez (eski karar).
  - İstisnalar (şüpheli değer yine de gitmez): Pazarama'da işaretleri güncel teklifin satırı stok taşımaz (stok yalnız işaret değiştiğinde gider, fiyat Pazarama'nın tuttuğuyla aynıysa işaret ilerler); Hepsiburada'nın ve n11'in kendi deposundan gönderilen ilanlarda stok hiç gitmez, fiyat yalnız fiyat işareti değiştiğinde gider. Eski yolun göndereceği ama modelin "gerek yok" dediği şerit, nedeni kabul edilmişse gitmez.
  - Kararın eski yoldan ayrıldığı her teklif işin yüküne yazılır (`PriceInventoryJobPayload.ModelChoices`); SUBMIT anındaki yeniden yapım bu seçimleri aynen uygular (`OfferWriteModelDecider.Replay`), öteki teklifler eski yolla kurulur. Böylece yalnız karar yüzünden istek değişmez ve iş `PRICE_INVENTORY_SUPERSEDED` ile durmaz (20 Aralık incelemesi); değer değiştiyse eskisi gibi durur.
  - Kabul anahtarı boşken iki neden de kabul edilir (`OfferWriteModel.AcceptByDefault`): `IN_FLIGHT_CARRIES_VALUE` (aynı değer hâlâ süren bir işte yolda) ve yalnız FİYATTA `VALUE_ALREADY_CONFIRMED`. Stokta pazaryerinin onayladığı değer yeniden gönderilir (14 Aralık incelemesi M2: onaylı stok bizim son gönderimimizdir, pazaryerinin bugünkü değeri değil; pazaryerinin kendi iptali gibi değişiklikler ona yansımaz). `NONE` yazılan platformda hiçbir neden kabul edilmez: yalnız atlama kapanır (sunucu adımı); şüpheli şeridin gönderilmesi ve okuyucuların modelden okuması sürer. Okuyucuları ve model kararını birlikte eski yola döndüren anahtar aynadır (`MARKETPLACEHUB_OFFER_WRITE_MIRROR=false`): ayna kapalıyken model satırları güncel tutulmaz, hiçbir platform modelden karar vermez ve her okuyucu `LastSent*` okur.
  - Her zaman gidenler: sahibin başlattığı gönderimler ("Stok ve Fiyatı Gönder", panelden gönderim, Tam Stok Uzlaştırma ve gece/saatlik uzlaştırmanın farkları: bunlar zorla yeniden gönderimdir, karar sorulmaz), fiyatın ilk olay gönderimi (K1: ilk fiyat ya da tutulan fiyat için hiçbir neden kabul edilmez), değeri değişmiş her şerit, model satırı okunamayan teklif (eski karar).
  - "Gönderildi" bilgisini okuyanlar model satırından okur (`OfferConfirmed.cs`; satırı olmayan teklifte ya da okuma başarısızsa `LastSent*`): gönderim günlüğünün önceki değerleri, gece planının önceki fiyatı, gönderim anı fiyat koruması (`ReconcilePriceGuard.cs` › `HoldAtSendAsync`), kabul engeli (`Barred`), saatlik turun "yolda" kuralı (K3: yolda iş varsa şimdi gönderilmiş sayılır), karşılaştırma notu ve Stoğu Yeniden Gönder ekranı. Zaman artık onayın kaydedildiği andır (yoklama; gönderme anından birkaç saniye sonra). Saatlik turda "yolda" kaydı yalnız işi hâlâ bekleyen, çalışan ya da yeniden denenecek olan gönderimde geçerlidir (`FullStockReconcileHourly.LastSendAt`); bitmiş bir işin kalan kaydı değişkeni bekletmez. İlk fiyatın kabul engeli (`Barred`) ve PTT AVM'nin "fiyat onaylı" kuralı iki kaydı birlikte sorar: fiyat ancak model satırı ve `LastSent*` ikisi de onaylıyorsa onaylı sayılır (B kararının başlangıcı `LastSent*`'ı temizler, modele yazımı kaçsa bile).
  - Canlıda doğrulama yalnız worker günlüğünün satırlarıyla yapılır (ölçüm tablosu ARC-001 çıkışıyla kalktı): "Offer write model decisions" satırında modelin verdiği, eski yola düşen
    ("fell back to legacy"; F4'te yalnız model satırı okunamayan ya da kabul edilmeyen nedenle ayrışan teklif), kodsuz, okuma hatası ve "left out by an accepted reason" sayıları; "Offer write shadow" ve
    "Offer write shadow mirror" satırlarında hata ve bütçe aşımı 0. Gönderim tarafı `price_stock_send_log`'un günlük gönderim sayısıdır; bir işin modelden ayrılan seçimleri işin yükündedir (`ModelChoices`).
- **Kalıcı yer (20 Aralık 2026):** modelin yazıcısı (katlama, tohumlama, satır okuma ve yazma), anahtarları ve karar okuması, derin okumanın kararı ve yoklanan cevabın aynı işlemdeki yazımı artık modelin kendi kodudur: `OfferWriteModel.cs`, `OfferWriteModel.Decision.cs`, `OfferWriteModel.ReadVerify.cs`, `OfferWriteModel.InTransaction.cs`, `OfferWriteModelSave.cs` (sınıf `OfferWriteModel`; yapılandırma anahtarları ve günlük satırları aynı). Saatlik kodsuz teklif taraması da kalıcıdır (`OfferWriteCodeScan.cs`). Ölçüm kodu ARC-001 çıkışıyla silindi (yukarıda "Çıkış").
- **Yapılandırmanın yeri (21 Aralık 2026):** `OfferWriteModel` kapsayıcının tekilidir (`DependencyInjection.cs` › `AddMarketplaceInfrastructure`: `ForConfiguration`, aynı `MarketplaceSync:OfferWriteModel:*` anahtarları, günlüğü `OfferWriteShadowStartup` adıyla); yollar onu kendi bağlamından okur (`OfferWriteModel.Of(db)`, arka plan servisleri `From(kapsam)`). Süreç genelinde değişen statik yok, üretim kodunda test anahtarı yok (`OfferWriteModelTestHold` ve testteki `TestProcessShadow` silindi). Kapsayıcısız bağlam (geçiş aracı, kira yazımları, test) her çağrıda yeni bir sabit model alır (açık, ayna kapalı, katlama satır içi). `OfferWriteModel`'de `AsyncLocal` ya da `Use` test kancası da yok: bir test kendi modelini akışın bağlamlarının taşıdığı kapsayıcıya koyar (`PostgreSqlTenantIsolationFixture.UseService`; koruma `OfferWriteModelContainerTests`).

## 2.12 Kiracı filtresi gölgesi
_Son doğrulama: 21 Aralık 2026 (F2 kod varsayılanıyla açıldı)._

**Amaç.** Kiracı yalıtımı her sorgunun elle yazılmış `TenantId ==` koşuluna (kaynakta binlerce yer) ve onun üstünde F2'nin global EF filtresine (aşağıda) dayanır. Gölge (ARC-011 F1; `TenantFilterShadow.cs` › `TenantFilterShadow`) bu koşulu unutulmuş sorguyu ölçer: hiçbir sorguyu değiştirmez ya da reddetmez, hiçbir sonucu etkilemez. EF bir sorguyu derlemeye başlarken ifade ağacını okur (`TenantFilterAnalyzer.cs` › `TenantFilterAnalyzer`) ve zincirinde `TenantId` koşulu olmayan kiracılı kökü sayar. Sorgu biçimi başına bir kez çalışır (EF biçimi önbelleğe alır): çalıştırma başına maliyet sıfır, biçim başına yaklaşık 16 µs.

**Ne loglanır.** Yalnız varlık adı ve sorguyu yazan yöntem (yığından); sorgu metni, parametre ya da satır asla. Her (varlık, yöntem) çifti `TenantFilterShadowKnownPaths` listesine göre SINIFLANIR (karar değişmez: hiçbir sorgu değişmez ya da reddedilmez): listedeki **bilinen** çift yalnız sayılır (ilk görüldüğünde Debug düzeyinde bir satır, uyarı yok); listede olmayan **bilinmeyen** çift için ilk görüldüğünde bir uyarı ("Tenant filter shadow: a query on …"), dakikada en çok 30. Beş dakikada bir (değişmişse; değişmese bile en az saatte bir, böylece saatlerce satır yoksa "gölge çalışmıyor" demektir, "hiçbir şey görmedi" değil) ve kapanışta **"Tenant filter shadow"** özet satırı (Information; günlük yapılandırması bu kategoride Information'ı kesmez, `ProductionLogLevelsShadowArchitectureTests` bunu pinler; yeni başlamış bir kapsayıcının günlüğünde ilk satır başlangıçtan en geç 5 dakika sonra gelir, öncekilerin satırları `journal` içindedir, kapanış satırı eski kapsayıcıdadır); alanları: kaç sorgu biçimi derlendi, kaçı `TenantId` koşulsuz (parantez içinde `N known, M unknown`), adlandırılmış tüm-kiracı okuması sayısı, `failed` (hata), açılıştan beri aynı üç sayı ve çift sayısı (`pairs, K of them unknown`), toplam analiz süresi ve **`unknown pairs:`** sonrası bilinmeyen çiftlerin adları (en çok 40; yoksa `none`). Örnek: `Tenant filter shadow, last 5 minutes: 3 query shapes compiled, 3 without a TenantId condition (3 known, 0 unknown), 0 named all-tenants reads, 0 failed; since start 95 unfiltered shapes (95 known, 0 unknown) in 77 (entity, caller) pairs, 0 of them unknown, analysis 66689 microseconds in total; unknown pairs: none`. Sayaçlar ve loglar sabit alanlıdır (etiketli metrik yok; çift adları yalnız listelenen en çok 40 ad ve ilk uyarıda geçer). Gözlem: `/prod-logs logs api --since 24h --grep "Tenant filter shadow"` (worker için aynısı). Anahtar `Database:TenantFilterShadow:Enabled` (varsayılan açık; kapatma ve dağıtım adımı `docs/CI-CD-DEPLOY.md`; kapalıyken araya hiçbir dinleyici eklenmez).

**Meşru kiracısız yollar.** Bütün kiracıları gezen döngüler, süpürmeler, bakım geçişleri, kiracıyı bulan aramalar (oturum, webhook adresi) ve kiracı süzgeçli ebeveyne id ile bağlı okumalar üretim kodunda, tek kaynak olan `TenantFilterShadowKnownPaths.cs` içinde (kategori + gerekçe; donmuş, değişmez, O(1) arama) listelidir; canlı kayıt ve testler aynı listeyle hüküm verir. Listeye giriş eklemek gerekçe ister (mimari test boş ya da kısa gerekçeyi, aynı anahtarın iki kez yazılmasını, modelde olmayan varlığı ve artık var olmayan çağıran yöntemi reddeder); önce sorgu bakılır, kayıp kiracı koşulu hatadır, kasıtlı yol gerekçesiyle eklenir. `TenantScope.AllTenants("neden")` tüm-kiracı okumasını kodda adlandırmak içindir. Varlık envanteri `TenantEntityInventory.txt` dosyasında sabittir (`TenantEntityInventoryTests`): yeni ya da `TenantId`'si değişen varlık envantere girmeden test geçmez.

**Çıkış koşulu.** Gölge ölçüm kodudur. Çıkış koşulu (canlıda 3 gün "bilinmeyen süzgeçsiz çift" 0; canlıda tek kiracı, `TenantId` taşıyan 147 tablonun hiçbir satırı boş, sıfır GUID'li ya da başka kiracının değil) 21 Aralık 2026'da karşılandı ve F2 açıldı (aşağıda); elle koşulların dosya dosya kaldırılması (F4) sahibin onayıyla başlar. Gölge F5'e kadar çalışmaya devam eder: F2'nin kapsamsız bağlamda geçirdiği yolları adlandırır. Gözden geçirme tarihi `ShadowCodeRegistryArchitectureTests` tablosundadır (satır sayısı main'le ortak atadakini aşamaz) (tarih geçince 7 gün uyarı verir, sonra test düşer; sıradaki faza geçilir ya da tarih gerekçesiyle ileri alınır). Sayı özet satırından okunur: api ve worker için ayrı ayrı `unknown` sayısı (satırın `since start` kısmındaki ikinci sayı, `unknown pairs:` listesi) 3 gün boyunca 0 olmalı; her yeniden başlatma sayacı sıfırlar, bu yüzden bakılacak satır her süreçte kapanıştaki (`at shutdown`) ve son beş dakikalık satırdır; uyarı satırı ("a query on …") gelirse tek tek incelenir ve saat 3 güne yeniden başlar.

**F2: global kiracı filtresi (19 Aralık 2026'dan beri kodda; 21 Aralık 2026'dan beri AÇIK, kod ve compose varsayılanı `true`).** `TenantQueryFilter.cs` › `TenantQueryFilter` anahtarı `Database:TenantFilter:Enforce` (compose `MARKETPLACEHUB_TENANT_FILTER_ENFORCE`, varsayılan `true`; kodda `TenantQueryFilter.EnforcedByDefault`; tek satırlık geri dönüş `production.env`'de `MARKETPLACEHUB_TENANT_FILTER_ENFORCE=false` ve yeniden deploy) açıkken `TenantId` taşıyan her kök varlığa (envanterde `tenant` ve `tenant-nullable`) tek bir adlı EF sorgu filtresi (`Tenant`) ekler: kapsam yoksa her satır, varsa yalnız kapsamın kiracısının satırları; `tenant-nullable` varlıkta kurulumun kiracısız satırları da görünür kalır. Kapsam DI kapsamı başınadır (`TenantQueryScope`): API isteğinde oturumdaki kiracı (`ITenantContextAccessor`, sorgu çalışırken okunur; oturum aramasının kendisi kapsamsızdır), worker işinde işin kiracısı (`LeasedJobRunner.cs` › `ExecuteLeasedJobAsync`, `TenantQueryScope.Use`); zamanlayıcı, bakım döngüleri, açılış işleri, kira yazımları (`LeaseControlDatabase`) ve migrator kapsamsızdır ve her satırı eskisi gibi görür. Elle yazılmış `TenantId` koşulları yerinde kalır (F4 dosya dosya kaldırır); ham SQL filtrelenmez.
- **Kapalıyken** modelde hiç filtre yoktur (`TenantQueryFilter.ModelCacheKeyFactory` filtreli ve filtresiz modeli ayrı önbelleğe koyar): SQL ve sonuçlar F2 öncesiyle aynıdır (`TenantQueryFilterTests`). Açık ama kapsamsız bağlamda sorguya değeri `True` olan bir anahtar parametresi eklenir (PostgreSQL planlarken atar), satırlar aynıdır (`TenantQueryFilterPostgreSqlTests`).
- **Kiracılar arası bilinçli okumalar** filtreyi yalnız `AcrossTenants("Varlık@Tür.Yöntem")` ile geçer (EF `IgnoreQueryFilters`, yalnız bu filtre için; sorgunun tamamına ve alt sorgularına uygulanır). Kaynak gölgenin bilinen yollarıdır: `TenantFilterShadowKnownPaths` içindeki her `AllTenants` ve `BeforeTenant` girişi kodda işaretlidir. Gölgenin göremediği (koşulunda `TenantId` geçen) bilinçli okumalar `TenantQueryFilter.Crossings` listesindedir: kişinin kendi üyelikleri ve davetleri, hesabın başka çalışma alanı üyeliği, kurulumun yedek ve alarm e-postası ayarları, iş kiralama sorgusu, sipariş okuma sağlık yoklaması, canlı bağlantıların oturum denetimi.
- **Herkese açık adresler** (fatura linki, elle yüklenen fatura linki, ürün görseli, pazaryeri bildirimi) kiracısını kendisi söyler: linkin belirtecinden, görselin dosyasından, bildirim adresinden bulunur ve okuma o kiracının yeni bir DI kapsamında yapılır (`TenantScopes.CreateTenantScope`; bildirimde `TenantScopedWebhookService`). Bu yüzden başka bir çalışma alanında oturumu açık kişi de alıcı ya da pazaryeri gibi yanıt alır (`PublicAddressTenantPostgreSqlTests`, `PublicInvoiceLinkApiTests`). Yeni cihazdan giriş bildirimi de girilen çalışma alanının kapsamında yazılır.
- `TenantQueryFilterArchitectureTests`: `src` içinde yardımcı dışında `IgnoreQueryFilters` yok; her çağrı kayıtlı bir yol adı verir; kayıtlı her yol kodda işaretlidir.
- Kalan (F5 için): yalnız kapsamsız döngülerde çalışan ve gölgenin `TenantId != null` ya da kiracı listesi koşulu yüzünden "süzülmüş" saydığı tüm-kiracı okumaları işaretli değildir; kapsamsız çalıştıkları için filtreden etkilenmezler. Açık filtrede `FromSql` ile yazılmış, kendi `TenantId` koşulu olan kilitli okumalar (`FOR UPDATE`; `BackgroundRuns.TryCompleteAsync`, `InvoiceRunFences`, ürün yayınının ilgili işleri, fiyat/stok izlemesinin bağ kaldırması) filtreyle bir alt sorguya sarılır; PostgreSQL alt sorgudaki kilidi kabul eder, sonuç aynıdır (`TenantQueryFilterPostgreSqlTests.A_locked_raw_read_runs_under_the_filter_with_and_without_a_scope`).
- Doğrulama, izlenecekler ve geri dönüş: `docs/RUNBOOK-GERI-ALMA.md` §16.

**F5: yazma koruması ve kapsam zorunluluğu (canlıda ikisi de `enforce`: durdurur).** `TenantIsolationChecks.cs` › `TenantIsolationChecks`; anahtarlar `Database:TenantWriteGuard` ve `Database:TenantScopeRequired` (compose `MARKETPLACEHUB_TENANT_WRITE_GUARD`, `MARKETPLACEHUB_TENANT_SCOPE_REQUIRED`; yalnız `enforce` durdurur, başka her değer sayar).
- **Yazma koruması** her kaydın bir adımıdır (6.11, `TenantWriteGuard`): kaydın eklediği, değiştirdiği ya da sildiği satır kapsamdaki kiracının olmalıdır ve var olan satırın `TenantId`'si değişmez; kapsamsız bağlamda yalnız ikinci kural uygulanır. Kiracısız (kuruluma ait) satır serbesttir. Bilerek başka çalışma alanına yazan yollar `RegisteredWritePaths` listesindedir (davet kabulü, bir çalışma alanında açıkken ötekine giriş ve oradaki kendi oturumunu kapatma, girişte çalışma alanı seçimi). Toplu güncelleme, toplu silme ve ham SQL kayıttan geçmediği için, kaydın sonraki adımlarının eklediği satırlar (giden olaylar gibi) koruma onlardan önce baktığı için burada görülmez. Testlerde her zaman `enforce` çalışır (`ApiTestHost`, `TestDb.Checks`).
- **Kapsam zorunluluğu:** filtreli bir sorgu ya kiracısı olan bir kapsamda ya da `AcrossTenants` kaydıyla çalışır. EF filtrenin kiracısını sorgu her çalıştığında sorar (`AppDbContext.TenantFilterTenantId`), bu yüzden gölgeden farklı olarak yalnız ilk derleme değil her çalışma sayılır (sorgu başına 2 okuma). Yolu adlandırmak saniyede en çok 200 kez yapılır, fazlası `(not named)` diye sayılır; `enforce` kararından önce `(not named)` sayısı da 0 olmalıdır. Bütün kiracıları dolaşan bir döngü kiracıları adı kayıtlı bir okumayla listeler, sonra her kiracının payını `db.ServeTenant(kiracı)` içinde (ya da `CreateTenantScope` ile açtığı kendi kapsamında) çalıştırır: o payda yalnız o kiracının satırları okunur ve yazılır, pay bitince kapsam yine kimsenindir. `TenantScopeLoopsPostgreSqlTests` işçinin zamanlanmış döngüleriyle API'nin arka plan döngülerini, her tablosunda satırı olan iki kiracıyla (`TenantWorld`) hem sayarak hem durdurarak bir kez çalıştırır; yeni bir döngünün kapsamsız sorgusu orada kırmızı olur.
- Sayma kipinde denetimin kendi hatası kaydı ve sorguyu durdurmaz, `checks failed` diye sayılır. Ret, veritabanı hatası sayılmayan ayrı bir hatadır (`TENANT_WRITE_REFUSED`, `TENANT_SCOPE_MISSING`): hatayı yutup devam eden yerler onu gizleyemez.
- Süreç başına 5 dakikada bir (değişiklik yoksa saatte bir) "Tenant isolation checks since start: …" satırı yazılır: kipler, denetlenen satır, bulgular ve en sık 60 yolun adı. Satırda kimlik, değer ya da sorgu metni yoktur.
- `new AppDbContext(...)` ile açılan bağlam kapsam taşımaz, bu denetimlere ve filtreye girmez; izinli yerler gerekçeleriyle `AppDbContextConstructionArchitectureTests` içindedir. İkinci bir bağlam gereken yer `AppDbContext.Beside` kullanır.

**Kapalı çalışma alanı.** Kapatma tek işlemdir (`TenantLifecycleService.cs` › `CloseAsync`); panelde düğmesi yoktur, yalnız kurulumun yöneticisi ya da sunucu komutu yapar (7.5). Kapatınca çalışma alanının durumu `DISABLED` olur, etkin mağazaları ve E-Faturam bağlantısı **Pasif**'e geçer (önceki durumları `StatusBeforeTenantClose` sütununda saklanır, zaten pasif olana dokunulmaz), oturumları kapanır ve denetim kaydına `TENANT_CLOSED` yazılır. Pazaryerine hiçbir çağrı gitmez: webhook'lar kayıtlı kalır, gelen bildirimler pasif bağlantıdaki gibi yanıtlanır ama işlenmez.
- **Ana kilit** (`TenantGate.cs` › `EnsureOpenAsync`): pazaryeri ve E-Faturam istemcilerine yapılan her çağrı, okuma da yazma da, önce bağlantının kimliğini yükler; yedi kimlik yükleyicisinin hepsi en başta çalışma alanının açık olduğuna bakar. Bağlantı satırı etkin kalmış olsa bile yeni bir çağrı istek çıkarmaz; o anda başlamış çağrı (yazmadan önce oturum açan, bir okumanın sayfalarını ya da bir yazmanın kalemlerini dolaşan) başladığı gibi biter. Kimliği başka yoldan okuyan yeni bir kod `TenantGateArchitectureTests` ile düşer.
- **İşler:** kuyruktaki işi kiralanmaz ve bekleyen sayılmaz. O sırada çalışan okuma işi bir sonraki isteğinde ya da yaşam sinyalinde durur; yazma ve sıfırlama işi yarıda kesilmez (`IsStoppedByClosing`), beklediği yanıtı kaydeder ve bir sonraki yazmasında durur. Kapanma yüzünden yapılamayan iş "mağaza pasif" diye engellenmez, deneme hakkı harcanmadan kuyruğa döner ve orada bekler (`TenantGate.cs` › `IsStopOfClosing`, `ClosedTenantJobs.cs`); pazaryerinin verdiği ret, geçici hata ve belirsiz sonuç olduğu gibi kalır, reddedilen istek yeniden açılınca kendiliğinden bir daha gitmez. Gönderildi kaydını istekten önce yazan işler (fatura, fatura linki, fatura iptali, ürün, kargo, iade) kaydı yazmadan önce çalışma alanına bir kez bakar, sonrası kapanmadan etkilenmez, mağazayı da yazma başladığındaki durumuyla görür (`BeginWriteAsync`, `AsTheWriteFoundIt`): istek gider, geri okuması yapılır, yanıtı kaydedilir. Böylece hiç çıkmamış istek "sonucu belirsiz" diye kalmaz, alınmış yanıt da kaybolmaz.
- **Döngüler:** zamanlayıcı, stok ve fiyat kontrolü, webhook bakımı, fatura taraması, sorun ve bekleme alarmları kapalı çalışma alanını atlar (`OfOpenTenants`): yeni iş açılmaz, bekleyen işi için zil çalmaz.
- **Açık ekrandan gelen istek** pazaryerine gidecekse 403 `TENANT_CLOSED` alır.

**Yeniden açılan çalışma alanı.** Açma da tek işlemdir (`TenantLifecycleService.cs` › `ReopenAsync`, denetim kaydı `TENANT_REOPENED`); panelde düğmesi yoktur, yalnız kurulumun yöneticisi ya da sunucu komutu yapar (7.5). Gerisini zamanlayıcı sürdürür (`TenantReopeningService.cs` › `AdvanceAsync`, 20 saniyede bir, yalnız yeniden açılan çalışma alanı varken) ve kayıtlı durumdan ilerlediği için sunucu yeniden başlasa da kaldığı yerden gider.
- **Kapanmadan önce bekleyen işler** (`TenantReopening.cs` › `StopQueuedAsync`): gönderilmemiş yazma işi gitmez, "Bağlantı pasif olduğu için işlem çalıştırılmadı." ile **Durduruldu** olur; sahibi isterse İşlem Takibi'nden **Tekrar Gönder** der. Kapanmadan önce kuyruğa girmiş yeni ürün kartı buradan da yeniden gönderilemez (`PRODUCT_CREATE_BEFORE_CLOSING`), Ürünler'den yeniden yayınlanır. Gönderilmiş, yanıtı beklenen iş yanıtını okumayı sürdürür; bir sonraki denemesi yeniden gönderebilecek olan (sonucu belirsiz fatura bağlantısı, onayı gelmemiş e-Arşiv iptali) durdurulur; bölüm bölüm giden ürün güncellemesinin henüz gitmemiş bölümü kendiliğinden gitmez (`StopAfterAnswer`). Kapalı geçen süre yanıt bekleme süresinden sayılmaz (`WaitIsOverAsync`). Bekleyen sıfırlama ve yarım tam stok kontrolü iptal olur. Durdurulan fatura bağlantısını otomatik toparlama da göndermez (`InvoiceDeliveryJobHygiene.cs` › `StoppedByClosing`), sahibi **Tekrar Gönder** deyince gider, işi iptal ederse gitmez; daha önce denenmiş ya da gönderimi yarıda kesilmiş bağlantının işi iptal edilince faturası "İnceleme gerekli" olur (`ReviewCancelledDeliveryAsync`). İki paketli siparişte ilk paketin bağlantısı ulaşmış, ikincisininki hiç gönderilmemişse durdurulan iş ikinci paket için açık kalır (`MissesTargetAsync`). Kapanmadan önce denenmiş ve sıradaki denemesini kuyrukta iş olmadan bekleyen bağlantı da kendiliğinden gitmez (`HoldTriedLinksAsync`): faturası "İnceleme gerekli" olur ve Faturalar'daki **Tekrar Gönder** ile gider; yalnız onayı beklenen bağlantı onayını okumayı sürdürür. Kapanma anında iadesi ya da iptali beklediği için gönderilemeyen bağlantı da, iade geri çekilip fatura yeniden geçerli olunca kendiliğinden gitmez, aynı incelemeye düşer (`LeftUnsentAsync`); sahibi açılıştan sonra bir kez gönderdiyse sonrası her zamanki gibi işler. Kapanmadan önce kesilmiş ama bağlantısı hiç kuyruğa girmemiş faturanınki ise açılınca kendiliğinden gider. Kapatma anında çalışan bir yazma işi bitmeden çalışma alanı açılmaz (`TenantReopenResult.StillRunning`).
- **Mağazalar:** kapatmanın pasife aldığı her bağlantı önce bağlantı testinden geçer (`ReopenState` = `TESTING`; bu sırada başka işi kiralanmaz). Geçen eski durumuna döner ve **Aktifleştir**'deki okumaları kuyruğa koyar (`ActivationBootstrap.cs`, `READING`). Geçmeyen **Pasif** kalır (`FAILED`), ötekileri bekletmez; bilgisi düzeltilip elle aktifleştirilir, User-Agent değişikliği ya da yeni bir test onu kendiliğinden açmaz. Kapatmadan önce pasif olan pasif kalır.
- **Gönderim bekletmesi** (`Tenant.SendHeldSince`): stok ortak olduğu için, dönen her mağazanın ilk sipariş okuması başarıyla bitene kadar çalışma alanının hiçbir mağazasına stok, fiyat ve ürün işi kiralanmaz (`TenantReopening.cs` › `HeldJobTypes`, `JobLeaseService.cs`); bekleyen sayılmaz, alarm çalmaz. Hepsi okununca otomatik gönderimi açık mağazalara tam stok kontrolü kuyruğa girer ve bekletme kalkar; otomatik gönderimi kapalı mağaza için zile "Stok kendiliğinden gönderilmedi" düşer. Bekletme süreyle kalkmaz: 24 saat dolunca zile bir kez "Siparişler okunamadı, gönderim bekliyor" yazılır; çıkışı **Verileri Çek** ya da o mağazayı **Pasife Al**'dır. Bekletme sürerken ya da testi geçmemiş bir mağaza sonradan elle aktifleştirilirse gönderimler onun siparişlerini de bekler (`SetActiveAsync`).

**Kör noktalar ("0 fark" bunlar için kanıt DEĞİLDİR).**
- `TenantId` geçen her koşul süzgeç sayılır, koşulun türüne bakılmaz: `x.TenantId != t` ya da `a || x.TenantId == t` gibi bir koşul gerçekte süzmediği hâlde "süzülmüş" sayılır.
- Gezinti özellikleri, `Include`, `SelectMany` ve projeksiyon alt sorgularındaki kiracılı varlıklar kök sayılmaz; yalnız `DbSet` kökleri ve onların zincirleri görülür.
- `FromSql` metninde yalnız "TenantId" sözcüğü aranır: sözcük geçiyorsa (yalnız seçilen sütun olsa bile) süzülmüş sayılır.
- `Database.ExecuteSql*` ve `SqlQuery` ile giden ham SQL (kaynakta yüzü aşkın yer) hiç görülmez.
- Liste anahtarı `Varlık@Tür.Yöntem` olduğundan, bilinen bir yöntemde aynı varlığa SONRADAN eklenen süzgeçsiz bir sorgu da "bilinen" sayılır ve görünmez olur: bilinen bir yönteme sorgu ekleyen değişiklik incelemede ayrıca bakılır. Çağıran adı yığındaki EN İÇ uygulama çerçevesidir; bu yüzden yardımcı yöntemler (ör. `ProductModelLinks.DeleteModelsWithoutCardsAsync`, `FailedJobSweep.PagesAsync`) gerçek çağıranın yerine geçer, yerel fonksiyon ve lambda adları (asenkron lambda dahil; 13 Aralık 2026 düzeltmesine dek bunların adı başında açılı ayraçla kalıyor ve listeye yazılamıyordu) içeren yönteme indirgenir, aşırı yüklemeler tek anahtardır. Bu yüzden listedeki bir yöntemin lambdası ya da yerel fonksiyonu içine eklenen sorgu o yöntemin girdisiyle örtülür ve incelemede yönteme eklenmiş yeni bir sorgu gibi bakılmalıdır (ör. `OfferWriteStateSeeder.RunAsync` içindeki yerel fonksiyon, `ProductMediaRenditionBackfill.RunAsync` lambdası, `ScheduledJobProducer` içinde `ScheduledPolicyIsolation.TryAsync`'e verilen lambdalar).
- Mimari test ölü girişi yalnız "yöntem hâlâ var mı" düzeyinde yakalar: yöntem duruyor ama o varlığı artık sorgulamıyorsa giriş listede kalır.
- Bilinen çift yalnız Debug düzeyinde bir kez yazılır (üretimde görünmez); beş dakikalık özet yalnız bilinmeyen çiftleri adlarıyla listeler.
- Gölge sorgu biçimini derlenirken ölçer: aynı biçimin ikinci çalışması sayılmaz ve yalnız canlıda ya da testte gerçekten çalışan yollar görülür; hiç çalışmayan bir yol hakkında bir şey söylemez.

## 2.13 Ortak referans deposu (ARC-010)
_Son doğrulama: 20 Aralık 2026._

**Amaç.** Marka listesi, kategori ağacı, kategori alanları ve alan değerleri pazaryerinin herkese açık kataloğudur; D7'ye kadar her bağlantı için ayrıca tutuluyordu (`integration.reference_items`, canlıda ~1 milyon satır, 1 GB; D7 aşağıda). Ortak depo (`SharedReferenceModels.cs` › `SharedReferenceList`, `SharedReferenceItem`; tablolar `integration.shared_reference_lists` ve `integration.shared_reference_items`) aynı listeyi pazaryeri başına bir kez tutar. Anahtar: platform + ortam (Canlı / Test) + bölge (bugün hep boş: listeler vitrinsiz okunur) + tür + kapsam (alan listesinde kategori, değer listesinde "kategori/alan"). Kiracı ve bağlantı sütunu yoktur: kiracısız ortak veridir (`TenantEntityInventory.txt`: `global`). Shopify'ın "kategorileri" mağazanın kendi ürün tipleridir (kullanıcının Eşleştirmeler'de yazdıkları dahil), ortak depoya **alınmaz** (`SharedReferenceStore.cs` › `SharedReferenceScopes`).

**Anahtarlar ve varsayılanlar (20 Aralık 2026).** Dört anahtar vardır (karşılaştırmanın `Verify` anahtarı D7 ile kalktı); compose dördünü de boş geçirir, boş ya da okunamayan değer kodun varsayılanıdır, okunabilir `true` / `false` karar verir (`SharedReferenceStore.cs` › `IsOn`):
- `References:SharedStore:Writes` (kopya) **açık** (`SharedReferenceStore.WritesByDefault`). 14–19 Aralık arasında kapalıydı; canlıda ortak tablolar 0 satırdı, 5 günde hiç kopya satırı yoktu.
- `References:SharedStore:ConnectionWrites` (D6'nın geri dönüşü) **kapalı** (`SharedReferenceStore.ConnectionWritesByDefault`): açıkken okuma listeyi bağlantıya D6 öncesindeki gibi yazar ve ortak depoya kopyalar.
- `References:SharedStore:Reads` (marka okuyucusu, faz 3) **açık** (`SharedReferenceReads.OnByDefault`; 20 Aralık 2026'dan beri, önce kapalıydı).
- `References:SharedStore:OneBrandList` (marka listesinin tek okuması) **açık** (`SharedReferenceStore.OneBrandListByDefault`).

Değiştirmek: sunucuda `deploy/secrets/production.env` içine `MARKETPLACEHUB_SHARED_REFERENCE_WRITES` / `_READS` / `_CONNECTION_WRITES` / `_ONE_BRAND_LIST` = `true` ya da `false` ve yeniden deploy. `false` verilen yazma yolu ortak depo yokmuş gibi çalışır: tek ek sorgu, kayıt noktası, kilit ya da yeni tablolara okuma yoktur (`SharedReferenceStorePostgreSqlTests` üç yazma yolunda sorgu izleyerek kanıtlar). **Bedeli** (canlı, 19 Ara): her pazaryerinde tek bağlantı, tek kiracı olduğundan bugün yer kazandırmaz; ortak tablolar ~1 milyon satır (Trendyol markaları 825.743, Pazarama 103.779), ~440 MB yığın ve anahtar ile iki marka arama indeksiyle ~300 MB ekler; her yedek bu kadar uzar. Bir listenin ilk kopyası tek ekleme ifadesidir (Trendyol markaları geliştirici makinesinde indekslerle 33 s); bu yüzden kopyanın ifadeleri 120 s yerine 10 dakikalık komut süresiyle çalışır (`SharedReferenceStore.CopyCommandTimeout`). İki bütün listenin farkını çıkaran silme, güncelleme ve ekleme ifadeleri (bağlantının satırlarından kopya ve markaların ilk listesi) iç içe döngüsüz, hash ya da merge birleştirmeyle çalışır (`SharedReferenceStore.cs` › `NestedLoopsOffAsync`; ayar yalnız bu ifadeler içindir, sonra eski değerine döner): aynı işlemde yazılan bir liste planlayıcının istatistiklerinde tek satır görünür ve iç içe döngü bir listenin her satırı için ötekinin tamamını okurdu. Süre iki listenin boyuyla orantılıdır (200.000 marka, %0,1 değişiklik: 2 s; `PostgreSqlTenantIsolationTests` load şeridi). Sonraki okumalarda yalnız fark yazılır. **Ne zaman öder:** aynı pazaryerinin ikinci bağlantısı ya da ikinci kiracı geldiğinde (aynı liste bir daha yazılmaz) ve okuyucular taşınıp eski kopyalar kaldırıldığında (D4 okuyucuları taşıdı, D7 eski kopyaları kaldırır).

**Açıkken ne olur (D6 öncesi; D6'dan beri yalnız `ConnectionWrites` açıkken).** Bir referans okuması listeyi bağlantıya yazdıktan sonra, aynı işlemde, bağlantının güncel listesi ortak listeye fark olarak kopyalanır (`SharedReferenceStore.cs` › `CopyAsync`): içerik karması ve kayıt sayısı aynıysa hiçbir şey yazılmaz; değilse ortak liste satırı kilitlenir, kaybolan kayıt silinir, değişen güncellenir, yeni eklenir ve kayıt sayısı denetlenir. Kopya bir kayıt noktası (savepoint) içinde çalışır: hata verirse yalnız kopya geri alınır, uyarı yazılır ("Shared reference store: the copy failed …"), okuma, bağlantının listesi ve eşlemeler hiç değişmez. Ortak depoyu yalnız Reads açıkken marka seçici okur (aşağıda); eşleme satırlarına dokunulmaz; marka/kategori eşlemesi yine yalnız kullanıcınındır. Sıfırlamalar ve bağlantı silme ortak depoyu silmez (`PanelFactoryResetInventory.cs`: Keep). Anahtar `References:SharedStore:Writes` (kodda varsayılan açık; `docs/RUNBOOK-GERI-ALMA.md` §14).

**Doldurma (20 Aralık 2026).** Liste yalnız kendi takviminde yeniden okunur (kategori ağacı her gün, marka listesi haftada bir, alan ve değer listeleri yalnız biri açtığında); 20 Aralık'ta 969 listenin 5'i depodaydı. `SharedReferenceBackfill.cs` › `SharedReferenceBackfillService` worker her başladığında (2 dakika sonra, bir kez) bağlantıların zaten tuttuğu güncel listeleri, okumanın yaptığı kopyanın aynısıyla (`CopyAsync`, bağlantının veritabanındaki anlık görüntüsünden) depoya alır: pazaryerine istek gitmez; bağlantının listesi, anlık görüntüsü ve eşlemeleri değişmez. Yalnız depoda olmayan ya da başka karma veya sayı tutan listeler alınır; aynı pazaryerinin iki bağlantısında en yeni okuma alınır; küçük listeler önce, marka listeleri en son; her liste kendi işleminde kopyalanır (bir liste hata verirse yalnız o geri alınır, sonraki başlangıç yeniden dener). Planlı referans okumalarının penceresinde (varsayılan 06:00-10:00 İstanbul) bekler. Depo doluyken tek sorgu ve tek satırdır: `Shared reference backfill: N lists to copy, C copied (E entries), U already equal, S skipped, F failed`. `References:SharedStore:Writes=false` iken hiç çalışmaz.

**Karşılaştırma (19-20 Aralık 2026, D7 ile kaldırıldı).** Worker her gün bağlantıların güncel listelerini ortak listelerle kayıt kayıt karşılaştırdı (`SharedReferenceVerifier`, ölçüm kodu). 20 Aralık 15:21Z'de 969 listenin 969'u eşit, 0 farklıydı (worker günlüğü); D6 ve D7 bu eşitliğe dayanır. Bağlantı satırı kalmadığı için D7 karşılaştırmayı ve `Verify` anahtarını kaldırdı; aynı karşılaştırma testlerde durur (`tests/.../SharedReferenceComparison.cs`).

**Okuma (faz 3, markalar; 20 Aralık 2026'dan beri varsayılan açık).** `References:SharedStore:Reads` açıkken Eşleştirmeler'in marka seçicisi (özet, arama, kimlikle arama ve eşlenmemiş markaların adları; `BrandReferenceReader.cs`) listeyi ortak depodan okur, ama **yalnız** ortak liste bağlantının güncel listesini tam olarak tuttuğunda: aynı platform, ortam, tür ve kapsam, aynı içerik karması ve kayıt sayısı (`SharedReferenceReads.cs` › `ListForAsync`). Ortak liste yoksa, başka bir bağlantıdan kopyalanmış ya da henüz yeniden kopyalanmamış farklı bir listeyse ya da arama hata verdiyse bağlantının kendi listesi okunur. Bu koruma dört yolun hepsinde, liste okunmadan önce uygulanır (hepsi `CurrentBrandSnapshotAsync`'ten geçer); bu yüzden anahtar depo dolmadan da açık olabilir: liste doldukça ve eşit oldukça kendiliğinden ortak depodan okunur. Her karar sayılır; API günlüğüne beş dakikada bir, sayı değiştiyse bir satır yazılır (`SharedReferenceReadsLog`): `Shared reference reads, last 5 minutes: S from the shared store, F from the connection's own list (… no shared list, … shared list holds another list, … lookup failed)`. Gözlem: `/prod-logs logs api --since 24h --grep "Shared reference reads"`. Geri dönüş: `MARKETPLACEHUB_SHARED_REFERENCE_READS=false` ve yeniden deploy. Yanıttaki anlık görüntü kimliği, zamanı ve sayısı her durumda bağlantınındır; marka eşlemeleri bağlantının anlık görüntüsüne bağlı kalır. Arama ortak tabloda kendi indekslerini kullanır (`AddSharedReferenceBrandSearchIndexes`: `(ListId, NormalizedName COLLATE "C")` önek ve `NormalizedName` trigram).

**Okuma (faz 4, D4: öteki okuyucular; 20 Aralık 2026).** Bağlantının referans listelerini okuyan her yer (altı yayın besteleyicisi, güncelleme besteleyicileri, Eşleştirmeler ekranları (`ReferenceDataService`), katalog içe aktarımı ve yapısı, şablon doldurucu (`MappingTemplateFiller`), alan çakışması, raporlar, iş ayrıntısı, kapsam denetimi) `integration.reference_items` yerine `AppDbContext.ReferenceEntriesOf(tenantId)` okur (`ReferenceEntries.cs` › `ReferenceListEntry`, EF `ToSqlQuery`: görünüm ya da migration yok). Bu tek sorgu her bağlantı anlık görüntüsünü tek bir kaynaktan verir: ortak depo o anahtarın listesini aynı içerik karması ve kayıt sayısıyla tutuyorsa ortak listenin kayıtları (bağlantının kiracı, bağlantı ve anlık görüntü kimlikleriyle; kayıt kimliği anlık görüntüden ve pazaryeri kimliğinden türetilir, okumadan okumaya aynıdır), tutmuyorsa bağlantının kendi satırları (Shopify'ın kendi tipleri, eşlemenin tuttuğu `RETIRED-` satırları, `PENDING-` ara listesi, depoya girmemiş liste). Aynı anlık görüntü iki yoldan aynı kayıtları verir; besteleyici golden'ları iki yoldan da bayt bayt aynıdır (`ModelComposerGoldenPostgreSqlTests` altı besteleyici, `TrendyolPublicationGoldenPostgreSqlTests`; liste ortak depoya taşınıp bağlantının satırları silinerek). Yazım yolları (okuma işinin kendisi: marka farkı, kayıtlı liste, içerik karması) ve marka seçicinin yedek okuması bağlantının satırlarını okumaya devam eder. Sorgu anlık görüntüden başlar (kayıt türü ve bağlantı her satırda anlık görüntününkiyle aynıdır; canlıda 1.040.755 satırın 0'ı farklı), okuyucunun süzgeci önce anlık görüntüleri daraltır, kayıtlar listenin anahtarıyla okunur. Canlı süre (20 Ara, depo dolu, `EXPLAIN ANALYZE`, sıcak): kategori ağacı (3.866 kayıt) 1,6 ms; alan listesi 0,4 ms; rapordaki kategori yolu birleştirmesi 10-12 ms (önce 11 ms); besteleyicinin "varsayılan değer sunuluyor mu" denetimi 0,1 ms (önce 0,03 ms; denetim kaydın kendi anlık görüntü sütunlarını süzer: `ReferenceListEntriesOf`, `SnapshotScopeExternalId`, `SnapshotIsCurrent`; anlık görüntü tablosuyla birleştirilince bağlantının bütün değer listelerini okuyup 4,5 ms sürüyordu). Marka araması ortak tablonun indeksleriyle: önek araması `IX_shared_reference_items_name_prefix` 0,4 ms, içerir araması `IX_shared_reference_items_name_trigram` 82 ms (Trendyol 825.743 marka). Geri dönüş: yayını geri almak (okuyucular yalnız okur, yazım değişmez).

**Yazım (faz 4, D6: bağlantı başına yazım durdu; 20 Aralık 2026).** Ortak bir listeyi (Trendyol, Hepsiburada, n11, Pazarama, PTT AVM; marka, kategori, alan, değer) okuyan iş listeyi yalnız ortak depoya yazar (`JobProcessing/SharedReferenceWriter.cs`); bağlantıda yalnız anlık görüntü satırı kalır (içerik karması, kayıt sayısı, okuma zamanı, güncel mi), `integration.reference_items` satırı yazılmaz. Yazım okumanın işleminin parçasıdır; hata verirse okuma da başarısız olur (depo artık listenin kendisidir, sessizce yedeğe düşülmez). Kategori, alan ve değer listeleri bellekten fark olarak yazılır (kaybolan silinir, sütunu ya da sırası (`SortOrder`) değişen güncellenir, yeni eklenir), kayıt sayısı denetlenir, sonra liste satırı (karma, sayı, okuma zamanı). Yeniden okunan marka listesi Kuyruk Faz 1B'nin fark yoluyla doğrudan ortak listede, pazaryeri kimliğiyle yerinde değişir: mevcut kayıtlar özet olarak yüklenir, okuma akarken karşılaştırılır, yalnız farklar yazılır; liste satırı kilitlenir (`FOR UPDATE`) ve yüklendiği gibi kalmış olmalıdır (değiştiyse okuma 2 dakika sonra yeniden karşılaştırır, `REFERENCE_LIST_MOVED`). Küçülme kuralı (sahibin %2 kuralı) fark yolunda ortak listenin sayısına; tam kopyada, bağlantının fark yolunda ve geri dönüş ayarında bağlantının kendi listesine (satırları ya da güncel anlık görüntünün sayısı), kendi listesi henüz yoksa okumanın değiştireceği ortak listenin sayısına karşı uygulanır (`ConnectionReferenceRows.BrandShrinkBaselineAsync`). Bağlantının kendi listesine göre küçülmeyen bir okuma alınır, sahipten onay istenmez; ama ortak depo onu ancak kendi sayısına göre de güvenilirse ya da küçülme onaylandıysa alır (`StoreTakesBrandListAsync`), yoksa okuma bağlantının kendi satırlarında kalır ve depo değişmez. Başka bir etkin bağlantının okuduğu sürüm zaten değişmez, o zaman ortak liste ölçü alınmaz. Yani yeni bir bağlantının yarım okuması da depoyu küçültemez; hangi bağlantı okursa okusun listenin bir kısmı geri kalanını onaysız silemez. Markası kaybolan ya da taşınamayacak kadar değişen eşleme, önceki kaydını bağlantının kendi `RETIRED-` anlık görüntüsünde tutar (eskisi gibi). Kendi satırlarını hâlâ tutan bir marka anlık görüntüsü (D6 öncesi ya da geri dönüş ayarıyla okunmuş; D7 silene kadar) bağlantının fark yolunu izler: satırları yerinde değişir, liste ortak depoya kopyalanır; depo listeyi tam tuttuğunda (kopya "Written" ya da "Unchanged") ve geri dönüş ayarı kapalıyken bağlantının satırları silinir, liste yine depodan okunur. Tam kopya yolunda da kopyalanan listenin satırları (var olan anlık görüntününkiler dahil) silinir; böylece onaylı bir küçülmeyle bağlantıda kalan bir marka listesi depo onu tuttuğu ilk okumada depoya döner. Kategori, alan ve değer listelerinde de yeni listeye taşınamayan eşleme (kaydı kayboldu ya da taşınamayacak kadar değişti) önceki kaydını bağlantının kendi `RETIRED-` anlık görüntüsünde tutar: önceki anlık görüntünün satırı olmadığından aksi halde hiçbir kayda bağlanmazdı; kayıt sonraki bir okumada aynı haliyle geri gelirse eşleme güncel listeye yeniden taşınır (`JobProcessing/ReferenceMappingArchive.cs`; geri dönüş ayarı açıkken de). Bir pazaryerinin ilk marka listesi (ve `References:BrandDiffWrites=false` iken tam kopya yolu) eskisi gibi bağlantıda ara satırlara yazılır, ortak depoya kopyalanır ve ara satırlar silinir. Eşlemelerin yeniden doğrulaması, önceki kayıtları liste değişmeden önce okur. Bir bağlantının okuması ya da onayı başka bir bağlantının okuduğu listeyi değiştirmez (`SharedReferenceHolders.cs`; tek ayrık durum `OneBrandList` açıkken marka listesidir, aşağıda): başka bir bağlantının (hangi kiracı olursa olsun) kendi satırı olmayan, güncel ya da eşlemeli bir anlık görüntüsü depodaki sürümü tutuyorsa, ondan farklı bir okuma (onaylanmış bir küçülme de) yeni listeyi okuyan bağlantının kendi satırlarına yazar ve depo olduğu gibi kalır; öbür bağlantı yeni listeyle kendi okumasında karşılaşır, kendi eşlemelerini doğrular ya da `RETIRED-` anlık görüntüsüne alır ve depoyu o taşır. Bunun ardından depo listeyi tam tuttuğunda ilk bağlantının satırları (marka dahil) bir sonraki okumasında silinir. Yalnız **etkin** bir bağlantı depoyu bekletir: durumu `ACTIVE` ya da `VERIFIED`, son bağlantı testi hatasız (`LastErrorCode` boş) ve o listeyi son 21 gün içinde okumuş (`SharedReferenceHolders.InactiveAfter`; haftalık marka okumasından uzun). Kapatılmış, gizlenmiş, taslak, kimliği bozuk ya da listeyi okumayan bir bağlantı depoyu dondurmaz: depo değişmeden önce, aynı işlemde, okuduğu sürüm o bağlantının kendi satırlarına yazılır (pazaryerinin herkese açık listesi, kiracıya ait bir şey değil); listesi ve eşlemeleri aynı kayıtları görmeye devam eder. `OneBrandList` dışında kiracılar arası yazım yoktur, denetim salt okumadır. Canlıda pazaryeri başına tek bağlantı var (20 Aralık 2026): her okuma depoyu yerinde değiştirir. Okuyucular satırı olmayan bir anlık görüntüye listeyi yalnız depo aynı karma ve sayıyı tutarken verir; marka seçicisi depo cevap veremezse boş liste yerine hata gösterir (`REFERENCE_LIST_UNAVAILABLE`, 503). Satırı olmayan bir anlık görüntü hiçbir zaman depoya kopyalanmaz (`CopyAsync` ve doldurma atlar; aksi halde listeyi boşaltırdı). Ortak deponun kayıt tablosu (`shared_reference_items`) `catalog_requirements_changed` bildirimini verir (migration `20261220150000_NotifyRequirementChangesFromSharedReferenceStore`): bir alanın adı ya da zorunluluğu değişince API'nin gereksinim önbelleği hemen temizlenir. Liste satırı (`shared_reference_lists`) her okumada okuma zamanıyla güncellendiğinden onda tetikleyici yoktur; hiçbir şeyi değiştirmeyen bir okuma kayıt tablosuna yazmaz, önbelleği de temizlemez. Saklama güncel anlık görüntüyü silmez (`JobRetentionService.PurgeStaleReferenceSnapshotsAsync` yalnız güncel olmayan, bir günden eski ve eşlemesiz olanları siler); sıfırlamalar ve bağlantı silme bağlantının anlık görüntülerini siler, ortak depoya dokunmaz. Geri dönüş tek ayarla: `References:SharedStore:ConnectionWrites=true` (compose `MARKETPLACEHUB_SHARED_REFERENCE_CONNECTION_WRITES`), okumalar bağlantıya D6 öncesindeki gibi yazar ve satırı olmayan bir anlık görüntü (liste değişmemiş olsa da) bir sonraki okumasında satırlarını geri alır; okunmayan listeler için ve D6 öncesi koda dönmek için bağlantı satırları depodan geri yazılır (`docs/RUNBOOK-GERI-ALMA.md` §14).

**Tek marka okuması (`References:SharedStore:OneBrandList`, varsayılan açık).** Marka listesi bütün satıcılar için aynıdır ve Trendyol'da 800 binden çok kayıttır. Anahtar açıkken onu pazaryerinden yalnız kurulumun kendi çalışma alanı (`HostWorkspace`) okur; öteki çalışma alanlarının marka okuması pazaryerine hiç gitmez, ortak deponun sürümünü alır (`JobProcessing/SharedBrandList.cs` › `TakeAsync`): bağlantının anlık görüntüsü deponun karmasını, sayısını ve okuma zamanını taşır, kendi satırı olmaz, eşlemeleri yeniden doğrulanır. Pazaryerini yine kendisi okuduğu durumlar: depodaki liste 10 günden eski (sahibin mağazası kapalı ya da okuması düşüyor); liste ekrandan istendi (işin `TriggerType`ı `user`; ilk kurulumun okumaları sayılmaz) ve depodaki liste bir günden eski; bağlantının kendi listesi depodakinden yeni ve farklı; `ConnectionWrites` açık; öteki çalışma alanı yok. Depo değişirken onu izleyen öteki bağlantılar aynı işlemde yeni sürüme geçer (`JobProcessing/SharedBrandFollowers.cs`): anlık görüntüleri yeni karmayı alır (okuma zamanları kendi haftalık okumalarınındır; o okuma geri gelen markanın eşlemesini listeye taşır), markası kaybolan ya da adı değişen eşleme önceki kaydını kendi `RETIRED-` anlık görüntüsünde tutar. Üç durumda depo yine yerinde kalır ve okuyan listeyi kendi satırlarında tutar: sürümü kurulumun kendi çalışma alanı tutuyorsa (onun listesini yalnız kendi okuması değiştirir), okuma küçülme kuralının izin verdiğinden fazla eksikse (onay tek çalışma alanınındır), bir bağlantı sürümü güncel olmayan bir anlık görüntüyle tutuyorsa. Kapatmak: öteki çalışma alanları bir sonraki okumalarında listeyi yine pazaryerinden okur; veri değişmez.

**D7: bağlantıların eski kopyaları ve marka indeksleri kalktı (20 Aralık 2026).** Migration `20261220160014_DropConnectionCopiesOfSharedReferenceLists` (D6 canlıdayken çıkar: genişlet-daralt'ın ikinci adımı). (1) `integration.reference_items` üzerindeki iki marka arama indeksini düşürür (`IX_reference_items_brand_name_prefix` 182 MB, `IX_reference_items_brand_name_trigram` 87 MB; `CONCURRENTLY`, okuma ve yazmaları bekletmez); marka araması ortak tablonun kendi indekslerini kullanır. (2) Ortak deponun **kayıt kayıt aynen** tuttuğu güncel listelerin bağlantı satırlarını siler: aynı pazaryeri, ortam, tür, kapsam, içerik karması ve kayıt sayısı, kayıtların hepsi depoda, bağlantıda sayısı kadar satır ve hiçbiri depodakinden hiçbir sütunda (`NormalizedName`, `PayloadHash`, `SortOrder` dahil) farklı değil; tek kayıt tutmazsa o listenin hiçbir satırı silinmez (`DeleteCopiesSql`). Silmeden önce aynı işlemde `shared_reference_lists` SHARE kipinde kilitlenir; listeyi değiştirecek bir D6 okuması silme bitene kadar bekler. Canlıda (21 Ara 00:57Z, salt okunur sorgu, migration'ın kanıtının aynısı) 969 güncel anlık görüntünün 1.040.731 satırı, hepsi bu kurala kayıt kayıt uyuyor (Trendyol 864.771, Pazarama 111.575, Hepsiburada 53.739, n11 5.627, PTT AVM 5.019); depoda aynen tutulmayan satırlı güncel liste 0; Shopify'ın 24 satırı kalır. Güncel olmayan anlık görüntüler, Shopify'ın kendi tipleri, eşlemelerin tuttuğu `RETIRED-` satırları, `PENDING-` ara satırları, `SUPERSEDED-` ve deponun aynen tutmadığı listeler kalır. Okuyucular bu listeleri zaten ortak depodan okuyordu; okunan değişmez (`SharedReferenceStorePostgreSqlTests.D7.cs`). Silinen yer tabloda kalır (autovacuum yeniden kullanır); diske geri vermek sahibin isteğe bağlı `VACUUM FULL` adımıdır (`docs/RUNBOOK-GERI-ALMA.md` §14). `Down` silinen satırları değil, deponun o anki sürümünü yeni kimliklerle geri yazar: deponun hâlâ anahtar, karma ve sayıyla tuttuğu ve satırı olmayan her güncel anlık görüntüye (`RestoreCopiesSql`); deposundaki listesi bu arada değişmiş bir anlık görüntü bir şey geri almaz. Sonra iki indeksi `CONCURRENTLY` yeniden kurar; canlıda elle aynı adımlar §14'te. Ölçüm kodu kaydındaki `shared-reference-store` ailesi kapandı. Doldurma (`SharedReferenceBackfill`) kalır: satırı olan bir güncel liste (geri dönüş ayarıyla okunmuş) depoda yoksa onu alır.
