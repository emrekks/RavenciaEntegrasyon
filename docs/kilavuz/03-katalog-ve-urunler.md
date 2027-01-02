[İşleyiş Kılavuzu](../ISLEYIS-KILAVUZU.md) › Bölüm 3

# 3. Katalog ve Ürünler

Sık geçen dosyalar: `ProductEditorPages.tsx` (ürün düzenleyici), `ProductsPage.tsx` (liste), `MappingPages.tsx`
(Eşleştirmeler), `CatalogService.cs`, `CatalogImportService.ProductImport.cs` (içe aktarma işleri), `MarketplaceSalesService.cs`.

## 3.1 Model, renk kartı, varyant

_Son doğrulama: 9 Aralık 2026._

| Kavram | Ne olduğu | Kaynak |
|---|---|---|
| **Model** | `catalog.product_models` tablosunda bir satır: aynı **marka** + aynı **model kodu** taşıyan ürün kartlarının tamamı. Anahtar marka + model kodudur; model kodu büyük/küçük harf, boşluk ve ayraç farkı gözetmeden karşılaştırılır ("abc-01" = "ABC 01"). Farklı markada aynı model kodu ayrı modeldir; ikisi de açılır, uyarı yoktur (tekil indeks `(TenantId, BrandId, ModelCodeKey)`, migration `20261117181003_ProductModelCodeKeyPerBrand`). Markası boş ama kodu olan kart bağlı olduğu modelde kalır, yoksa o kodun tek markalı modeline katılır. Model kodu boş kart kendi tek kartlık modelini alır. Kartı kalmayan model silinir. | `ProductModelLinks.cs` › `ProductModelLinks`; `ProductFamilyKeyPolicy.cs` |
| **Renk kartı** (ürün kartı) | Modelin her rengi sunucuda ve pazaryerinde ayrı bir üründür (Trendyol: renk başına bir içerik). | `family-gallery-save.ts` › `familyGalleryPlan` |
| **Varyant** | Bir renk kartının bedeni/satış satırı: kendi barkodu, stok kodu, stoğu, fiyatları, maliyeti, desisi ve görsel listesi. | `VariantGroupsSection.tsx` › `VariantGroupsSection` |
| **Tek Ürün** | Varyantları üretilmeden kaydedilmiş kartın seçeneksiz tek satırı. Birden çok seçenek satırı üretilince bu satırın yerini alırlar; kodu ve stoğu yeni satırlara dağıtılmaz. | `variant-generation.ts` › `generatedRowsReplacePlaceholder` |

**Model kartının sekiz alanı** (sahip kararı, 17 Kas 2026): Ürün Adı, Açıklama, KDV (oran + dahil mi), Desi, Teslimat
Süresi, Garanti, Marka, Kategori. Bu değerler modeldedir; hiçbir renk ya da varyant kendi değerini tutmaz, hepsi modelden
alır (`ModelMirror.cs` › `ModelMirror`; `EffectiveCatalog.cs` › `EffectiveCatalog`). Bir rengin adı modelin adıdır, içindeki renk kelimesi o rengin
kelimesiyle değişir ("Kadın Bordo …" → "Kadın Siyah …"). Kategori özellikleri de model düzeyinde tutulur
(`product_model_attributes`). Renk, varyant kodları, stok, fiyatlar, maliyet ve görseller kartta/satırda kalır.

- **Okuma**: ekranlar, raporlar, faturalar, Excel ve pazaryeri gönderimleri kartı ve varyantı
  `EffectiveCatalog` üzerinden okur. **Yedi alan yalnız modelden** gelir: açıklama, KDV oranı, KDV dahil mi, desi (bütün renk
  ve bedenler için tek değer; bedene özel desi yok), teslimat süresi, garanti, marka, kategori (`EffectiveCatalog.Products`,
  `EffectiveCatalog.Variants`). **Ad kartta kalır**: her renk kartı kendi adını taşır (pazaryerlerindeki adlar bunlardır);
  hiçbir okuyucu adı modelden türetmez, modelin adı bir kartın adının üstüne yazılmaz. Desisi olmayan modelin
  desisi "bilinmiyor" okunur. Fatura satırı, pazaryeri oran bildirmediyse modelin KDV'siyle kesilir; o da
  bilinmiyorsa fatura durur; bildirilen oran modelinkinden farklıysa da durur ve oranı sahibe sorar (4.4).
- **Pazaryerine giden KDV her zaman modelinkidir** (`OfferModelVat.cs`): ürün açma ve güncelleme istekleri, PttAVM'nin fiyat-stok
  isteği ve KDV hariç tutulan bir mağaza fiyatına eklenen KDV modelin oranını taşır. Mağaza kaydında (teklifte) duran oran
  gönderilmez. Modelin KDV'si boşsa KDV isteyen gönderim durur ve oranı ister (`VAT_RATE_REQUIRED`); %0 ya da tahmini oran gitmez.
  Stok gitmeye devam eder: PttAVM'nin fiyat-stok isteğinde yalnız KDV alanı boş bırakılır, KDV hariç tutulan fiyat gönderilmez.
  Tek istisna PttAVM'de KDV hariç tutulan fiyattır: fiyatı bilinmeyen ürünün stoğu da gönderilmez, çünkü panel PttAVM'ye stoğu
  geçerli fiyatla birlikte yollar (fiyatsız stok isteğinin oradaki fiyatı koruduğu kanıtlı değil). KDV taşımayan güncelleme
  (ör. PttAVM'de yalnız Açıklama, Hepsiburada'da Teslimat) boş KDV yüzünden durmaz; Hepsiburada'da Teslimat'la birlikte başka
  bilgi seçildiyse ürün paketi bekler, nedeni yazılır, Teslimat gider (`RequiredAttributeGaps.cs`). Modelin KDV'sini değiştirmek
  tek başına bir şey göndermez; yeni oran bir sonraki KDV gönderiminde gider.
- **Sahibin kaydı** (ürün düzenleyici, Excel ürün dosyası, Toplu Değer Ata, API): bir renge verilen değer modele yazılır ve
  aynı işlemde modelin bütün renklerine ve varyantlarına kopyalanır; yalnız kaydın değiştirdiği alanlar yazılır. Toplu Değer
  Ata ve Excel sonucu "Model İçindeki N Renge Uygulandı" diye kaç renge ulaştığını söyler. Aynı kayıtta bir modelin renklerine
  farklı değer verilirse model değişmez ve fark bildirilir (Excel bu satırları baştan reddeder, 3.12).
- **Marka değişikliği** bütün modeli o markaya taşır; o markada aynı model kodlu model zaten varsa reddedilir, hiçbir şey
  birleştirilmez ("Bu Markada Aynı Model Kodu Zaten Var …", `MODEL_CODE_TAKEN_IN_BRAND`; `ModelCodeUniquenessPolicy.cs` › `BrandCodeTakenCode`).
- **Marka ve model kodu aynı kayıtta** (editör, Excel satırında Marka + Model Kodu) değişirse kod, kartın **yeni** markasında
  aranır: o markanın modeli kodu tutuyorsa kayıt reddedilir, birleştirilmez (Excel `PRODUCT_TRANSFER_MODEL_CODE_TAKEN`); panelde
  henüz olmayan marka kod tutmaz. Son korumalar `ProductModelLinks` içinde (kod yayılımı ve eşleştirme).
- **"Kod kullanımda mı" kuralı eşleştirmeyle aynıdır** (`ProductModelLinks.LinkBrand`): markasız kart için kod, markasız bir
  kart onu tutuyorsa ya da kodun tek bir markalı modeli varsa (kart oraya katılırdı) kullanımdadır; iki marka tutuyorsa serbesttir.
  Yeni Ürün alanı ("Kullanımda: …"), editör/Excel kod değişikliği ve pazaryeri çekiminin kod değişikliği aynı kuralı sorar
  (`ModelCodeOwnership.cs`).
- **Pazaryerinden ürün çekimi** var olan modeli değiştirmez: farklı değerle gelen renk modelin değerini alır (kopyası geri
  yazılır). Yalnız modelde henüz olmayan (bilinmeyen) bir değeri doldurabilir. Çekimin mağaza kaydına (teklife) yazdığı KDV modelinkidir;
  modelde yoksa pazaryerinin bildirdiği, o da yoksa kaydın eskisi kalır. Hiçbiri yoksa kayıt KDV'si **bilinmiyor** olarak açılır (%0
  yazılmaz) ve `OFFER_VAT_UNKNOWN` uyarısı modelin KDV'sini ister (`CatalogImportService.CatalogOfferVatRate`). Fark yalnız **KDV** içinse
  `PRODUCT_MODEL_VALUES_DIFFER` uyarısı açılır (model, renk, iki değer; fatura modelin KDV'siyle kesilir); ad, açıklama, desi,
  kategori, garanti, teslimat ve marka farkı uyarı açmaz. Boş ya da bilinmeyen gelen değer fark sayılmaz. Uyarı İşlem Takibi ›
  Sorunlar'ın "Diğer (Sayılmaz)" türünde durur ve oradan elle kapatılamaz. Onu yalnız modele verilen KDV kapatır: düzenleyicide yeni bir KDV
  kaydetmek ya da modelin KDV'si doğruysa **Toplu Değer Ata › KDV Oranı** ile aynı oranı vermek (kart değişmez). Düzenleyicide KDV'yi
  değiştirmeden ya da başka bir alanı kaydetmek kapatmaz (`ModelMirror.cs` › `ApplyAsync`).
- **Yeni model** değerlerini **ilk getirilen karttan** alır; o kartın bilmediği alan, onu bilen sonraki karttan gelir; oylama
  yapılmaz. Sıra belirlidir: daha önce çekilmiş kartlar önce (oluşturma zamanı), sonra bu çekimde pazaryerinin gönderdiği
  sayfa/satır sırası, sonra renk anahtarı, dış kimlik ve kart kimliği; aynı katalog sıfırdan iki kez çekilirse aynı model
  oluşur (`ProductModelLinks.cs` › `FirstBroughtIn`; `ProductModelValues.cs` › `ModelDesi`).
- **Otomatik yollar** (deploy yenilemesi, Worker açılış geçişi, gece model taraması) bu sekiz alanın hiçbirini yazmaz ve
  pazaryeri bağlarını işaretlemez. Kart kopyaları yazılmadığı ve okunmadığı için kopya-model farkı aranmaz ve uyarı açılmaz
  (açık kalmış bir `product-model-gap:` uyarısını gece taraması kapatır);
  renklerin kategori özellikleri farklıysa uyarı açılmaz, yalnız loglarda sayılır.
- **Eşzamanlı kayıt**: model alanı veren kayıt, kart yazmadan önce ilgili model satırlarını kimlik sırasıyla kilitler; iki
  kardeş renk kaydı sırayla çalışır. Yine de kilitlenme (deadlock) olursa Toplu Değer Ata ve Excel modeli "İşlem sırasında başka
  bir kayıtla değişti" diye atlar, pazaryeri çekimi modeli yeniden dener (`ProductModelLinkCapture.cs` › `LockPendingModelsAsync`; `CatalogImportService.ProductImport.cs` › `retryModel`). Model satırını bekleyen kayıt en çok 30 sn bekler
  (55P03); editör (Yeni Ürün dahil) ve diğer API yolları bunu `SAVE_CONFLICT_RETRY` 409 "Tekrar deneyin" diye yanıtlar, 500 değil
  (`ProductEditorRules.SaveConflict`, `ApiExceptionHandler`).
- **Model alanları yalnız modelde** (sahip kararı, 29 Kas 2026): kartın açıklama,
  kategori, KDV oranı/dahil, garanti ve teslimat sütunları EF'de eşlenmez (veritabanında durur, okunmaz ve yazılmaz); varyantın
  desi sütunu da eşlenmez: desi yalnız modelindir, desisi olmayan model "bilinmiyor" (null, asla 0) okunur. Ad ve marka kartta yazılmaya devam eder (ad rengin kendi adı, marka
  kartın modele bağı). Okuyucular `EffectiveCatalog` (`CatalogCard`, `CatalogVariant`) okur.
- **Yazma kanalı**: yazıcılar (düzenleyici, Excel, dosya ve pazaryeri içe aktarımı, Toplu Değer Ata, yeni renk) değeri kart
  özelliğine yazmaz, `AppDbContext.GiveModelVat / GiveModelCategory / GiveModelWarranty / GiveModelDeliveryDays /
  GiveModelDescription / GiveModelDesi` ile **kartın modeline verir** ve yalnız gösterilen (modelin) değerinden farklıysa verir.
  Kayıt model satırlarını kimlik sırasıyla kilitler, modeli aynı işlemde yazar (`ProductModelLinkCapture.Capture`,
  `ModelMirror.ApplyAsync`); bir kaydın vermediği alan modele yazılmaz. Düzenleyici formun açıldığı andaki tüm ortak
  alanları gönderir: arada başka bir kayıt modelin bir alanını değiştirdiyse düzenleyicinin kaydı `FAMILY_CHANGED` ile
  reddedilir (aile sürümleri, `LoadedFamilyVersions`), böylece arada yazılan değer geri dönmez; aile sürümü göndermeyen bir
  API çağrısı bu korumayı almaz. Verilen değer izlenen karta/varyanta bağlıdır: `ChangeTracker.Clear`, ayırma ya da satırın
  yeniden yüklenmesi onu düşürür, içe aktarmada her model boş kayıtla başlar; sonraki ilgisiz bir kayda sızmaz. Yeni kart, nesne başlatıcıdaki değerleriyle (`Product.OpeningOf`) modelini açar ya da modeline getirir. Modelin
  aldığı alan için diğer renklerin pazaryeri bağları "düzenlendi" işaretlenir; Ürün Hareketleri kart başına eski (modelin)
  ve yeni değeri yazar. Başarısız bir kayıttan sonra verilen değerler aynı bağlamda yeniden denenince uygulanır. Yeni model
  açan yollar (uzlaştırma, kodu silinen kartın kendi modeli, Marka Listesi sıfırlaması) bulunduğu modelin değerlerini alır;
  Worker'ın günlük garanti kontrolü modele bakarak yalnız sayar (`ProductWarranty.CountEmptyAsync`). Geri alma:
  `RUNBOOK-GERI-ALMA.md` bölüm 12.

**Her kartın bir modeli vardır**: kart kodlu ise markasının o koddaki modeline, kodsuzsa (taslak dahil) kendi modeline
(`#<kart kimliği>`) bağlıdır. Yeni kart kaydedilirken modeli aynı kayıtta, karttan önce yazılır; kodu silinen kart doğrudan
kendi modeline geçer (`ProductModelLinkCapture.GiveNewCardsModels`, `GiveOwnModelsAsync`). Veritabanında
`catalog.products.FamilyId` NOT NULL (`20261127111010_ProductFamilyRequired`); model bağı `ON DELETE RESTRICT`
(`20261127170948_ProductFamilyRestrict`), yani kartı olan bir model silinemez. "Kartı kalmayan modeli sil" adımı kartı
okuma anında göremediği eşzamanlı yeni bir kartla karşılaşırsa veritabanı silmeyi reddeder (restrict_violation); adım
kayıt noktasına dönüp yeniden dener ve modeli korur, üç denemede de reddedilirse kayıt "Model silinemedi … tekrar deneyin"
(`PRODUCT_MODEL_GAINED_CARD`, 409) diye durur (`ProductModelLinks.DeleteModelsWithoutCardsAsync`). Ürün silme, Bağlantıyı Sil, Tam Sıfırlama ve Ürünler sıfırlaması önce
kartları siler; Marka Listesi sıfırlaması kartları önce modelden ayırır (`PanelFactoryResetInventory.Detaches`). Migration
modelsiz kart bulursa sayısını yazıp hiçbir şeyi değiştirmeden durur (`RUNBOOK-GERI-ALMA.md`).
**Marka** kopya değildir: kartın `BrandId` alanı modele bağlanma anahtarıdır (uzlaştırma, `ProductFamilyScope`) ve kartta
yazılır. **Ad** kartındır (sahip kararı, 27 Kas 2026): her renk kartının adı kendi sütunudur; okuyucular ve SQL
arama/sıralama onu okur.

**Yeni renk eklenirse** aynı kayıtta o renge yeni renk kartı açılır; açılan kartın alanları kopyalanır, başlıktaki renk
kelimesi yeni renkle değişir (yoksa sona eklenir), Trendyol Web Color kopyalanmaz (`ProductFamilyNewColorCard.cs` › `ProductFamilyNewColorCard`).
Yeni satır rengini taşıyan karta gider; hiçbir satır başka rengin kartına düşmez (`ProductFamilyVariantPlacement.cs` › `ProductFamilyVariantPlacement`).

**Sınırlar**: bir ürün en çok **2 seçenek grubu** kullanır (`OPTION_LIMIT_EXCEEDED`, `ProductEditorSaveService.cs` › `ValidateVariantOptionsAsync`). Kategoride
seçenek rolünde başlık tanımlıysa yalnız onlardan seçilebilir (`OPTION_MAPPING_REQUIRED`, `ProductEditorSaveService.cs` › `ValidateVariantOptionsAsync`).
Tek kayıtta en çok 1000 varyant (`ProductEditorSaveService.cs` › `CreateProductAsync`).

## 3.2 Zorunlu alanlar, Taslak ve kaydetme

_Son doğrulama: 9 Aralık 2026._

**11 zorunlu alan** (sahip kararı, 10–11 Kas 2026; `required-fields.ts` › `requiredEditorFieldLabels`):

| # | Etiket | Not |
|---|---|---|
| 1 | Ürün Adı | en çok 320 karakter (`ProductEditorSaveService.cs` › `ValidateProductReferencesAsync`) |
| 2 | Marka | yalnız etkin marka listelenir |
| 3 | Panel Kategorisi | yalnız etkin **yaprak** kategori (`ProductEditorSaveService.cs` › `ValidateProductReferencesAsync`) |
| 4 | Model Kodu | |
| 5 | Stok Kodu | **Barkodları Otomatik Oluştur** açıkken ya da kartta birden çok varyant varken sorulmaz (`required-fields.ts` › `missingRequiredEditorFields`) |
| 6 | Barkod | aynı istisna |
| 7 | Desi | 0'dan büyük, en çok 9.999, en çok iki ondalık; her yolda aynı sınır (`ProductDesi.cs`) |
| 8 | Garanti Süresi | 0 = garanti yok; boş = eksik |
| 9 | Teslimat Süresi | 1–30 gün |
| 10 | Liste Fiyatı | 0'dan büyük olmalı |
| 11 | Satış Fiyatı | 0'dan büyük olmalı |

Ayrıca **KDV Oranı** her kartta zorunludur (taslak hariç): yeni kart, satışa açılan taslak ve Yayınla "Zorunlu Alan Eksik" uyarısıyla
durur, sunucu da reddeder (`ProductEditorSaveService.cs` › `CreateProductAsync`). KDV'si boş bir kart Ürün Düzenle'de **boş ve
"zorunlu ve boş" işaretli** açılır, oran tahmin edilmez; taslak olmayan kartta **Kaydet** ve **Hızlı Güncelle** durmaz, sonuç eksiği
söyler (sahip kararı, 24 Ara 2026; `ProductSaveChecks.cs` › `CheckModelFieldsAndReferences`). KDV'si boş kartta bir mağazanın ilk özel
fiyatı yazılmaz ve nedeni yazar; panel fiyatını izleyen mağazaya fiyat modelin KDV Dahil mi değeriyle gider, mağazanın kendi fiyatı kendi değerini korur (fiyat çekimi, Excel'den gelen ve Toplu Düzenleme'de yazılan panel fiyatı onu modelinkine çevirir); Fiyat Hesapla öneri vermez. KDV oranları: 0, 1, 8, 10, 20 (`BulkProductFields.cs` › `VatRates`).
Ürün Adı'nın 100 karakter sınırı yalnız Trendyol ya da Pazarama'ya, model kodunun 40 karakter sınırı yalnız Trendyol'a yayınlarken, Web Color kuralı yalnız Trendyol'a yayınlarken ya da **Hızlı Güncelle** ile ürün bilgisi gönderirken durdurur
(`validate-editor.ts` › `validateEditor`).
Mesajlar: "Zorunlu alanları doldurun: …", alan altında "{Etiket} zorunludur." ya da "{Etiket} 0'dan büyük olmalı."
Eksik alanla açılan kart yine açılır, alan kırmızı çerçeveli kalır.

**Kaydetme düğmeleri** (`EditorSubmitBar.tsx` › `EditorSubmitBar`):

| Düğme | Nerede | Davranış |
|---|---|---|
| **Taslak Olarak Kaydet** | yeni kart ya da taslak | Zorunlu alanlar eksik olsa da kaydeder; hiçbir şey göndermez. 1–30 dışında yazılmış Teslimat Süresi kaydı durdurur; boşsa 1 gün yazılır, bildirim söyler ve eksikler arasında saymaz. |
| **Ürünü Oluştur** | yeni kart | Zorunlu alan eksikse kart **kendiliğinden taslak** olur ve eksikler bildirilir; tamsa satışa açık oluşturulur. |
| **Kaydet** | mevcut kart | Taslakta: eksik varsa taslak kalır, tamsa kartı **satışa açar** (alt şerit "Taslak ürün · Kaydet ile satışa açılır"). Satışa açık/kapalı kartta: eksik alan varsa kayıt **durur**, kart taslağa düşmez. |
| **Enter** (bir kutudayken) | mevcut kart | **Kaydet** gibi kaydeder, taslakta **Taslak Olarak Kaydet** gibi. Arama kutusunda, onay kutusunda, açık pencerede ve Barkod / Stok Kodu kutusunda (barkod okuyucu) kaydetmez; Toplu Değiştir penceresinde **Uygula** yerine geçer. Yeni kartta hiçbir adımda bir şey yapmaz (telefonda da): kart yalnız düğmesiyle oluşur. Enter hiçbir yerde yayınlamaz (`editor-enter.ts` › `enterDoesNothing`). |
| **Yayınlamaya Devam Et** | 3. adım (Ürün Varyantları) | Kaydetmez, göndermez; kod ve zorunlu alan kontrolünden sonra 4. adıma (Yayınlama) geçer. Önceki adımlarda aynı düğme sonraki adımın adını taşır (Kategori Özelliklerine / Varyantlara Devam Et) ve kontrolsüz geçer. |
| **Hızlı Güncelle** | mevcut, taslak olmayan kart | 3.13 |

**Taslak kuralları** (`ProductDraftPolicy.cs` › `ProductDraftPolicy`):

- Taslak **hiçbir pazaryerine gönderilmez** ("Taslak ürün pazaryerine gönderilemez. Önce zorunlu alanları tamamlayıp ürünü
  Kaydet ile kaydedin.").
- Taslak **stok sayımlarına girmez** (Stokta Yok, Düşük Stok, Toplam Stok, Stok raporu).
- Yalnız yeni kart ya da zaten taslak olan kart taslak kaydedilebilir; satışa açık/kapalı kart taslağa alınamaz
  (`PRODUCT_DRAFT_NOT_ALLOWED`, `ProductEditorSaveService.cs` › `UpdateProductAsync`).
- Taslak kategori zorunlu özelliklerini ve KDV'yi eksik taşıyabilir, bu hâliyle yeni beden ve renk de alır; kod biçimi ve benzersizliği
  yine denetlenir. Kategorinin zorunlu seçenekleri (Renk, Beden) yeni satırda taslakta da aranır: satır, kendi renginin satıştaki
  kartına gidebilir (`ProductSaveVariantWrites.cs` › `CheckRequiredAttributesOfNewVariants`).

**Kategorinin zorunlu özellikleri** (Menşei gibi; 11 alandan ayrı) kaydı şöyle etkiler (sahip kararı, 23 Ara 2026):

- Satıştaki ya da kapalı kartta boş özellik **Kaydet'i ve Hızlı Güncelle'yi durdurmaz**, kartın yeni bedeni de onsuz kaydedilir. Alanın
  altında "Zorunlu ve boş" yazar, kayıt sonrası bildirim boş alanı adıyla söyler ve mağazanın varsayılanı yoksa o alanı isteyen
  gönderimin beklediğini ekler; yalnız ipucu taşıyan bildirim 12 saniye durur, ret ya da kalan alan taşıyan kapatılana kadar kalır
  (`ProductSaveChecks.cs` › `CheckModelFieldsAndReferences`; `validate-editor.ts` › `emptyRequiredAttributesHint`;
  `product-publication-submit.ts` › `productSaveFeedback`).
- Yeni kart, satışa açılan taslak ve **Yayınla** boş özellikle durur; yeni varyantın Renk/Beden özelliği her kayıtta aranır.
- Pazaryeri gönderiminde neyin gidip neyin kaldığı 3.13'tedir.

**11 zorunlu alan sunucuda da tutulur** (12 Kas 2026; `ProductRequiredFields.cs`, mesajlar düzenleyicininkiyle aynı):

- **Yeni kart** satışa açık ya da kapalı kaydedilirken alanlardan biri eksikse reddedilir (`PRODUCT_REQUIRED_FIELDS_MISSING`,
  422, alan altı mesajlarıyla); eksikli kart yalnız taslak olarak kalır — düzenleyicinin **Ürünü Oluştur**'u bu yüzden
  kartı taslağa çevirir (`ProductEditorSaveService.cs` › `CreateProductAsync`).
- **Mevcut kart** satışa açık/kapalı kalıyorsa, kaydı bir alanı boş bırakacaksa reddedilir; taslağa düşmez
  (`ProductEditorSaveService.cs` › `UpdateProductAsync`). Garanti Süresi'nde sunucu "0" ile "boş"u ayıramaz (kart ikisini de "garanti yok" tutar);
  saklı kartta verilmiş sayılır.
- **Excel içe aktarma** taslak olmayan kartın **Model Kodu**'nu ("Model Kodu zorunlu alandır; taslak olmayan üründe silinemez."),
  hiçbir kartın da **Desi**'sini silemez (`ProductTransferApplyRun.cs` › `PRODUCT_TRANSFER_REQUIRED_FIELD`).
- **Toplu Satışa Aç** (sahip kararı, 13 Kas: "eksik olanı atlasın, bildirsin"): zorunlu alanı tam olan kartlar satışa açılır,
  eksikli kapalı kart **atlanır** ve adı, model koduyla ve eksik alanlarıyla bildirimde listelenir ("N renk kartı eksik alan
  nedeniyle satışa açılmadı: … Ürün düzenleme ekranından tamamlayıp tekrar deneyin."; bildirimdeki **Eksik Ürünleri Göster**
  bağlantısı kapalı kartları açar); atlanan kart seçili kalır, tekrar denenebilir (`CatalogBulkEditService.cs` › `BulkSetStatusAsync`;
  `required-fields-skip.ts` › `requiredFieldsSkipNotice`). **Toplu Değer Ata › Satış Durumu** aynı kuralı uygular (`CatalogBulkEditService.cs` › `ApplyBulkFieldAsync`).
  Toplu Satışa Kapat zorunlu alana bakmaz.
- **Platformdan Ürün Çek** yeni ürünü zorunlu alan denetimi olmadan **normal (satışa açık) kaydeder, taslak açmaz** (sahip
  kararı, 13 Kas); eksik alan sonradan düzenleyicide tamamlanır, kayıt satışta olduğu için düzenleyicide Kaydet eksik alan varken
  durur (`CatalogImportService.ProductImportUpsert.cs` › `UpsertCatalogProduct`).

## 3.3 Stok kodu, barkod, model kodu

_Son doğrulama: 9 Aralık 2026._

- **Model kodu benzersiz**: yeni kart (taslak ve kopya dahil) katalogda başka kartın model kodunu alamaz: "Bu model kodu
  '{ürün}' ürününde kullanılıyor. Yeni renk veya beden eklemek için o ürünü düzenleyin." (`MODEL_CODE_IN_USE`,
  `ModelCodeUniquenessPolicy.cs` › `ConflictCode`). Bu denetim markaya bakmaz. Düzenleyici kaydı ya da Excel yüklemesi model kodunu başka
  ürünün koduna çevirirse de reddedilir (`MODEL_CODE_CHANGE_IN_USE`); düzenleyicinin kendi kodu altında satır eklemesi ve
  pazaryeri çekimleri denetlenmez. Değişen model kodu modelin bütün renklerine geçer; dosyayla
  tek yeni kod yazıldığında dosyada olmayan renkler de geçer (birden çok kod: 3.12). En çok 160 karakter.
- **Stok kodu** her varyantta olmalı ve hesap içinde benzersiz (`SKU_CONFLICT_REVIEW_REQUIRED`, `ProductEditorSaveService.cs` › `CreateProductAsync`, `ProductEditorSaveService.cs` › `UpdateProductAsync`).
- **Barkod** ürün içinde ve katalogda benzersiz (`BARCODE_CONFLICT_REVIEW_REQUIRED`, `ProductEditorSaveService.cs` › `CreateProductAsync`, `ProductEditorSaveService.cs` › `UpdateProductAsync`).
- Stok kodu ve barkod en çok 160 karakterdir; uzunu reddedilir, ileti hangi alan olduğunu ve kodun başını yazar (`ProductEditorRules.cs` › `CodeTooLong`).
- Karşılaştırmada aksanlar düşer, ı→I, büyük harf, diğer karakter dizileri tek tire (`platform-code-rules.ts` › `variantCodeMatchKey`).
  Tabloda aynı kod iki satırda ise alan kırmızı yanar; kayıt, kopyalama ve panodan yapıştırma denetimleri de aynı kuralla karşılaştırır.

**Platform kod kuralları** (düzenleyici canlı denetler; ihlal varsa "Düzeltilene kadar Kaydet pasif kalır"; taslak kırmızı
kodla kaydedilebilir; `platform-code-rules.ts` › `barcodeIssue`):

| Platform | Barkod | Stok kodu |
|---|---|---|
| Trendyol, Hepsiburada | zorunlu; ≤40; yalnız harf, rakam, `.`, `-`, `_` | zorunlu; ≤100 |
| Pazarama | zorunlu; ≤500 | zorunlu; ≤100 |
| PttAVM | zorunlu; ≤250 | zorunlu; ≤100 |
| Shopify | isteğe bağlı; doluysa ≤40, aynı karakter kuralı | zorunlu; ≤100 |
| N11 | kural yok | zorunlu; ≤255 |

**Barkodları Otomatik Oluştur** (`variant-generation.ts` › `buildVariantGenerationDefaults`): model kodu büyük harfe çevrilir, Türkçe harfler
sadeleşir, boşluk "-" olur, yalnız A-Z, 0-9, ".", "-", "_" kalır; sonuna "-" ve iki haneli sıra eklenir (MZ070-01,
MZ070-02…). Barkodda ya da stok kodunda kullanılmış numara atlanır; en çok 40 karakter. **Stok kodu = barkod.** Kapalıyken yeni satır boş kodla gelir.
Kolon menüleri: **Boş Barkodlara Yapıştır**, **Tüm Barkodları Panodan Değiştir**, **Eksik Stok Kodlarını Doldur**,
**Barkodları Stok Koduna Uygula**. Varyantlı kartta üstteki Stok Kodu/Barkod alanları salt okunurdur.

## 3.4 Ürünler listesi

_Son doğrulama: 9 Aralık 2026._

Başlık "Ürünler"; üst düğmeler **İçe / Dışa Aktar** (dar ekranda "Excel"), **Platformdan Ürün Çek** ("Ürün Çek"),
**Yeni Ürün Ekle**. Özet kartları: Toplam Ürün, Stok Adedi, Aktif Ürün, Taslak Ürün, Stoksuz Ürün, Düşük Stok.
Süresi dolmuş (1 saat) sayfa adresi 1. sayfayı açar; yeni süzgeç yüklenirken soluk duran eski satırlar kilitlidir
(`use-product-list-pager.ts` › `useListRowsState`). Kartların ve sekmelerin ipucu neyin sayıldığını söyler: Toplam (Tüm Ürünler), Aktif (Satışa Açık), Stoksuz ve Düşük Stok
renk kartı; Taslak ve Satışa Kapalı model sayar.
**Düşük Stok** kartı pencereyi açar: **Düşük Stok Renkleri** ve **Tükenen Varyantlar**. Liste her açılışta ve sekme değişince sunucudan yeniden
okunur; okunana kadar "yükleniyor" yazar, önceki açılışın listesi gösterilmez (`LowStockDetailsModal.tsx` › `LowStockDetailsModal`).
Satır renktir: birden çok renk taşıyan kart renklerine bölünür, yalnız kurala uyan renkler kendi biten bedenleriyle listelenir (`LowStockDetailsModal.tsx` › `colourRows`).
Bedenler küçükten büyüğe sıralanır (L, XL, 2XL; `LowStockDetailsModal.tsx` › `compareLowStockSizes`).
Filtreler: **Ürün Ara** (ad, stok kodu, barkod), **Stok Durumu**, **Sıralama**, **Platform Durumu** (her platform için
Aktif = tüm varyantlar eşleşti / Kısmi / eşleşme yok), **Temizle**, **Filtrele** (`ProductsPage.tsx` › `ProductsPage`).
iOS uygulamasında Ürün Ara'nın içindeki **Barkod Oku** kamerayla okunan kodu alana yazıp arar (`ProductSearchField.tsx` › `ProductSearchField`).

- **Satır = model**: liste satırları modele göre gruplanır. Satırın küçük resmi aile galerisinin ilk görselidir (asla beden
  tablosu değil) (`product-group-image.ts` › `productGroupImage`).
- **Satırın Varyant tablosu** ("N seçenek / M varyant"e basınca; `ProductVariantCell.tsx` › `ProductVariantCell`): renkler satır, bedenler sütun,
  sonda **Toplam**. Üstte Model Kodu, **Kaydet** ve kapatma çarpısı; bunlar ve beden başlıkları yerinde durur, satırlar altında kayar
  (geniş ekranda en çok 360 px, telefon ve tablette ekranın yarısı).
  - **İşaretleme** yalnız renk adından: satırın tamamı renklenir, yeniden basınca kalkar. Sayılar ve Toplam işaretlemez; işaret yalnız ekrandadır.
  - **Stok yazma**: sayı fareyle tıklanınca (klavyede Enter), dokunmatik ekranda **uzun basınca** kutu olur; eski adet soluk durur, üstüne yazılır.
    Aynı renk ve bedende birden çok varyantı toplayan sayı buradan değişmez.
  - **Kaydet** önce üstte sorar ("N stok kaydedilsin mi? Otomatik gönderimi açık pazaryerlerine de gider."); onaydan sonra yalnız değişen adetleri hızlı düzenlemenin yazma yoluyla gönderir (`variant-stock-set.ts` › `saveVariantStockSets`: ekrandaki adet
    beklenen değerdir, stok arada değiştiyse o varyant reddedilir). Pencere açık kalır; reddedilen hücre yazılan sayıyı tutar ve nedenini söyler.
    Kayıt sürerken hücre açılmaz ve pencere kapanmaz. Kaydedilmemiş hücrenin köşesinde kayıtlı eski adet soluk durur.
  - Kaydedilmemiş sayı varken çarpı, dışarı basma, Esc ya da başka satırın tablosu önce sorar (**Düzenlemeye Dön** / **Sil ve Kapat**).
- **Liste veritabanında sayfalanır** (9 Ara 2026): katalog bellekte hiç gruplanmaz. Satır, kayıtlı model bağıyla (`FamilyId`, yoksa kartın
  kendisi) bulunur, satırın kartı en yeni karttır ve yalnız o sayfanın kartları, varyantları ve stokları okunur; fiyat ve stoğa göre
  sıralanmış sayfalar da SQL'de sıralanır, kesilir ve sayılır. Bir kiracının bağları model kodu kuralıyla aynı gruplamayı vermiyorsa
  (geç ya da belirsiz bağ, aynı kodun iki markası, bağı yazılamamış kart) kartlar kuralın modeliyle veritabanında yeniden eşlenir ve
  aynı SQL listesi çalışır; bellek içi gruplama yalnız testlerde referanstır. Bağ denetiminin sonucu kiracı başına 15 sn tutulur,
  kart ya da varyant kaydedilince hemen düşer (`CatalogProductQueryService.cs` › `FamilyIdMatchesModelCodeRuleAsync`, `WithRuleModelsAsync`).
- **Seçim çubuğu** (seçim varken açılır; `bulk-actions.ts` › `bulkActions`): **Düzenle** (Fiyat Düzenle, Stok Düzenle, Değer Ata),
  **Pazaryeri** (Yayınla, Ürün Bilgilerini Güncelle, Stok ve Fiyatı Gönder, Karşılaştır), **Etiket** (Etiketler), **Durum** (Satışa Aç, Satış Durumunu
  Güncelle, Satışa Kapat), **Diğer** (Seçili Ürünleri Sil: "Yerel katalogdan kalıcı olarak kaldır").
  Silinen ürünlerin görselleri ve beden tabloları silme işleminden sonra dosya temizliğine verilir.
- **Seçim listeye aittir**: süzgeç, arama, sıralama ya da sayfa boyutu değişince seçim boşalır. Tümünü Seç okurken değişirse eski
  listenin ürünleri seçilmez, bildirim "Ürünler Seçilmedi" der (`ProductsPage.tsx` › `ProductsPage`).
- **Uç sınırları menüde** (19 Ara 2026; `bulk-actions.ts` › `bulkItemState`): sunucunun bir istekte aldığından fazlası seçiliyse
  işlem kapalı görünür ve sınırı söyler: Stok ve Fiyatı Gönder en çok 50 model ve 500 kayıt, Satış Durumunu Güncelle 250 model ve
  1.000 kayıt, Karşılaştır 500 model ("En çok 50 model; seçimde 60 model var"). Parça parça giden işlemlerin sınırı yoktur.
- **Liste başlığındaki Toplu İşlemler** (sahip, 19 Ara 2026; `ProductSelectionBar.tsx` › `ProductFilterBulk`, `FilterBulkPanel.tsx` ›
  `FilterBulkPanel`): "Ürün Kataloğu" satırında Sayfa Başına'nın solunda **Toplu İşlemler (N)**; N, başlıktaki "Toplam N model"
  yazısındaki sayıdır. Düğme hep açıktır. Panelin üst satırı sayfanın filtresidir (`FilterBulkFilters.tsx`): Durum, Stok Durumu, Etiket
  (Etiketsiz dahil; ayar simgesi yok), Platform ve kısa Ürün Ara. Tek filtre vardır: panelde seçilen filtre listeyi de süzer,
  sayfada seçilen panelde dolu gelir. Filtre yokken (sayılanlar arama, durum, platform, stok durumu, etiket; sıralama sayılmaz)
  işlemler kapalıdır ve alt satır "Önce Filtre Seçin" der. Filtre seçilince filtredeki bütün ürünler 200'lük sayfalarla okunur ve
  kimlikleri o an sabitlenir: onayda yazan sayı işlemin uygulandığı sayıdır, arada eklenen ürün dahil olmaz. Filtre değişince
  okuma baştan yapılır, yeni okuma bitene kadar işlemler kapalı kalır ("Filtredeki ürünler okunuyor"); filtre boşsa "Filtrede ürün
  yok". Panel ilk basışta yüklenir; metinler "Seçili" yerine "Filtredeki" der, alt satır "Filtredeki N model için 12 işlem". Seçime
  dokunmaz. Telefonda düğme simge ve sayıdır, "Sayfa Başına" yazısı gizlenir; filtre alanları alt sayfada alt alta, gruplar altında
  açılır. Filtrede açık işlemler: Fiyat Düzenle ve Stok Düzenle (kısa pencere, `FilterPriceStockWindow.tsx`: bir kural bütün
  varyantlara; fiyatta Değeri Yaz, Yüzde ve Tutar Artır / Azalt, Panel Fiyatı ya da bir mağaza; stokta Değeri Yaz, Artır, Azalt;
  **Liste Fiyatına da Uygula** ilk açılışta işaretlidir ve liste kutusu boşken çalışır: yüzde ve tutar işlemi liste fiyatına da
  uygulanır (999 / 999'da "%10 artır" iki fiyatı taşır, 1.500 / 999'un indirimi korunur); Değeri Yaz liste fiyatını yalnız yeni
  satış fiyatının altındaysa ona yükseltir (1.500 / 999'a 1.200: 1.500 / 1.200; 999 / 999'a 1.200: 1.200 / 1.200), onay kaç liste
  fiyatının yükseleceğini söyler; yazılan liste fiyatı yazıldığı gibi geçer; aynı seçenek Toplu Düzenleme'nin fiyat satırının altında
  da vardır, orada taslak hücreler yeni liste fiyatını gösterir; fiyatı olmayan, sıfırın altına inen ya da liste fiyatı satışın altında
  kalan varyant nedeniyle atlanır; onay "Filtredeki 223 modelin 3.795 varyantında satış ve liste fiyatı %10 artırılacak.", %30'dan
  büyük değişim ayrıca söylenir; yazılamayan varyantlar bildirimde nedenleriyle), Değer Ata (Uygula bir kez daha sorar:
  "Filtredeki 223 renk kartının KDV oranı %20 yapılacak."; işaret yoksa "…boş olanlara … yazılacak; dolu olanlar değişmez"), Etiketler,
  Satışa Aç ve Satışa Kapat ("Filtredeki N model satışa kapatılacak."), Satış Durumunu Güncelle, Yayınla, Karşılaştır, Stok ve Fiyatı
  Gönder (sınırlarıyla) ve Ürün Bilgilerini Güncelle (3.13). Listede kalıp kapalı olan: "Filtredeki Ürünleri Sil" ("Filtreyle
  silinmez; silmek için ürünleri seçin"). Roller seçim çubuğundakiyle aynıdır.

**Hızlı Stok Güncelleme ve Toplu Düzenleme penceresi** (liste satırından ve seçim çubuğundaki Stok Düzenle, Fiyat Düzenle'den açılır; `ProductQuickEditModal.tsx` ›
`ProductQuickEditModal`):
yazılan değer Kaydet'e kadar taslaktır. Toplu uygulama satırı (işlem, değer, Uygula, Temizle) yalnız iki ve üzeri varyant seçiliyken
alt bölümde açılır. Kaydet'ten sonra kaydedilen varyantların tiki kalkar (Uygula'nın değeri zaten aynı olanlar da); kaydedilemeyen
varyant tiki ve taslağıyla kalır, değeri uygulanmadan işaretlenmiş olan da (`quick-edit-saved-ticks.ts` › `dropSaved`). 120'den çok varyantta
yalnız ekranın yakınındaki satırlar çizilir (`use-near-blocks.ts` › `useNearBlocks`); seçim, Uygula ve Kaydet çizilmeyenleri de kapsar. Birden
çok model toplu okunur (`quick-edit-read.ts` › `readQuickEditCards`). Birden çok modelin varyantı kaydedilince bildirim kaç model olduğunu
söyler ("2 modelde 3 varyantın stoğu artırıldı"), satırlarını model ve renkle ayırır (`quick-edit-report.ts` › `quickEditSaveReport`). **Bu Kadar Ekle / Çıkar** bir miktardır, hep o an okunan stoğa uygulanır: stok 5'ken 5
eklenir, arada bir sipariş gelip stok 4 olursa ilk Kaydet reddedilir, hücre 9'a döner ve ikinci Kaydet 9 yazar. Elle yazılan sayı,
yazıldığı anda ekranda duran stoğun yerine geçer; stok o arada değiştiyse kayıt reddedilir ve yeniden sorulur
(`quick-edit-stock-drafts.ts` › `useStockDrafts`). Miktar, stok başka bir işlemle tam o sayıya gelmişse de yapılmış sayılmaz (5'ten 1
düşülürken sipariş stoğu 4 yaptıysa sonuç 3'tür); Filtredeki Stokları Değiştir'in Artır ve Azalt'ı da öyledir (`ManualStockSets.cs` ›
`AlreadyThere`). Yanıtı gelmeyen ekleme ya da çıkarma yeniden gönderilirken de miktardır, ikinci kez uygulanmaz; stok ilk
okunandan farklıysa taslak düşer ve miktar yeniden istenir. İstek baştan reddedildiyse (oturum, yetki, çok istek) miktar taslakta
kalır; yanıtı kaybolan isteği panel kendisi yeniden yollar, o deneme reddedilirse ilk istek yazılmış olabileceği için miktar
yanıtsız sayılır (`variant-stock-set.ts` › `requestRefused`). Hiçbir şey yazılmadıysa bildirim "Değişiklik Yok" der ve eşit
değerli taslak kalkar. Kaydet için gereken dosya yüklenemezse hiçbir şey yazılmaz ve sayfayı yenilemeniz istenir. Bir mağazanın **Özel Fiyat** anahtarı açılınca o güne kadar panel fiyatıyla satılan varyantların
hücreleri boşalır ve "Tutar yazın" diye işaretlenir (ürün dosyasından saklanan fiyatı olan hücre o fiyatla dolu açılır); hepsine tutar yazılmadan Kaydet açılmaz, seçim tutarla birlikte
kaydolur. Mağazaya bağlı ama fiyat kaydı olmayan varyant da tutar ister, kaydı o tutar açar; hiçbir varyantın satılmadığı mağazada
en az bir tutar yazılmalıdır. Tutarların bir kısmı reddedilirse mağaza karışık kalır: yazılanlar özel fiyatta, ötekiler taslaktadır.
Böyle karışık bir mağazada anahtara dokunulmadan yapılan Kaydet, özel fiyatta olan bedenin tutarını panel fiyatına çevirmez
(`quick-price-edit.ts` › `editorChannelOfferPrices`).
Ürün düzenlemedeki Toplu Düzenle'de de hücreler boş ve işaretli açılır, yalnız Liste Fiyatı yazmak yetmez. Anahtarı kapatmak
tutar istemez (`own-price-amount.ts` › `ownPriceAmountsDue`).

**Stok ve Fiyatı Gönder** (sahip 30 Kas 2026; adı ve üç seçenek 18 Ara 2026; satır menüsü ve seçim çubuğu › Pazaryeri;
`InventoryService.StockResend.cs` › `PreviewStockResendAsync`, `EnqueueStockResendAsync`; kurallar `StockResendContracts.cs` › `StockResendPolicy`):

- **Ne Gönderilsin?**: Stok, Fiyat ya da Stok ve Fiyat; pencere her açılışta Stok'ta açılır. Fiyat, normal gönderimin fiyatıdır
  (Özel Fiyat varsa o, yoksa panel fiyatı). Fiyatı stoksuz alan tek pazaryeri Trendyol'dur; Hepsiburada, n11, Pazarama, PttAVM ve
  Shopify'a Fiyat seçilince paneldeki güncel stok da gider ve pencere bunu o mağaza için tek satırla söyler (`PlatformProfile` ›
  `TakesPriceWithoutStock`). Gönderim aynı yazma anahtarlarından ve otomatik fiyat-stok yazmasından geçer; kapalı mağaza atlanır.
- **Tablo**: her mağaza için Varyant, Pazaryerinde Şu An (pazaryerinin bilinen son değeri ve tarihi), Gönderilecek (panel) ve Durum
  ("Değişecek: 3 → 1", "Aynı (1)", "Bilinmiyor → 1"). Bilinen değer, pazaryerinin onayladığı son gönderim, gece okuması ya da
  Pazaryeri Karşılaştırması'ndan en yenisidir (`StockResendKnownValues.cs` › `ReadAsync`); okumanın tarihi başladığı andır, okuma sürerken
  onaylanan gönderim ondan yenidir. Hiç okunmadıysa Bilinmiyor yazar, 0
  sayılmaz. Yalnız Değişecekler süzgeci, Gönder'in üstündeki satır da kaç satırın gerçekten değişeceğini sayar.
- **Sonuç**: pazaryerinin aldığı satır, panelde o arada yeniden değişmiş olsa da uygulanmış sayılır; pencere yeni değerin ayrıca
  gönderileceğini yazar (`stock-resend.ts` › `stockResendJobResult`).

**Tek pazaryerinde satışa açma ve kapatma** (sahip onayı 16 Ara 2026; Trendyol 17 Ara, Hepsiburada, N11 ve Shopify 18 Ara 2026; Trendyol, Hepsiburada, N11, Pazarama, PttAVM ve Shopify; `SaleStatusEndpoints.cs` ›
`MapSaleStatusEndpoints`, `SaleStatusService.cs` › `SaleStatusService`, `SaleStatusJobService.cs` › `SaleStatusJobService`):

- **Nereden**: Platform Durumu sütunundaki pazaryeri logosuna tıklayınca açılan kart (tek model; 19 Ara 2026: başta logo, ad ve
  durum rozeti, altında Varyant ve Satış Durumu satırları, tek işlem **Satış Durumunu Güncelle**: pencereyi o pazaryeriyle açar, yön
  pencerede seçilir, mağaza seçili gelir; bilinmeyen satış durumu "henüz bildirmedi; panel tahmin etmez" diye yazılır,
  `PlatformSaleMark.tsx`), satırın İşlemler ›
  **Satış Durumunu Güncelle** (o modelin bütün pazaryerlerini listeleyen pencere; yön pencerede seçilir) veya seçim çubuğunda Durum ›
  **Satış Durumunu Güncelle** (pazaryeri ve yön pencerede seçilir). Yalnız Sahip ve Yönetici; her istek onay ister.
  Pazarama bağlantısındaki barkodlu satış durumu paneli aynı servisi ve aynı işi kullanır; o da yalnız Sahip ve Yönetici'nindir,
  diğer rollerde düğmeleri kapalıdır ve nedenini yazar (`PlatformSendPanels.tsx` › `PazaramaSaleStatusPanel`).
- **Bulunamayan ürünün iki işlemi** (sahip isteği, 25 Ara 2026; aynı kartta, Satış Durumunu Güncelle'nin üstünde, yalnız o pazaryerinde bulunamayan
  varyant varken ve altı pazaryerinde; yalnız Sahip ve Yönetici; `PlatformLinkFlow.tsx` › `PlatformLinkFlow`): ikisi de modelin o an kopuk (Bulunamadı ya
  da reddedilmiş) bağlarına uygulanır, sağlıklı bağa dokunmaz, pazaryerine bir şey yazmaz.
  **Eşleştirmeyi Dene** bağın kendi koduyla bir tekil sorgu işi kuyruğa koyar (`LostLinkLookupService.cs` › `RequestAsync`; tür `LISTING_LOOKUP`, bir
  istekte en çok 300 varyant): bulunan kodun bağı yeniden sağlıklı olur ve otomatik gönderimlere döner. Pazaryerinin
  "yok" dediği varyantın bağı Bağlantıyı Kopar'ın yaptığıyla koparılır (sahip isteği, 25 Ara 2026; `LostLinkRemoval.cs` › `ChangeAsync`; bağ kaydı
  `UNLINKED` olur, Bağlantıyı Geri Al geçerlidir); hepsi kopunca simge gri "Bağlantısı Koparıldı" olur.
  O ilanın Sorunlar'daki açık "panelde eşleşmedi" uyarısı da kapanır; kendin kopardığında açık kalır. Hata, kota, okunamayan satır ve net olmayan yanıt koparmaz; gece ve
  saatlik turlar hiçbir bağı koparmaz. Hepsiburada'da koparmadan önce ilan stok koduyla da sorulur: yeni bir hbSku altında açıldıysa bağ o koda taşınır,
  tek bir ilan seçilemiyorsa yanıt net sayılmaz (`ListingVerificationPolicy.cs` › `StockCodeLookup`). Reddedilen gönderimin ve gece taramasının
  kendi sorgusu da Hepsiburada'da böyle sorar: yeniden açılan ilana bağ kendiliğinden taşınır ve fiyatı, stoğu yeniden gider; bulunamazsa bağ yalnız "Bulunamadı" olur, koparılmaz. Denemenin kopardığı bağ kendi nedeniyle saklanır
  (`CatalogModels.cs` › `UnlinkedByLookupReasonPrefix`): Eşleştirmeyi Dene onu yeniden sorar, gece taraması kodu görürse kendiliğinden yeniden bağlar ve
  menü "Pazaryerinde bulunamadı, bağlantı koparıldı" yazar. Bağlantıyı Kopar ile kendin kopardığın bağa ikisi de dokunmaz. Sonuç kaçının bulunduğunu, kaçının koparıldığını yazar, bildirimde Geri Al durur;
  arama yarıda kalırsa bildirim o ana kadar koparılmış olabileceğini yazar ve Geri Al'ı yine verir.
  Arama sürerken simgenin üstünde halka döner ve ipucu "eşleştirme aranıyor" yazar; iz bu sekmede tutulur, sayfa yenilenince sürer (`link-wait.ts` ›
  `startLinkSearch`). Kopya ilana bağlanmaz. Aynı varyant aynı bağlantıda 15 dakika içinde ikinci kez aranmaz, otomatik
  sorgunun son 5 dakikada sorduğu kod da beklenir (`ListingVerificationPolicy.cs` › `ManualLookupDueAt`); düğme bekleme sırasında kalan
  süreyi yazar, süren aramaya ikinci basış aynı işi döner. Elle arama otomatik sorgunun 6 saatlik sayacına ve gece kontrolüne dokunmaz.
  **Hiç eşleşmemiş varyantta Eşleştirmeyi Dene** (sahip isteği, 25 Ara 2026; modelin satıştaki kartlarında "eşleşmedi" sayılan varyant varken): onaydan sonra yalnız o
  modelin bağı olmayan varyantları aranır ve bulunan Ürün Eşleme'nin kuralıyla bağlanır (`LostLinkLookupService.cs` › `RequestMatchAsync`,
  `ModelMatchJob.cs` › `RunAsync`; aynı iş türü). Bağlı ve koparılmış varyanta, taslak ya da satışa kapalı karta, gönderimi süren varyanta
  dokunulmaz; panelde ürün, stok ve fiyat yazılmaz, pazaryerine bir şey gönderilmez, Sorunlar'a kayıt açılmaz.
  Gönderim teklif satırından başlar: N11, Pazarama ve PttAVM'de eşleme teklifi de açar (N11 ve Pazarama'da 15 dakikalık geçiş stoğu ve fiyatı gönderir;
  PttAVM'de ürün fiyatıyla bütün gider); Trendyol, Hepsiburada ve Shopify'da bu düğme, bağla aynı işlemde, yalnız bağladığı varyantlar için
  Eksik Teklifleri Aç'ın yaptığını yapar (sahip kararı, 25 Ara 2026; `PanelPriceOffers.cs` › `OpenAsync`): teklif panel fiyatıyla açılır ve "gönderilmiş" sayılır, var olan teklife dokunulmaz.
  Böyle açılan teklifi 15 dakikalık geçiş göndermez; Stok ve Fiyat Kontrolü açıksa farklı stoğu ve fiyatı değişiklik beklemeden gönderir (saatlik tur pazaryerindeki stok panelden yüksekse ilk
  güvenilir okumada, gece turu iki yönde), yani panelde stoğu 0 olan beden orada da 0 olur.
  Panel fiyatı ya da KDV'si eksikse bağ kalır, sonuç varyantı ve nedenini yazar (`UnmatchedVariants.cs` › `Summary`).
  Düğme arşivdeki, kapalı, onaydaki ya da taslak ilanı bağlamaz ve nedenini yazar; arşivdekileri Ürün Eşleme'de Arşiv Ürünlerini Dahil Et ile bağlarsın (N11 ve Pazarama'da
  onaydaki ilan bağlanır). Yalnız PttAVM'de satışa kapalı ürün bağlanır, teklifi kapalı açılır (`PlatformProfile.cs` › `TakesArchived`). Kodu birebir tutan ilan önce işlenir (`ModelMatchJob.cs` › `OwnCodesFirst`).
  Bütün liste okunmaz (`ModelListingReader.cs`): Trendyol model kodu, sonra 50'şer barkod; n11 model kodu, sonra stok kodu; Pazarama barkod ve stok kodu; Hepsiburada
  stok kodu; Shopify stok kodu olarak model kodu, barkod ve stok kodu; PttAVM ürün kodu, varyant listesinin o barkodlar için verdiği ürünler ve barkod. Sonuç kaç
  varyantın bağlandığını, kaçının bulunamadığını, kaçının neden bağlanmadığını yazar. Hepsiburada her bedeni ayrı ürün verir: bu düğme orada
  her varyantı yalnız kendi stok kodu ya da barkoduyla bağlar, ürün bağı kurmaz ve var olana dokunmaz (`LinksByOwnCodeOnly`); toplu Ürün Eşleme değişmez. Bekleme 15 dakikadır; bağlantı kapalıyken ve taslakta düğme nedenini yazarak kapalı durur.
  **Bağlantıyı Kopar** onay ister ve Sorunlar'daki Eşleştirmeyi Kaldır'ın aynısını yapar (`PriceStockMonitorService.cs` › `UnlinkLostLinksAsync`): bağ silinmez,
  UNLINKED olur, stok ve fiyat gönderilmez, hiçbir okuma onu geri açmaz, Bulunamayan İlan sorunu kapanır, denetim kaydı yazılır; teklif ve yayın kaydı
  değişmez. Bildirimdeki **Geri Al** eski durumu getirir. Sonradan aynı menüde, koparılmış varyant durdukça görünen **Bağlantıyı Geri Al** aynısını yapar
  (`RelinkLostLinksAsync`; süre sınırı yok): bağ koparılmadan önceki durumuna döner (Bulunamadı ya da reddedilmiş), pazaryerine bir şey gönderilmez.
  **Yayınla bütünü koparılmış kartı geri açmaz**: kartın bütün varyantları koparılmışsa tekil yayın altı pazaryerinde de "bağlantısını sen kopardın" (denemenin
  kopardığında "bulunamadı, bağlantısı koparıldı") diye reddedilir
  (`PublicationUnsentVariants.cs` › `CutRefusalAsync`); toplu yayın penceresinde kart **Bağlantısı Koparıldı** görünür, mağaza yalnız böyle kartlar
  için seçilemez. Trendyol, Hepsiburada, n11 ve Pazarama'da kartın bir bölümü koparılmışsa yalnız öteki yeni varyantlar gider.
  PttAVM ve Shopify modeli tek ürün olarak alır: modelin başka bir varyantı yayınlanırsa koparılmış varyant da yeniden gidebilir; koparma onayı bunu yazar.
- **Kaldırılan bağ** listede, süzgeçte ve ürün düzenlemede bağlı değil okunur: arkasında yayında kaydı olsa da eşleşmiş ya da bulunamadı sayılmaz
  (`ProductListingHealth.cs` › `NotRemoved`, `Status`).
- **Neyi değiştirmez**: diğer pazaryerlerini ve ürünün paneldeki satış durumunu. Durum › Satışa Aç / Satışa Kapat ise paneldeki ürünü
  değiştirir; pazaryerindeki ilanı kapatmaz. Panelde satışta olmayan ürün pazaryerinde de açılamaz.
- **PttAVM bir modelin bütün renklerini birlikte** açar ya da kapatır (orada hepsi tek üründür); pencere birlikte değişecek renk kartı
  sayısını yazar. Shopify'da da bir model tek üründür: kapatmak ürünü taslağa alır (DRAFT), açmak yeniden etkin yapar (ACTIVE); pencere
  bunu ve birlikte değişecek renk kartlarını yazar (`ShopifySaleStatus.cs`). Trendyol, Pazarama, Hepsiburada ve N11'de istek kartın kendi
  kodları içindir (Hepsiburada SKU'su, N11 stok kodu).
- **Hepsiburada** listingi tek tek kapatır ve açar (`HepsiburadaSaleStatus.cs`, listing deactivate/activate); cevap hemen gelir. Panelden
  kapatılan listing Hepsiburada listesinde ByMerchant nedeniyle kapalı görünür; Hepsiburada'nın kendi askısı ya da kilidi bu anahtar hakkında
  bir şey söylemez. **N11** kartın stok kodlarını tek ürün güncelleme göreviyle askıya alır (Suspended) ya da açar (Active)
  (`N11SaleStatus.cs`); görev sonucu okunur, sonra ürün listesi.
- **Trendyol'da kapatmak arşivlemektir** (sahip kararı 17 Ara 2026; `TrendyolArchiveState.cs`): kartın barkodları arşive alınır, ürün
  silinmez, Trendyol'da görünmez olur; açmak arşivden çıkarır. Stoğu 0 olan varyant Trendyol'da satışta görünmez ama arşivde değildir: panel
  onu açık sayar, açılacak bir şey yoktur, kapatılabilir. Trendyol'un kendi engeli (kara liste, kilit) arşiv hakkında bir şey söylemez, iki
  yön de istenebilir. Barkodu panelde olmayan Trendyol eşleşmesi tahmin edilmez: gönderilmez, pencere kaç varyant olduğunu yazar. Trendyol
  isteği bir toplu işlem olarak alır; iş sonucu hazır olana kadar 10 saniyede bir okur, 15 dakikada gelmezse sonuç belirsiz kalır ve istek
  yinelenmez. Geri okumada liste ürünü göstermezse arşivdekiler ayrıca sorulur (`status=archived`).
- **Kabul, sonuç değildir**: pazaryeri isteği kabul edince iş ürünü pazaryerinden geri okur (30 sn, 2 dk ve 10 dk arayla, en çok üç kez).
  Logonun rengi yalnız pazaryerinin bildirdiği durumla değişir; o ana kadar ipucunda "kontrol ediliyor" yazar, okuma tersini söylerse o da
  yazılır. Pazarama satış durumunu hiç bildirmez: iş "kabul edildi" notuyla biter, sonuç Pazarama panelinden bakılır.
- **Fiyat ve stok**: PttAVM'de kapalıyken de gönderilmeye devam eder; açarken ürünün bekleyen fiyat ve stoğu varsa önce o gönderilir, ürün
  ancak PttAVM onu alınca açılır. Gönderim başarısız olursa ürün açılmaz ve iş nedenini yazar (`SaleStatusJobService.cs` ›
  `StockFirstAsync`). Pazarama'da kapatınca durur; kapalı ürünün stok aldığı bilinmediği için önce ürün açılır, bekleyen fiyat ve stok
  hemen ardından gönderilir (`SaleStatusJobService.cs` › `QueueDueStockAsync`). Pazarama'nın kendi panelinden açılan ürüne stok gitmez;
  buradan açılmalıdır. Trendyol'da kapatınca durur (fiyat-stok gönderiminin arşivdeki ürünü açıp açmadığı belgelenmemiştir, bu yüzden
  hiçbir gönderim onu açamaz); açarken bekleyen fiyat ve stok önce arşivdeki barkoda gider, ürün ancak Trendyol onu alınca arşivden
  çıkar. Gönderim başarısız olursa ya da Trendyol açmayı reddederse ürün arşivde kalır, fiyat-stok yine durur ve iş nedenini yazar.
  İkisinde de kapatma isteği gitmeden önce fiyat-stok durur: reddedilirse geri açılır, sonuç belirsizse ürün listesi onu satışta gösterene
  kadar durmaya devam eder (`SaleStatusOffers.cs` › `UndoAsync`). Hepsiburada Trendyol gibidir: fiyat-stok gönderimi kapalı
  listingi kendiliğinden açtığı için kapalıyken durur; Hepsiburada stoğu ya da fiyatı 0 olan listingi açmadığı için açarken bekleyen fiyat
  ve stok önce gider, listing sonra açılır. Önce giden stok listingi kendiliğinden açabildiği için Hepsiburada açmayı reddederse
  fiyat-stok ancak ürün listesi listingi kapalı okursa yeniden durur; satışta okursa gönderim sürer ve iş bunu yazar. Hepsiburada'nın
  "evet" dediği ama listede hâlâ satışta görünen kapatmada fiyat-stok duraklatılmış kalır (göndermek listingi açardı) ve iş incelemeye
  düşer. N11 Pazarama gibidir: kapalıyken durur, açınca hemen ardından gönderilir. Shopify'da taslak
  ürünün fiyat ve stoğu gönderilmeye devam eder (PttAVM gibi).
- **Panelden kapatılan kapalı kalır**: Yayınla, Güncelle, fiyat-stok gönderimi ve gece okumaları onu açmaz
  (`SaleStatusScope.cs` › `KeptSaleStateAsync`). PttAVM'nin kendisinin kapattığı üründe Yayınla (yeni varyant dahil)
  ürünü açar, Güncelle satış durumuna dokunmaz. Shopify'da panelden taslağa alınan ürün Yayınla ve Güncelle ile "status" alanı olmadan
  gider; Shopify o alanı olduğu gibi bırakır, ürün taslak kalır (Shopify panelinden açılmışsa açık kalır). Shopify ürün listesi yalnız
  taslağı bildirir: açmanın sonucu yalnız ürünün kendi durumu ACTIVE okunursa "açık" sayılır, başka durum (UNLISTED gibi) bilinmiyor
  kalır. Taslak ürün Online Store, POS ve öteki bütün satış kanallarından çekilir.
- **Shopify'da Online Store'dan gizlenen ürün** (sahip kararı 23 Ara 2026) gizli kalır: panel ürünü yalnız ilk oluşturduğu gönderimde
  Online Store'da yayınlar. Yayın adımında kalan gönderimi **Yeniden Dene**, Güncelle ya da ailenin başka renk kartının gönderimi
  tamamlar (`ShopifyPublicationHistory.cs` › `WithUnfinishedPublicationAsync`). Bunun dışında Shopify'da zaten var olan ürünün
  Yayınla ya da Güncelle ile gönderimi görünürlüğe dokunmaz. Yayın durumu denetimi (gönderim sonrası ve **Durumu Yenile**) gizli ürünü
  hata saymaz, işin notunda "Online Store'da gizli" yazar (gönderimden sonraki 10 dakika yazmaz, Shopify eski durumu
  gösterebilir); göstermek Shopify yönetim panelinden yapılır (`ShopifyHttpClient.ProductWrites.cs`
  › `CreateAsync`, `GetPublicationStatusAsync`).
- **Süre ve güvenlik**: PttAVM'de model başına bir istek, en çok 15 saniyede bir; 85 model yaklaşık 25 dakika sürer ve fiyat-stok
  gönderiminin arkasında kalır. İş yarıda kalırsa yanıtlanmış ürünü yeniden göndermeden sürer. Sonucu belirsiz istek kendiliğinden
  yinelenmez; **Manuel Yeniden Dene** yalnız reddedilen ya da hiç gönderilmemiş ürünleri yeniden ister. Hepsiburada'da her listing kendi
  cevabını alır: bir listingin reddi ya da belirsiz cevabı ötekileri durdurmaz; oturum ya da kota hatası çağrıları durdurursa kalan
  listingler "gönderilmedi" sayılır (belirsiz değil) ve iş onları ayrıca yeniden gönderir. Ret mesajı Hepsiburada'nın kendi metnini
  taşır; açmada stok ya da fiyatın 0 olması yalnız olası neden olarak yazılır. Kota ya da belirsiz cevap yüzünden gönderilemeyen listingler
  aynı turda değil, kotanın bildirdiği süre (yoksa 30 sn, belirsiz cevaplardan sonra 2 dk) dolunca gönderilir. Kısmen reddedilen kartın
  reddedilen listingleri Manuel Yeniden Dene ile ayrıca yeniden istenir. Stoğu önce gitmiş bir açmanın kendi çağrısı (yetki, kota) hata
  alırsa fiyat-stok durdurulmaz: iş ve bildirim "listing stok gönderimiyle açılmış olabilir, stok gönderimi sürüyor" der.

**Ürün silme ve yeniden aktarma** (`ProductDeleteService.cs` › `DeleteProductsAsync`; en çok 500 ürün):

- **Kim siler** (8 Ara 2026): Sahip ve Yönetici her kartı; İşletme yalnız düz taslağı. Pazaryeri bağı, kanal teklifi, stok hareketi ya da
  sipariş satırı olan kart, taslak görünse de (pazaryerinden eksik alanla aktarılmış kart gibi) İşletme için silinemez
  (`PRODUCT_DELETE_NOT_DRAFT`, `PRODUCT_DELETE_DRAFT_IN_USE`); Ürünler sayfası silmeyi İşletme'ye yalnız taslak kartlarda sunar. Karar
  silme işleminin içinde kartların kilidi altında yeniden verilir, toplu silme hep ya hiç işler; her silinen kart ve kayıtla silinen her
  varyant denetim satırı bırakır (7.5).

- **Kalanlar**: siparişler, iadeler, faturalar ve pazaryeri bağlantıları. Sipariş satırı yalnız silinen varyantla bağını
  kaybeder (`VariantId` boşalır).
- **Gidenler**: varyantlar, stok kayıtları ve stok defteri, rezervasyonlar, iade stok kararları, mağaza teklifleri ve fiyat
  geçmişi, maliyet (varyantta tutulur), pazaryeri ürün/varyant bağları (eşleşmeler), görseller, özellik ve seçenek atamaları,
  Ürün Hareketleri'nin ürün bilgisi kayıtları.
- Ürünün bekleyen yayın ya da fiyat-stok işi iptal edilir; pazaryerine o an yazan bir iş varsa birkaç saniye beklenir, hâlâ
  yazıyorsa silme "birkaç saniye sonra tekrar deneyin" diye reddedilir; başka ürünleri de taşıyan bekleyen toplu fiyat-stok
  gönderimi silmeyi engeller.
- Kartı kalmayan model aynı işlemde silinir ve açık model uyarıları kapanır; yeniden çekim eski modeli kullanmaz.
- Ürün yeniden aktarılınca, her sipariş eşitlemesi bağlantının varyantsız sipariş satırlarını barkod/stok koduyla panele yeniden
  eşler ve geç okunmuş satır gibi stoktan düşer; karşılığı bulunamayan kod için açık sorun kaydı tutulur
  (`OrderIngestionService.OrderLineAllocation.cs` › `RematchUnmatchedOrderLines`).

**Ürün etiketleri** (Etiket Ata, Etiketleri Yönet, Etiket filtresi; `ProductTagContracts.cs` › `ProductTagNamePolicy`,
`ProductTagService.cs` › `ProductTagService`):

- Etiket sahibin kendi gruplama adıdır ("Penye Bluz"); pazaryerine gitmez, modelin alanlarından biri değildir. Etiket **modele**
  verilir: listede bir satır bir modeldir, satıra verilen etiket modelin bütün renk kartlarında görünür.
- **Aynı etiket sayılma kuralı** (sahip kararı 16 Ara 2026): iki ad yalnız şu farklarla aynı etikettir: büyük/küçük harf (Türkçe
  çiftlerle: İ/i bir harf, I/ı bir harf; "IŞIK" = "ışık", "İnce" = "ince"), baştaki/sondaki ya da art arda boşluk, Unicode yazım
  biçimi. Bunun dışındaki her fark ayrı etikettir: "Şal" ≠ "Sal", "Kış" ≠ "Kis", "40+" ≠ "40", "Penye-Bluz" ≠ "Penye Bluz";
  "I" ile "i" de ayrı harftir ("MINI" ≠ "mini"). Aynı sayılan ikinci ad "… adında bir etiket zaten var" ile reddedilir.
- Ad en çok 40 karakterdir, en az bir harf ya da rakam içerir (yalnız noktalama/simge olamaz), görünmeyen karakter içeremez.
- **Etiket taşınmaz** (sahip kararı 16 Ara 2026): bir kart başka bir modele geçerse (model kodu ya da markası değişti)
  katıldığı modelin etiketlerini gösterir; ayrıldığı model kendi etiketlerini korur, kartı kalmayan model etiket bağlarıyla
  birlikte silinir. İçe aktarma, ürün kaydetme, açılış ve gece model bağı taramaları etiket tablolarına hiçbir şey yazmaz.
- Tek istisna **Marka Listesi sıfırlaması**dır: aynı model kodunu taşıyan markalı modelleri sıfırlamanın kendisi siler ve
  kartlarını tek modelde birleştirir; etiketler kaybolmasın diye kalan model, birleşen modellerin etiketlerinin tümünü alır
  (`PanelFactoryResetInventory.cs` › `PanelFactoryResetInventory`).

## 3.5 Ürün düzenleyici

_Son doğrulama: 9 Aralık 2026._

Dört adım: **1 Ürün Bilgileri** (Temel Ürün Bilgileri, Fiyat, Stok ve Vergi, Görseller), **2 Kategori Özellikleri**, **3 Ürün Varyantları** (Ürün Seçenekleri ve Ürün Seçenek Grupları), **4 Yayınlama** (`editor-steps.ts` › `EDITOR_STEPS`).

| Bölüm | İçerik |
|---|---|
| **Temel Ürün Bilgileri** | Ürün Adı, Satış Durumu (Satışa Açık / Satışa Kapalı), Marka, Panel Kategorisi, Model Kodu, Stok Kodu, Barkod, Desi (+ **Hesapla**: En × Boy × Yükseklik / 3000), Garanti Süresi (Ay), Teslimat Süresi (Gün), Açıklama |
| **Fiyat, Stok ve Vergi** | Liste Fiyatı, Satış Fiyatı, Maliyet (yalnız varyantsız/tek varyantlı kartta), Para Birimi (TRY/USD/EUR), KDV Oranı, KDV Dahil mi, Stok (varyantlıysa salt okunur **Toplam Stok**), Güvenlik Stoğu, **Beden Tablosu**, **Pazaryerlerine Özel Fiyat** |
| **Kategori Özellikleri** | Seçilen kategorinin özellikleri (kategori değiştirilip geri seçilirse, kaydedilmemiş formda önceki değerleri geri gelir, arada görsel kendiliğinden kaydolsa da); Trendyol için **Web Color** ve **Varyant Renklerini Otomatik Aktar** |
| **Görseller** | Tek aile galerisi (3.6) |
| **Ürün Seçenekleri** | Seçenek grupları ve değerleri; **Varyantları Oluştur**, **Barkodları Otomatik Oluştur**, **Ürünleri Ekle** / "Seçenekler Güncel" |
| **Ürün Seçenek Grupları** | Varyant tablosu: Seçenek, Barkod, Stok Kodu, Stok, Satış Fiyatı, Maliyet, Liste Fiyatı; araç çubuğu: Oluşan Varyantları Temizle, Pazaryeri Kodları, Toplu Düzenle |

- Kategori değişince seçilen özellikler ve (yeni kartta) varyant satırları sıfırlanır.
- **Varyant satırlarının sırası**: satır numarasından tutup sürüklenir (klavye: Alt + Yukarı/Aşağı), Kaydet sırayı saklar ve ürün hangi
  renginden açılırsa açılsın o sırayla açılır (`editor-helpers.ts` › `savedVariantRows`, `ProductEditorReadService.cs` › `SavedVariantOrder`).
  Düzenleyicide hiç kaydedilmemiş (içe aktarılmış) model ve sırası hiç değiştirilmemiş ürün alfabetik açılır: önce renk, sonra beden.
  Sürüklenmiş bir tabloda **Ürünleri Ekle** yeni satırları alta koyar, sonradan içe aktarılan varyant da altta görünür. İçe aktarma var
  olan varyantın sırasını değiştirmez. Shopify ve PTT AVM gönderiminde bir rengin varyantları bu sırayla gider; sıra değişikliği tek
  başına pazaryerine gönderim başlatmaz. Toplu Düzenle ve listenin Varyant tablosu renk ve beden sırasındadır.
- **Tek varyantlı** kartta 2. bölümün Liste/Satış Fiyatı ile varyant satırının fiyatı tek fiyattır: biri değişince öteki de değişir,
  Kaydet ikisini aynı yazar (`EditorPricingSection.tsx` › `EditorPricingSection`). Çok varyantlı karttan tek satır kalınca bölüm o
  satırın fiyatını gösterir; Geri Getir bölümün önceki fiyatını da geri koyar.
- Varyantlı kartta 2. bölümün Liste/Satış Fiyatı **sonra eklenecek** satırların ilk fiyatıdır; var olan satırlar değişmez.
  Yeni satırın stoğu 0 başlar.
- **Oluşan Varyantları Temizle** kayıtlı varyant varsa önce sorar: kaç varyantın, kaç pazaryeri bağlantısının ve kaç adet stoğun
  Kaydet'te silineceğini yazar. Temizlenen ya da çöp simgesiyle kaldırılan kayıtlı varyantlar tablonun üstünde "N Kayıtlı Varyant
  Kaydet'te Silinecek" diye durur; **Geri Getir** hepsini stok ve bağlantılarıyla yerine koyar. **Ürünleri Ekle** kaldırılmış bir
  varyantın seçeneklerini yeniden üretirse yeni satır açmaz, kayıtlı varyantı geri getirir (`use-variant-actions.ts` › `useVariantActions`).
- **Aynı ürün iki yerde açıkken**: başka bir sekmenin kaydı gelince, formda yarım değişiklik varsa "Ürün başka bir işlemle güncellendi"
  uyarısı çıkar ve Kaydet eski sürümle gider, sunucu durdurur. Bu sekmede görsel silmek, görsel atamak ya da mağaza fiyatı kaydetmek
  uyarıyı kaldırmaz; başkasının değişikliği yoksa form kendi kaydının sürümüyle sürer (`use-editor-seed.ts` › `useEditorSeed`).
- **Fiyat Hesapla** (2. bölümdeki **Hesapla**): hedef kârdan satış fiyatı önerir. Komisyon, kargo ve hizmet bedeli ipuçları kadın giyim için Ekim 2026'da
  yayınlanan değerlerdir, mağazanın kendi oranı değildir (`price-assumptions.ts` › `assumptionSource`); yalnız kurulumun kendi çalışma alanında görünür. Masraf kutuları her çalışma alanında aynı sayılarla açılır (komisyon %21,5, kargo 100 ₺, hizmet bedeli 13,19 ₺) ve üzerine yazılabilir; Trendyol mağazasına kendi masraf sayısı yazılmışsa (Entegrasyonlar'da **Masraflar**, 2. bölüm) yazılan kutu o sayıyla açılır (iki Trendyol mağazası varsa pencere hangisi için hesapladığını bilmez, hiçbirinin sayısını almaz); hedef kâr kutusu öteki çalışma alanlarında boştur. Hizmet Bedeli ₺ ya da yüzde olarak yazılır
  (N11 için `%2`). "Fiyatı Uygula" düğmesinin yanında fiyatın kaç varyanta uygulanacağı yazar. Boş ya da okunamayan masraf kutusu adıyla söylenir ve kızarır (`price-suggestion.ts` › `suggestPrice`).
  Son yazılan komisyon, kargo ve hizmet bedeli bu tarayıcıda hesap ve kişi başına hatırlanır; mağazaya yazılmış sayı hatırlanandan önce gelir (`PriceSuggestionDialog.tsx` › `readAssumptions`).
- **Platform Fiyatları** penceresi yazılmış fiyat varken Esc, çarpı ya da Vazgeç'te sorar. Kayıt yarıda kalırsa kaç fiyatın yazıldığını
  söyler; yazılanlar panelin kendi değişikliği sayılır (`use-channel-pricing.ts` › `useChannelPricing`).
- **Pazaryerlerine Özel Fiyat** Uygula ile formda kalır, ürünün **Kaydet**'iyle o mağazanın kendi fiyatı olarak kaydolur (Toplu Düzenle'de
  varyanta yazılan mağaza fiyatı da); mağazaya gönderim bağlantının otomatik fiyat ayarına bağlıdır. Anahtar kapatılırsa o mağaza için
  bekleyen varyant fiyatları da silinir; Vazgeç geri koyar. **Tutar zorunludur**: Özel Fiyat açıkken Liste ya da Satış Fiyatı boş,
  0 ya da okunamıyorsa kayıt geçmez (Kaydet, taslağı satışa açan Kaydet, Hızlı Güncelle, Yayınla): pencere açılır, kutular "Tutar
  yazın" diye işaretlenir. Kayıtlı fiyatı 0 olan özel fiyat olduğu gibi görünür ve bir sonraki kayıtta tutar ister. Taslak kaydı tutar
  beklemez (yalnız okunamayan tutar durdurur): ne anahtarı ne tutarı saklar, bunu söyler. Mağazada fiyat kaydı olan bütün varyantlara
  Toplu Düzenle'de tutar yazıldıysa kart tutarı istenmez. Ürün dosyasından saklanan fiyat (3.12) anahtar açılınca kendiliğinden gelir: bütün
  varyantlarda aynıysa kart tutarı, değilse her varyantın kendi tutarı olarak (`own-price-amount.ts` › `openedOwnPrices`); bu durumda
  pencere hangi varyantta dosyaya yazılan hangi fiyatın durduğunu ve Kaydet ile geçerli olacağını kutuların altında yazar (`kept-prices-note.ts` › `keptPricesNote`), yazılan kart tutarı o varyantlara uygulanmaz. Kapatmak tutar istemez. Sunucu da
  tutarsız açmayı reddeder (`validate-editor.ts` › `customChannelFieldIssues`; `InventoryService.cs` › `SetOfferPanelFollowAsync`).
  Fiyat göndermeyen bir Hızlı Güncelle yazılan özel fiyatı da, yeni açılan Özel Fiyat seçimini de kaydetmez: bunu söyler, tutar
  kaydedilmemiş değişiklik olarak formda kalır. Kayıtlı taslakta da seçim yazılmaz. Taslakta pazaryeri fiyatı tutulmaz ve taslak kaydı bunu söyler: kayıtlı
  taslakta yazılan tutar formda kalır, yeni üründe Taslak Olarak Kaydet ürünün kendi sayfasını açar ve tutar kaybolur
  (`submit-offer-writes.ts` › `typedOwnPriceConnectionIds`). Bir mağaza fiyatı reddeder, ötekilere gönderim başlarsa sonuç sarı uyarıdır; hiçbiri
  gitmediyse ya da stok kaydedilemediyse kırmızı hatadır (`product-publication-submit.ts` › `productSaveFeedback`).
- Kolon başlığındaki kalem: "Toplu {Stok/Satış Fiyatı/Maliyet/Liste Fiyatı} Değiştir" — **Renk ve beden seçin** filtresi,
  eşitle/artır/azalt, **Uygula**; sonuç 0'ın altına inmez; kalıcı olması için Kaydet gerekir.
- Ürün Seçenekleri'nde yazılan değer grupta yoksa ekleme düğmesi çıkar; bu yalnız panel değeri ekler, pazaryeri eşlemesi
  yapmaz (`OptionValueAddButton.tsx` › `OptionValueAddButton`).
- Bir rengin bedenleri farklı görsellerle gidiyorsa "Trendyol uyarısı: … Aynı görselleri o rengin tüm bedenlerine atayın."

## 3.6 Görseller

_Son doğrulama: 9 Aralık 2026._

**Tek galeri** (`family-gallery-save.ts` › `familyGalleryPlan`): modelin tüm renklerinin görselleri tek şeritte. Kaydet galeriyi renk renk
yazar:

- varyantlara atanmış görsel → o varyantların renklerine;
- beden tablosu → her renge;
- bu oturumda eklenen, atanmamış yeni görsel → her renge;
- diğerleri bugün hangi renklerdeyse orada kalır; atama olmadan hiçbir şey taşınmaz.
- Kutucuk altındaki ad görselin gideceği renktir ("Siyah", "Tüm Renkler"). Kutucuktaki × kayıtlı görseli **modelin tüm
  renklerinden hemen** kaldırır; aile görselinin ×'i Kaydet'te kaldırır ve **Geri Al** çıkar.
- Başlık düğmeleri: **Beden Tablosu Seç**, **İşareti Kaldır**, **Tümünü Temizle** (bildirimindeki **Geri Al** yeni yüklenenleri, renk
  atamalarını, sırayı ve beden tablosunu da getirir). Yükleme: JPEG ya da PNG, en çok 6 MB
  ve 50 milyon piksel (yaklaşık 8600x5800; 16 bit renkli görselde yarısı). Daha çok pikselli görsel kaydedilmez, Kaydet nedenini ve
  küçültüp yeniden yüklemeyi yazar (`ProductMediaRenditions.cs` › `MaxPixels`); bağlantıyla eklenen görselin yalnız adresi saklanır,
  bu sınır ona uygulanmaz. Sıralama sürükleyerek.

**Varyant görselleri**: satırdaki görsel simgesi **Varyant Görsellerini Seç** penceresini açar; sayı, varyantın
pazaryerine gideceği listedir. Atamasız varyant kartın galerisiyle gider (yalnız başka renklere atanmış görseller hariç).
Sayı yalnız o görseller varyantın rengine aitse görünür: atamasız satırda, kart tek renkliyse (ya da üründe renk yoksa) kartın
görsel sayısı; galeri birden çok rengin ortağıysa (tek kartta iki ve daha çok renk, ya da ilk kayıttan önceki oluşturma/kopya formu)
**0** (uyarı tonunda). İpucu satırın görselsiz sayıldığını ve görsel isteyen gönderimlerin atamayı beklediğini söyler; başka renklere atanmış görsel varsa "başka renge atanmamış N görsel var" der. Yeni satır (bu oturumda eklenen ya da yeniden oluşturulan) için ölçüt görsel bazlıdır: gideceği görsellerin hiçbiri kendi rengine özgü değilse (hepsi başka bir renkteki satıra da gidiyorsa ya da hiç yoksa) **0** gösterir; en az biri yalnız kendi rengine gidiyorsa sayı görünür. Yeni satırın kartı kayıttaki yerleştirme kuralına göre öngörülür (`plannedCardIdOfNewRow`, sunucunun `ProductFamilyVariantPlacement` kuralı): tek kartlı üründe yeniden oluşturulan satırlar açılan karta, kayıtlı bir rengin yeni bedeni o rengin kartına düşer. Gidecek liste değişmez; atanmış satır kendi sayısını gösterir (`family-gallery-save.ts` › `rowsSharingGallery`).
Kendiliğinden kaydedilen görsel ataması yarıda kalırsa yazılanlar kayıtlı kalır, kalanını ürünün **Kaydet**'i yeniden dener.
**Seçeneklere Görsel Ata** penceresi bir seçenek değerini (ör. Renk: Bordo) taşıyan tüm satırlara aynı görselleri atar;
alt düğme **Bu Değerin Görsellerini Kaldır**.

**Yeni varyantın ön seçimi** (sahip, 12 Kas 2026; `family-gallery-save.ts` › `inheritAssignments`): sonradan eklenen satır, kendi
**renginin** mevcut satırlarının **hepsinde** ortak olan görsellerle ve **bedeninin** başka renklerdeki satırlarının hepsinde
ortak olanlarla (en az iki renk varsa) seçili gelir. Bu bir kez, satır eklenirken olur; ad ya da görünüme göre eşleme
yapılmaz. Yeni renge hiç görsel atanmadıysa kaydette uyarı: "Görsel atanmayan renk: …".

**Beden tablosu her zaman sondadır** (`size-chart-order.ts` › `pinSizeChartLast`; `SizeChartPlacement.cs` › `SizeChartPlacement`; `SizeChartPlacement.cs` › `TakeKeepingChart`; `SizeChartPlacement.cs` › `FamilyAssetIdAsync`):

- Şeritte, her varyantın listesinde ve pazaryerine gidende son görseldir; öne alınamaz.
- Seçim pencerelerinde kutucuğu işaretli ve kilitlidir: "Otomatik eklenir (sonda)".
- Pazaryerinin görsel sınırı aşılırsa beden tablosu yine gider, ondan önceki görselin yerine.
- Kendi beden tablosu olmayan renk kartı modelin beden tablosunu alır (arşivlenmemiş, beden tablosu olan **en eski** kart).

## 3.7 Beden Tablosu Oluştur (yapay zekâ)

_Son doğrulama: 9 Aralık 2026._

Düğme **Beden Tablosu** (Güvenlik Stoğu yanında), pencere **Beden Tablosu Oluştur** (`SizeChartDialog.tsx` › `SizeChartButton`).
Tasarım kurulumun kendi mağazasınındır ve her çizim onun hesabından ücretlidir: düğme yalnız kurulumun kendi çalışma alanında vardır (7. bölüm).

Ön koşullar: kart kaydedilmiş ("Önce ürünü kaydedin.") ve **Beden** seçeneği var; Claude API anahtarı kayıtlı ("… Ayarlar ›
Yapay Zekâ bölümünden hesap sahibi ya da yönetici girmeli."); beceri yüklü (`SizeChartService.cs` › `SkillIssue`); ürün görseli var
(ikon ondan seçilir, `SIZE_CHART_NO_IMAGE`).

Akış:

1. Ölçü tablosu: 1–8 kolon (cm), kolon adı ≤24 karakter, en çok 30 beden, her hücre 0 < değer ≤ 500, en çok bir ondalık;
   değer yuvarlanmaz, fazla ondalık reddedilir (`SizeChartRules.cs` › `SizeChartRules`). **Kolon Ekle**.
2. **Oluştur**: ölçüler çağrıdan önce saklanır. Beceri dosyası yüklenmişse Claude bir **SVG** çizer ve panel bunu **1200×1800
   PNG**'ye çevirir (`SizeChartRasterizer.cs` › `SizeChartRasterizer`); yüklenmiş dosya yoksa panelle gelen kopya tabloyu aynen çizer ve
   **1200×1800 JPEG** üretir (`SizeChartService.cs` › `UsesSkillFile`). Çağrı zaman aşımı 4 dakikadır (`SizeChartService.cs` › `CallTimeout`);
   süresinde bitmeyen ya da bağlantısı kopan çağrı ücretlenmiş olabileceği için kendiliğinden yinelenmez ve ileti bunu söyler, yalnız Claude'un sunucu
   hatası ya da hız sınırı cevabında bir kez yinelenir (`ClaudeClient.cs` › `SendPaidRunAsync`).
3. Önizleme; **Yeniden Oluştur** ya da **Kullan**. Yeniden çizim başarısız olursa önceki görsel kalır ve kullanılabilir. Kullan görseli son görsel olarak ekler; karta yalnız **Kaydet** ile bağlanır.
   **Kaydet pazaryerine bir şey göndermez**; pencere metni de böyle der. Pazaryerine ayrı bir gönderim gerekir (Hızlı Güncelle /
   Platformlarda Güncelle › Görseller ya da Yayınla).
4. Token ve maliyet pencerede gösterilir; başarısız ya da vazgeçilen çağrı da ücret yazar (7.3).

Hata kodları: `SIZE_CHART_NO_SIZES` (Beden seçeneği yok), `SIZE_CHART_INVALID` (ölçü kuralı), `AI_SKILL_MISSING` (beceri
yüklenmemiş), `AI_IMAGE_INVALID` (çizim SVG değil), `SIZE_CHART_WRONG_SIZE` (1200×1800 değil), `SIZE_CHART_NOT_ON_PRODUCT`
(`SizeChartService.cs` › `GenerateAsync`). **Beden Tablosu Seç** ile elle yüklenmiş bir görsel de beden tablosu olarak işaretlenebilir.

## 3.8 Toplu Değer Ata

_Son doğrulama: 9 Aralık 2026._

Ürünler › Toplu İşlemler › **Toplu Değer Ata** (`BulkFieldDialog.tsx`; okunamayan marka ya da kategori listesi **Yeniden Dene** sunar). Alanlar: KDV Oranı, KDV Dahil mi, Desi, Garanti
Süresi (Ay), Teslimat Süresi (Gün), Satış Durumu, Marka, Kategori, Güvenlik Stoğu, Açıklama (`BulkProductFields.cs` › `BulkProductFields`).
Yalnız Sahip ve Yönetici kullanabilir.

Kurallar (`CatalogBulkEditService.cs` › `BulkSetFieldAsync`):

- Model alanları (3.1) modele ve seçilen modellerin **tüm renk kartlarına** yazılır; sonuç "Model İçindeki N Renge Uygulandı"
  der. Aynı model kodunun başka markadaki kartı ayrı modeldir; yalnız kendisi seçildiyse yazılır. **Marka** atamak modeli o
  markaya taşır; o markada aynı kodlu model varsa o model atlanır ve nedeni yazılır.
- **Desi** modelin her varyantına; **Güvenlik Stoğu** her varyantın her pazaryeri teklifine yazılır.
- Yalnız seçilen alan yazılır; kartın diğer alanları denetlenmez.
- **Varsayılan yalnız boşları doldurur (17 Ara 2026):** KDV Oranı, KDV Dahil mi, Desi, Garanti, Teslimat, Marka, Kategori ve Açıklama'da
  dolu değer olan model olduğu gibi bırakılır; boş olanlara yazılır. Dolu değerin üstüne yazmak için pencerede **Dolu Olanların da Üstüne
  Yaz** işaretlenir (her açılışta ve her alan değişiminde işaretsizdir); işaretliyken pencere, üzerine yazılacak model sayısını
  (`POST /products/bulk-field/preview`, `ProductBulkFieldPreviewService.cs`) Uygula'dan önce gösterir ve sayı gelmeden Uygula açılmaz.
  Kural sunucudadır: istek `overwrite` bayrağını taşır (varsayılan `false`); bayraksız hiçbir istemci dolu değeri ezemez. "Dolu":
  null olmayan değer (KDV %0 ve garanti 0 doludur), boş olmayan marka ve kategori, metni olan açıklama, 0'dan büyük desi
  (`BulkFieldFill.cs`). Model değeri modelin ve tüm renklerinin ortak olduğundan model bütün halinde yazılır ya da bırakılır.
  Sonuç "N model dolu olduğu için değişmedi" ve "N modelin dolu değerinin üzerine yazıldı" der; üzerine yazılan kartın etkinlik
  kaydı bunu belirtir. Satış Durumu ve Güvenlik Stoğu hep bir değer taşıdığından bayraktan etkilenmez. Yayın kartının "Doldur"u
  (3.13) `overwrite: false` ile aynı isteği kullanır.
- **Pazaryerine hiçbir şey gönderilmez.** KDV Oranı değiştiyse ilanlara yeni oran bir sonraki KDV gönderiminde gider (3.1). Değişen kartların bağlantıları "yerel değişiklik var" işaretlenir; gönderim için
  **Ürün Bilgilerini Güncelle** gerekir.
- Arada başka kayıtla değişen (ya da aynı anda kaydedilip kilitlenen) model adıyla bildirilir ve atlanır; diğerleri yazılır.
- Sınırlar: istekte 1–500 kayıt; istemci modelleri bölmeden 500'lük parçalarla gönderir. Garanti ≤240, desi ≤9999 (Excel ve
  ürün düzenleyiciyle aynı tek sınır, `ProductDesi.cs`),
  güvenlik stoğu ≤100.000, açıklama ≤60.000 karakter (`BulkProductFields.cs` › `MaxSafetyStock`).
- Taslak buradan satışa açılamaz. Garanti "0 = garanti yok" boş olarak saklanır. Satış Durumu'nu Satışa Açık yapmak,
  zorunlu alanı eksik kapalı kartı açmaz: kart adıyla bildirilir ve bırakılır (`CatalogBulkEditService.cs` › `ApplyBulkFieldAsync`).

**Tek kategori özelliği (17 Ara 2026):** Materyal gibi bir kategori özelliği de bütün modele yazılır
(`POST /products/bulk-attribute`, `ProductBulkAttributeService.cs` › `SetAsync`); yayın kartının eksik bilgi penceresi (3.13)
bunu kullanır. Bir istekte tüm modellere tek değer ya da model başına ayrı değer gider; sınır (1–500 kayıt) ve yetki (Sahip,
Yönetici) Toplu Değer Ata'nınkidir. Düzenleyicinin kaydıyla aynı satırları bırakır: modelin her renk kartının özelliği, model
kaydı, "yerel değişiklik var" işareti; kartta başka hiçbir şey değişmez, **pazaryerine bir şey gönderilmez**. Değer o özelliğin
kendi değeri olmalıdır; Renk, Beden ve diğer seçenekler varyantındır, reddedilir. Kategorisinde o özellik olmayan model, iki
rengine ayrı değer verilen model ve arada başka kayıtla değişen model adı ve nedeniyle bırakılır, diğerleri yazılır. Zaten bu
değerde olan karta dokunulmaz; bir renginde **başka** değer olan model de bırakılır ve nedeninde o değer yazar (yalnız boş alan
dolar, dolu değer ürünün formundan değişir).

## 3.9 Kategoriler, özellikler, markalar, seçenekler (panel tarafı)

_Son doğrulama: 9 Aralık 2026._

Hepsi **Eşleştirmeler** sayfasında yönetilir.

| Varlık | Oluşturma | Kaldırma | Kurallar |
|---|---|---|---|
| **Kategori** | Kategori Eşleme › "1. Yeni Kategori Ekle" › **Kategori Ekle**; ekran yalnız **kök** kategori ekler | **Silme yok**; "Kategoriyi kaldır" pasif yapar | ad 1–160; aynı üstte aynı ad `CATEGORY_DUPLICATE`; pasif aynı ad yeniden etkinleşir (`CatalogTaxonomyService.cs` › `CreateCategoryAsync`). Ürüne yalnız etkin yaprak kategori. Kategori başına ≤2 seçenek grubu (`CatalogTaxonomyService.cs` › `ReplaceRequirementsAsync`) |
| **Marka** | Marka Eşleme › "1. Yeni Marka Ekle" › **Marka Ekle**; ayrıca Platformdan Ürün Çek ve Excel'in **Marka** sütunu ada göre bulur ya da açar (tek kural, `PanelBrandByName.cs`) | pasif | ad 1–160; "Bu marka zaten var." (`CatalogTaxonomyService.cs` › `CreateBrandAsync`). İki yolda da aynı ad aynı markaya iner ("Gümüş Moda", "GUMUS-MODA" tek marka); kapalı marka yeniden açılmaz, yanına ikincisi de açılmaz |
| **Seçenek** (Renk, Beden) | "3. Ürün Seçenekleri" › Yeni Seçenek Başlığı | pasif | ad Renk/Beden/Size/Web Color ise seçenek sayılır |
| **Özellik** | "4. Kategori Özellikleri ve Değerleri" › Yeni Özellik Başlığı | pasif; değerleri de pasifleşir | değer varsa liste, yoksa metin; ad 1–160; yeniden adlandırma yalnız özellikte (`CatalogTaxonomyService.cs` › `CreateAttributeAsync`) |
| **Değer** | virgülle çoklu ekleme | pasif | en çok 320 karakter; `ATTRIBUTE_VALUE_DUPLICATE`; kaldırılmış değerin adı başka değere verilemez, o değer yeniden eklenir (`CatalogTaxonomyService.cs` › `UpdateAttributeValueAsync`); A–Z/Z–A sıralama |

Pasif kategoriye bağlı ürün ya da eşleme için engel yok. **Kategoriyi kaldır** kategoriyi yerinde pasife alır ve kendi
üstünü korur (istek `parentId`'yi olduğu gibi yollar; alt kategori köke taşınmaz) (`category-deactivation.ts`).

## 3.10 Eşleştirmeler sayfası

_Son doğrulama: 22 Aralık 2026 (listede birden çok kez geçen değer adı)._

Başlık "Eşleştirmeler". İki sekme: **Kategori Eşleme** ve **Marka Eşleme**. Ayrı "Özellik Eşleme" ya da "Değer Eşleme"
sekmesi yoktur; ikisi de kategori satırındaki **Kategori Özellikleri** penceresinde yapılır.

**Kategori Eşleme** bölümleri (Panel ve Platform seçicileri aynı hizadadır: iki etiket tek 18 px satırda, iki 36 px seçici aynı
yükseklikte başlar, bağlantı simgesi seçicilerin ortasındadır; bilgi simgesi etikette satır içi 16 px'tir ve aynı kural
Marka Eşleme'de de geçerlidir; 13 Kas, `mapping-workspace.css`):\n
1. **Yeni Kategori Ekle**.
2. **Yeni Kategori Eşleştirme**: **Senkronize Et** kategori listesini yeniler; platform sekmeleri (bağlantı yoksa
   "{Platform} bağlantısı gerekli"); Panel Kategorisi ↔ {Platform} Kategorisi (Shopify'da **Ürün Türü**); "Önerilen
   {Platform} kategorileri" en çok 3, "Benzerlik n/100" — tıklamak **yalnız seçer**, kaydetmez; **Eşleştirmeyi
   Kaydet/Güncelle**. Yalnız etkin yaprak panel kategorisi eşlenir.
3. **Ürün Seçenekleri**. 4. **Kategori Özellikleri ve Değerleri**.
5. **Kayıtlı Kategori Eşleştirmeleri**: Panel Kategorisi | Platform | Platform Kategorisi | Durum | İşlemler; sayfada 20
   satır. Durum: **Aktif**, **Kontrol Bekliyor**, **Zorunlu Alan Eksik**. **Aktif** yalnız zorunlu **alan** eşlemesine
   bakar, değer eşlemesine bakmaz; "yayına hazır" demek değildir (`ReferenceDataService.cs` › `ListMappingsAsync`).

**Dışa Aktar / İçe Aktar**: kategori, seçenek, özellik ve eşlemeleri JSON yedeği olarak `<çalışma alanı>-eslestirme-yedegi.json`
dosyasına yazar ve geri yükler. İçe aktarma penceresinin seçenekleri: Kategoriler, Ürün Seçenekleri, Ürün Özellikleri,
Eşleşmeler; mevcut kayıtlar silinmez (`MappingPages.tsx`). Yedek üç okumadan yazılır: kayıtlı eşleştirmeler, panel
kategorileri ve panel özellikleri. Bunlar yüklenirken ya da biri okunamadığında **Dışa Aktar** kapalıdır ve nedeni düğmenin
ipucunda yazar (ör. "Kayıtlı eşleştirmeler okunamadığı için yedek alınamıyor"): okunamayan liste boş yedek olarak indirilmez
(`MappingPages.tsx` › `backupBlocked`). Kayıtlı eşleştirmeler okunamazsa liste ayrıca "Eşleştirmeler Okunamadı" ("Kayıtlı
kategori eşleştirmesi olup olmadığı bilinmiyor.") gösterir ve sayfalama "— eşleştirme" yazar (`mappingsUnread`).
Marka Eşleme'nin yedeği de böyledir: kayıtlı marka eşleştirmeleri ve panel markaları okunurken ya da biri okunamadığında
**Dışa Aktar** kapalıdır, nedeni düğmenin ipucunda yazar (`BrandMappingPage.tsx` › `backupBlocked`).
Eşleşmeler yalnız alındıkları pazaryerinin sekmesine yüklenir; Marka Eşleme'nin yedeğinde de böyledir. Pazaryeri dosyada
yazar; yazmayan eski dosyada eşleşmelerin bağlantısından bulunur. Başka pazaryerininse hiçbir şey yazılmadan reddedilir, hiçbiri
söylemiyorsa pencere sorar (`mapping-bundle-import.ts` › `backupFitsPlatform`). Paneldeki farklı eşleme değiştirilmez, adıyla
bildirilir. Yerine konamayan, çakışan ya da reddedilen kayıt varsa bildirim sarıdır ve pencere açık kalır; hiçbir şey yazılmadan
hata olduysa kırmızıdır. Yalnız **Eşleşmeler** seçilirse değer eşlemeleri aynı kimliği taşıyan panel değerlerine yazılır.

Panel kategorisi, markası ve özellik değerinin çarpısı kaldırmadan önce sorar.

**Kategori Özellikleri penceresi** (başlık "Kategori Eşleştirmeleri", ilerleme "Zorunlu Alanlar x / y"; kaydedilmemiş değer varken nasıl kapatılırsa
kapatılsın önce sorar):

| Düğme | Ne yapar |
|---|---|
| **Başlıkları Eşle** | Başlıkları ad, eş anlamlı ya da diğer pazaryeri köprüsüyle eşler; birden çok aday varsa atlar. |
| **Tüm Değerleri Eşle** | Eşlenmiş başlıklarda aynı adlı değerleri eşler ve kaydeder (ad listede birden çok kez geçse de; aşağıda). |
| **Platform Varsayılanları [n]** | Alan boş kaldığında gidecek sabit değer (aşağıda). Trendyol, Hepsiburada, N11 ve Pazarama'da görünür (N11'de kilitli "Marka" alanı listelenmez; `CategoryAttributeWorkspace.tsx` › `attributeDefaultsPlatforms`). |
| **Gözden Geçirilecek [n]** | Çakışmalar (aşağıda). |
| **Seçenekleri Eşitle** | Yalnız Trendyol; ürün çekim işini kuyruğa alır. |
| **Pazaryerinden Güncelle** | Kategori alan listesini yeniler. |

Alan grupları "Zorunlu" / "İsteğe Bağlı"; durum Tamam / Değerleri Eksik / Eşlenmedi; altta **Sonraki Eksik**, **Kaydet**.
**Panel Özelliği** seçicisinin grupları: "Ürün Bilgileri" (Model Kodu, Stok Kodu, Barkod, Ürün Adı), "Panel Seçenekleri",
"Panel Özellikleri". Değer editöründe: **Yalnızca Eksikler**, **Birebir Eşle**, **Önerileri Getir**, **Hızlı Değer**, **Boş
Değerleri Oluştur**, **Listeyi Yenile**, **Diğer Kategorilerde de Kullan**, **Onay Bekleyen Öneriler › Tümünü Onayla**.

**Uzun seçim listeleri** (değer seçici, eksik alan penceresinin listesi, panel kategorisi seçimi): seçili satır listenin
gösterdiği ilk satırların dışında kalsa bile en üstte durur, arama her satırı bulur (`chosen-row.ts` › `chosenFirst`).

**Listede birden çok kez geçen ad** (N11 "Uzun Kol" ve "Uzun kol", Pazarama "MINT" ve "Mint", Hepsiburada "Pembe" ve sonu boşluklu
"Pembe"): bu yüzden hiçbir değer boş bırakılmaz. **Tüm Değerleri Eşle**, **Aynı Adlıları Seç** (Eksikleri Gider'de de) ve **Birebir
Eşle** sırayla şunu alır: panel değerinin zaten eşli olduğu, adı panel değeriyle harfi harfine aynı olan, mağazanın o alanda başka bir
kategoride kullandığı, fazla boşluksuz yazılan, en küçük kimlikli değer (`same-named-value.ts` › `pickSameNamed`; sunucuda Web Color ve
Shopify ürün türü için aynı sıra, `SameNamedReference.cs` › `SameNamedReference`). Kayıtlı eşleme değişmez. Seçici ikisini de listeler ve
altına pazaryeri kimliğini yazar ("Kimlik 4258418"); eşleme ada değil kimliğe bağlıdır. Aynı adlı karşılığı olmayan değer boş kalır.

**Marka Eşleme**: 1. **Yeni Marka Ekle**; 2. **Yeni Marka Eşleme** (Panel Markası ↔ {Platform} Markası, **Eşleştir**,
**Senkronize Et**, **Eşleştirmeyi Kaydet**) ve altında **Eşlenmemiş {Platform} Markaları**: ürün çekimi markaları
kendisi eşler; burada yalnız **çekimin eşleyemediği** markalar listelenir (eşlendiği panel markası kapalı, birden fazla
panel markasına eşli ya da aynı adlı panel markası başka bir markaya eşli); birini seçip panel markasını belirleyin ve
kaydedin (3.11); 3. **Kayıtlı Marka Eşleştirmeleri**. Marka seçici yalnız sunucuda arar
("Marka adı veya marka no ara..."); **otomatik seçim ve öneri yoktur** (`brand-reference.tsx` › `brandSearchLimit`).

**Platform farkları:**

| Platform | Kategori | Alan/Değer | Marka |
|---|---|---|---|
| Trendyol | var | var; Web Color ve Renk ayrı | **eşleme zorunlu** (yoksa `BRAND_MAPPING_REQUIRED`) |
| Pazarama | var | var | **eşleme zorunlu** |
| Hepsiburada | var | var; bir panel değeri birden çok HB değerine bağlanabilir (çakışma paneli bunu çakışma saymaz) | eşleme yok; panel markasının adı gider |
| N11 | var | var; "Marka" alanı kilitli, ürünün markası gider | eşleme yok |
| PttAVM | yalnız kategori ağacı | yok | eşleme yok; marka adı isteğe bağlı gider |
| Shopify | Ürün Türü | yok | panel markası adıyla gönderilir |

**Eşleme şablonları** (ayrı ekran yok; **Şablon** rozeti ve **Diğer Kategorilerde de Kullan** anahtarı):

- Bağlantı geneli iki tablo: alan şablonu ve değer şablonu. Elle kaydedilen her özellik/değer eşlemesi varsayılan olarak
  şablonu günceller (`CatalogContracts.cs` › `UpsertCatalogMappingCommand`).
- **Doldurma** yeni kategori eşlemesi kaydedilince ve kategorinin alan/değer listesi gelince çalışır; yalnız bir panel
  kategorisine eşlenmiş kategoriler doldurulur (`MappingTemplateFiller.cs` › `FillAttributesAsync`).
- **Asla ezmez**: kategoride o alanın eşlemesi varsa, panel değeri zaten eşliyse, kullanıcının sildiği eşleme (silinmiş
  olarak hatırlanır), pasif panel özelliği, kategorinin güncel listesinde olmayan değer.
- Marka ve kategori eşlemesi için şablon yoktur. Tam Sıfırlama ve Bağlantıyı Sil şablonları da siler (2.7).

**Platform Varsayılanları** (`AttributeDefaultsPanel.tsx` › `AttributeDefaultsPanel`): "Ürüne girilen değer her zaman önce gelir; varsayılan
yalnızca alan boşsa kullanılır." Bağlantı geneli, her kategoride geçerli. Kayıt tek kaynak taşır: liste değeri, serbest metin
ya da ürün alanı (Model Kodu / Stok Kodu / Barkod / Ürün Adı). Zorunlu alan eşlenmemiş ama varsayılanı varsa yayın durmaz.
Liste değeri ancak kategorinin güncel listesinde etkinse sayılır; ürün alanı kaynağı boşsa yayın `PRODUCT_FIELD_EMPTY` ile
durur (`ProductPublicationComposer.cs` › `ResolveAttributeDefaultsAsync`). N11 ve Pazarama yayını da varsayılan kullanır;
ekrandan ayarlanır. Seçilen değer, arama değişse de listede ilk sırada görünür. Kayıtlı varsayılan ancak
onaydan sonra kaldırılır.

**Gözden Geçirilecek Eşlemeler** (çakışmalar; Hepsiburada'nın bilinçli çoklu değer eşlemesi çakışma sayılmaz, kural
`MappingConflictRules.cs`): "Aynı Kategoride Birden Fazla Değer" — **Bunu Tut** diğerlerini siler;
"Kategoriler Arasında Farklı Değer" — **Hepsinde Bunu Kullan** (seçilen değer o kategorinin listesinde yoksa o kategori
atlanır; seçilen değer şablon olur) (`mapping-conflict-unify.ts` › `planUnify`).

**Referans listeleri indirme**: `{PLATFORM}_REFERENCE_SYNC` işiyle salt okunur: kategoriler, markalar, kategori alanları,
alan değerleri. Zamanlayıcı günde bir çalışır; son 24 saatte alınmış liste yeniden okunmaz. **Marka listesi yalnız
Trendyol ve Pazarama'da** çekilir ve **tam liste** alınır, ada göre arama yapılmaz (`ConnectionReferencePlan.cs` › `SupportsBrands`). Trendyol'un marka
listesi (836 bin marka, sayfada 200) ilk sayfadan sonra dörder sayfa birlikte okunur (`TrendyolHttpClient.Catalog.cs` › `ReadBrandPagesAsync`);
okuma yarıda kesilirse baştan başlar. Alan ve
değer listeleri yalnız eşlenmiş kategoriler için okunur.

**Küçülen liste uygulanmaz** (marka, kategori, alan ve değer listeleri; `ReferenceListShrink.cs` › `AllowedDrop`): okunan liste
kayıtlı olandan markada en çok 50, kategori, alan ve değer listesinde en çok 5 kayıt ya da (hangisi büyükse) %20 (en çok 2.000;
100.000'den büyük listede %2) eksik olabilir, boş liste hiç uygulanmaz. Fazlası eksikse hiçbir kayıt silinmez, eşlemeler arşive gitmez; iş 45 dakika arayla iki kez daha okur, sonunda
`REFERENCE_LIST_SHRANK` sorunu açılır. Küçülme gerçekse sahip ya da yönetici Kategori Eşleme'de (markada Marka Eşleme'de) **Küçülmeyi
Onayla** der; onay 48 saat geçerlidir, sonraki okuma bir kez uygular. Ürün çekimi sırasında okunan kısa liste de uygulanmaz, çekim
kayıtlı listeyle sürer. Bu sınırın altında kalan eksik (markada en çok 50, ötekilerde en çok 5 kayıt ya da beşte bir) yakalanmaz;
sınırdan kısa listede yalnız boş yanıt yakalanır. Shopify'ın ürün
türleri mağazanın kendi listesidir, kuralın dışındadır.

## 3.11 Platformdan Ürün Çek

_Son doğrulama: 9 Aralık 2026._

Pencere **Platformdan Ürün Çekme** (`ProductsPage.tsx` › `ProductsPage`). Desteklenen bağlantılar: Trendyol, Shopify,
Hepsiburada, N11, Pazarama, PttAVM; durum `ACTIVE` ya da `VERIFIED`. Yöntem: **Toplu Çekim** (varsayılan) / **Tek Ürün
Çekimi** (Trendyol'da ürün linki ya da model kodu, HB'de ürün ID, Pazarama/PttAVM'de barkod, N11'de model kodu).

**Modlar** (`product-import-options.ts` › `ProductImportMode`):

| Ekran adı | Dokunduğu | Dokunmadığı |
|---|---|---|
| **Tam Katalog Taraması** (varsayılan) | Trendyol'da tüm katalog okunur. Yeni ürünler tam açılır. Mevcut üründe içerik yazılmaz; yalnız boş desi doldurulur, yeni bedenler eklenmez ve "Eklenmeyen yeni beden" diye raporlanır (`CatalogImportService.ProductImportVariants.cs` › `FillMissingImportedDesi`; `CatalogImportService.ProductImportUpsert.cs` › `RemoteVariantsMissingFromPanel`; `CatalogImportService.ProductImport.cs` › `UnaddedSizesNote`). Pencerenin kip altı açıklaması da bunu söyler ("içeriği, fiyatı ve stoğu değişmez"); yalnız Hepsiburada seçiliyse yeni ürün de açmaz (`product-import-options.ts` › `productImportModeDescription`). | mevcut ürünün içeriği, fiyatı, stoğu |
| **Yeni Ürünleri Çek** | Panelde olmayan ürünleri tümüyle açar (varyant, seçenek, özellik, kategori, marka, görsel, fiyat, stok, bağ). Mevcut ürüne **yalnız yeni bedenleri** ekler. | mevcut ürünün adı, açıklaması, markası, kategorisi, görselleri |
| **Mevcut Ürünleri Güncelle** | Yalnız panelde eşleşen ürünler; asla yeni ürün açmaz ("Panelde eşleşen ürün yok; yalnız mevcut ürünler güncelleniyordu."). Alt kutulara göre yazar. Seçenek yalnız seçili bağlantılardan biri fiyat/stok yazan bir pazaryeriyse (Trendyol, Shopify) sunulur; yalnız Hepsiburada, N11, Pazarama ya da PttAVM seçiliyse gizlenir, çünkü bunlarda yazılacak bir şey yoktur (`product-import-options.ts` › `productImportOptionVisibility`). | kutusu işaretlenmemiş her şey |
| **Ürün Eşleme** | Yalnız pazaryeri **bağlarını** kurar; tam okur. N11/Pazarama/PttAVM'de teklifi olmayan varyantlara uzak fiyattan teklif açar; Trendyol, Hepsiburada ve Shopify'da otomatik fiyat/stok yazması açıksa o çalışmada bağladığı varyantlara panel fiyatıyla açar, gönderilmiş sayılır. Arşiv ürünleri, her kipte olduğu gibi, **Arşiv Ürünlerini Dahil Et** işaretliyse okunur (sahip kararı, 12 Kas). | ürün, marka, kategori, içerik, görsel, fiyat, stok |

**Ürün Eşleme nasıl eşler** (`CatalogImportService.ProductImportMapping.cs` › `MapExistingCatalogProduct`): önce barkod, sonra stok kodu, ikisi bulamazsa model
kodu + renk + beden. Tek varyanta inmeyen model kodu asla seçilmez. N11/Pazarama'da çapraz bakılır (uzak stok kodu ↔ panel
barkodu); Shopify barkod önceliklidir; PttAVM'nin kendi eşleyicisi vardır (aşağıda). Sonuç: Eşlenen · Zaten eşli · Panelde
karşılığı yok · Çakışma.
Shopify, N11 ve Pazarama bir modelin renklerini tek üründe toplar, panel her rengi ayrı kartta tutar: aynı modelin renk kartlarına düşen
ürünün varyantları tek tek bağlanır, uyarı yazılmaz. Farklı modellerin kartlarına düşerse eşleşmeyen sayılır.
Elle yazılmış ya da önceden kurulmuş bağı olan ilan, kodları panelde bulunmasa da eşli sayılır ve değişmez (`CatalogImportService.ProductImportMapping.cs` ›
`TiedListingsAsync`).

**Eşleşmeyen ürün sorun değildir, bilgidir** (sahip kararı, 1 Oca 2027; altı pazaryerinde aynı). Çekim ya da Ürün Eşleme bitince mağaza başına tek bildirim gelir:
"N11: 12 Ürün Eşleşmedi" (her beden ayrı sayılır; `UnmatchedListings.cs` › `TellAsync`). Zilde Bilgiler sekmesindedir, telefona gitmez, hiçbir sayaca girmez.
Sonraki çekim aynı satırı yeni sayı ve saatle yeniden okunmamış yapar (`ServerNotices.cs` › `Repeat.Renew`); eşleşmeyen kalmayınca satır okundu olur.
Bağı olan ilan için çekim de kayıt yazmaz. **Listeyi Aç** İşlem Takibi › Sorunlar'ı o pazaryerinin eşleşmeyen ürünleriyle
açar (Tür süzgecinde **Eşleşmeyen Ürün (Bilgi)**): satırda pazaryerindeki ad, kodlar ve neden yazar, **Panelde Ara** ürün listesini o kodla açar.
Hepsiburada ve Shopify'da ürün kartının Pazaryeri Kodları'na yazılan kod ilanı bağlar ve satırı o an kapatır (`ProductMarketplaceCodesService.cs` ›
`UpdateProductMarketplaceCodesAsync`); öteki dört pazaryerinde elle kod alanı yoktur, stok kodu ya da barkod pazaryerindekiyle aynı yapılıp Eşleştirmeyi Dene'ye
basılır ya da yeniden Ürün Eşleme yapılır. Okuma hatası, ret ve stoktan düşülemeyen satış (Eşleşmeyen Satış) sorun olarak kalır.

**PttAVM'de Ürün Eşleme** (`PttAvmProductMapping.cs` › `PttAvmProductMapping`, karar `PttAvmVariantMatch.cs` › `PttAvmVariantMatch`):

- **Önce barkod:** PttAVM'nin listede barkoduyla verdiği seçenek, aynı barkodu (ya da stok kodunu) taşıyan etkin panel seçeneğine
  bağlanır; iki tarafın renk adı farklı olabilir (PttAVM "Lacivert", panel "İndigo").
- **Listede olmayan seçenek bağlanmaz.** PttAVM ürünün seçenek listesini vermezse yalnız tek seçenekli model bağlanır.
- **Barkod yoksa renk ve beden adı** yalnız kesin olduğunda bağlar: listede tek renk ya da tek beden vardır ve model o renk ile bedeni
  bir kez taşır.
- **Belirsizse bağlanmaz, eşleşmeyenler listesine yazılır** (`PRODUCT_MAPPING_UNMATCHED`): aynı barkod iki panel seçeneğinde ya da PttAVM'de iki
  yerde, barkod başka modelde, PttAVM'nin verdiği renk ve beden adı okunamıyor ya da modelin başka bir seçeneğiyle aynı. Seçenek sonra
  bağlanınca uyarı kapanır.
- **Var olan bağ değişmez**; listede olmasa da kalır. Sahibin kestiği bağ açılmaz.
- PttAVM gönderimde seçeneği renk ve beden adıyla tanır: adı panelden farklı olan yeni bağ PttAVM'nin adını saklar
  (`MarketplaceVariantLink.ExternalOptionSignature`), fiyat, stok ve ürün gönderimleri o adla gider. Tam Katalog Taraması ve Tek
  Ürün Çekimi de kurduğu yeni bağda bu adı saklar.
- **Bir modelde aynı ad iki seçeneğe verilmez:** PttAVM iki seçeneği aynı adla listeliyorsa Ürün Eşleme de ürün çekimi de ikinci bağı
  kurmaz, bağlı seçeneğin adını da başka seçeneğin adına çevirmez; ikisi de eşleşmeyenler listesine yazılır. Yine de iki bağlı seçenek aynı adla
  gidecekse yalnız o ürün gönderilmez (`PTTAVM_VARIANT_NAME_REPEATED`, 2. bölüm).
- **Taslak ürün bağlanmaz:** kartı Taslak olan seçenek özette "Taslak" sayısında, Çekilen Kayıtlar'da adıyla görünür; Sorunlar'a
  yazılmaz.
- **Yeni bağın teklifi modelinin durumunu alır:** modelin PttAVM'deki öteki teklifleri etkinse ürün PttAVM'de satışa kapalı olsa da
  etkin açılır (PttAVM kapalı ürüne de fiyat ve stok alır), hepsi duraklatılmışsa duraklatılmış açılır. Modelin orada başka teklifi
  yoksa PttAVM'nin durumu geçerlidir: kapalı ürünün teklifi duraklatılmış açılır ve kendiliğinden gönderilmez (özet bunları ayrıca sayar).
- **Yeni bağ bir kez mutlaka gönderilir:** fiyatı ve stoğu PttAVM ile aynı olsa da gönderilmiş sayılmaz; böylece PttAVM'nin
  onayladığı bir fiyat kaydı oluşur. İlk fiyat ve stok olağan gönderimle ("Bekleyen Stok ve Fiyat Gönderimi")
  gider; ürün bütün gittiği için ürün fiyatı bağlı seçeneklerin en düşüğüdür, ötekiler farkla yazılır.
- **Yalnız Eşleme Özeti** (Gelişmiş Seçenekler; Ürün Eşleme'de, seçilenler arasında PttAVM varsa; pencere **işaretli** açılır):
  PttAVM'yi okur, bağ, teklif ve uyarı yazmaz. Düğme işaretliyken **Özeti Al**, değilken **Eşlemeyi Başlat** yazar. PttAVM ile
  birlikte başka pazaryeri seçiliyse özet yalnız PttAVM içindir, ötekilerde eşleme yapılır. İş yarıda kalıp yeniden başlarsa özet
  baştan sayılır. İşlem Takibi'nde adı **Eşleme Özeti**'dir; iş kaç seçeneğin bağlanacağını, Çekilen Kayıtlar her modelin seçeneklerini ve bağlanmayanın nedenini yazar.

**Gelişmiş Seçenekler** (`product-import-options.ts` › `ProductImportOptionVisibility`):

| Etiket | Varsayılan | Etki |
|---|---|---|
| **Mevcut Ürün Bilgilerini Güncelle** | kapalı | Açık: özellikler, seçenekler, varyant kodları ve görseller pazaryerindekiyle yazılır. **Gönderilmemiş panel değişiklikleri de ezilir.** Modelin sekiz alanı (ad, açıklama, KDV, desi, teslimat, garanti, marka, kategori) bu kutuyla da değişmez: aktarım var olan modeli değiştirmez, farklı gelen renk modelin değerini alır, yalnız modelde boş olan alan doldurulur (3.1). Kutu işaretliyse ilan son çekimden beri değişmemiş olsa da yazılır (`CatalogImportService.ProductImportUpsert.cs` › `SkipUnchangedListing`). Yeni beden/renkler doğru renk kartına eklenir; kullanıcının görsel atamaları, görsel sıralaması ve varyant satırlarının sırası korunur. Satış durumu hiç yazılmaz. |
| **Fiyatları Güncelle** | kapalı | panel satış ve liste fiyatı, fiyat geçmişi |
| **Stokları Güncelle** | kapalı | panel stoğu (`MARKETPLACE_STOCK_IMPORT`). Onay metni: "Değişen stoklar, otomatik gönderimi açık olan diğer pazaryerlerine de gönderilir." |
| **Arşiv Ürünlerini Dahil Et** (Shopify'da "Arşiv ve Taslak …") | **açık** | kapalıyken arşiv varyantları atılır |
| **Yalnız Eşleme Özeti** | açık | Ürün Eşleme, seçilenler arasında PttAVM varsa: PttAVM'de hiçbir şey bağlanmaz, iş özeti ne bağlanacağını yazar; işaret kalkınca bağlar |
| **Onay Bekleyen Ürünleri Dahil Et** | kapalı | Trendyol onay sürecindeki ürünler; N11/Pazarama/PttAVM'de her zaman dahil |

- **KDV hariç tutulan modelde** (KDV Dahil mi: Hayır) pazaryerinin fiyatı KDV dahil okunur, panel fiyatına KDV'siz karşılığı (dört ondalıkla) yazılır ve
  Özel Fiyat'ı kapalı mağaza fiyatları da KDV hariç olur: Trendyol'daki 1.200 TL %20 KDV'de panelde 1.000 TL durur, müşteri her mağazada 1.200 TL görür. Modelin
  KDV oranı boşsa panel fiyatı yazılmaz ve o fiyat gönderilmez (`PanelPriceOfferPolicy.cs` › `ImportedPanelPrices`; `PanelPriceOffers.cs` › `RepriceFollowersAsync`).
- **Güvenlik stoğu** olan mağazadan gelen stok, panelin orada göstermesi gereken sayıya eşitse panel stoğu değişmez: panelde 10, güvenlik stoğu 2, mağazada 8 ise
  panelde 10 kalır. Başka bir sayı gelirse o sayı yazılır (`CatalogImportService.ProductImportVariants.cs` › `MarketplaceStockTargetAsync`).
- Yalnız Fiyat ve/veya Stok işaretli, içerik kutusu kapalıysa **yalnız fiyat/stok** yazılır; kategori, özellik, görsel,
  içerik, desi, marka, bağ yazılmaz (`CatalogImportService.ProductImportUpsert.cs` › `ApplyFocusedPriceStock`).
- Fiyat ve stok gerçekte yalnız **Trendyol ve Shopify** için uygulanır; sunucu HB, N11, Pazarama, PttAVM'de bu seçenekleri
  siler (`SalesJobService.Jobs.cs` › `EnqueueProductSyncAsync`). Pencere bunu baştan söyler: yalnız bu platformlar seçiliyse ilgili
  kutuları hiç göstermez, karışık seçimde "Yalnız Trendyol ve Shopify'da uygulanır." notunu yazar; gözlem kipindeki platform
  için "panelde var olan ürünün bilgisi, fiyatı ve stoğu yazılmaz" notu çıkar (`product-import-options.ts` › `productImportOptionVisibility`).
- Trendyol'da Mevcut Ürünleri Güncelle modunda hiçbir kutu işaretli değilse **Çekimi Başlat** pasif olur.
- Bir bağlantıda aynı anda tek ürün çekimi çalışır; ikincisi reddedilir (`PRODUCT_SYNC_ALREADY_RUNNING`), yeni mağazanın kendiliğinden başlayan
  ilk Ürün Eşlemesi (`FirstSendPolicy` › `MatchKey`) sürüyorsa sıraya girer. Mağazada süren başka
  bir ürün işi (ürün gönderme, onay kontrolü, Yayın Kontrolü, Pazaryeri Karşılaştırması) varsa çekim sıraya girer ve o bitince
  başlar (`SalesJobService.Jobs.cs` › `Enqueue`); bildirim "Ürün Çekimi Kuyruğa Alındı" der ve bunu söyler.
- **Yerel düzenleme koruması**: panelde gönderilmemiş değişiklik varsa içerik korunur ve bağ `LOCAL_CHANGES_PENDING` olur;
  bu korumayı yalnız Mevcut Ürün Bilgilerini Güncelle aşar (`InventoryImportPolicies.cs` › `ProductImportMergePolicy`).
- Yayın kartındaki **Durumu Yenile** ürünü tek ürün çekimiyle arar. Trendyol'da bu çekim o kutu açıkmış gibi çalışır (özellik,
  seçenek, kod ve görseller Trendyol'dakiyle yazılır, panelde olmayan beden ve renkler eklenir, modelin dolu sekiz alanı değişmez) ve bildirimi bunu söyler; ama ilan son çekimden beri
  değişmediyse gönderilmemiş panel düzenlemesi kalır (onu yalnız sahibin işaretlediği kutu ezer; alınamayan modelin kendiliğinden yeniden
  denemesi de ezmez; `SalesJobService.Jobs.cs` › `EnqueueProductSyncAsync`); öteki
  pazaryerlerinde ürün bilgisi değişmez (`status-lookup-message.ts` › `statusLookupMessage`).

**Çekimde kategori, özellik, seçenek, marka** (sahip kararı 13 Kas 2026: çekim kategori ve markayı kendisi kurar ve
eşler; Shopify dışındaki her pazaryerinde):

- **Kategori**: önce kullanıcının kategori eşlemesi; yoksa ada/yola göre kök panel kategorisi; yoksa yeni kök yaprak
  kategori ve doğrulanmış eşleme açılır (`CatalogAttributeService.Attributes.cs` › `EnsureMappedCategory`). Bu, gözlem kipindeki
  Hepsiburada, N11, Pazarama ve PttAVM'de de yapılır; çekimin **açtığı** ürün eşlenen kategoriyi alır, var olan ürünün
  kategorisine dokunulmaz (`ObservedProductCategory`). Kök kategori adları tekildir (aynı adla ikinci kök açılmaz;
  `RootCategoryNamesUnique`, 13 Kas 2026).
- **Kaldırılan özellik, değer ve marka** (sahip kararı 24 Ara 2026): panelde kaldırılmış özellik, değer ya da kapatılmış marka yalnız **Mevcut
  Ürün Bilgilerini Güncelle** işaretli çekimde yeniden açılır (listede ya da ilanda geçiyorsa); işaretsiz çekimde kapalı kalır, aynı adla
  ikincisi açılmaz. Kapalı kalan Renk ya da Beden varyantın seçeneğini değiştirmez; ilan kaldırılmış bir değeri taşıyorsa kartın o özellikteki
  ataması (ortak ve varyanta özel) olduğu gibi kalır ve sorun kaydı açılmaz (`CatalogAttributeService.Attributes.cs` › `LeftToTheCardAsync`;
  `ImportedAttributeDefinition.cs` › `LeftClosedAsync`;
  `CatalogAttributeService.cs` › `EnsureAttributeValuesAsync`; `PanelBrandByName.cs` › `ReopenAsync`).
- **Özellik**: aynı adlı etkin panel özelliği kullanılır, yoksa açılır; değerler Trendyol listesinden yazılır. "Web Color"
  değerleri panel değeri olarak eklenmez.
  - **Web Color uyarısı** (sahip kararı 30 Ara 2026): çekim, o pazaryerinde eşli ve yayında olan varyant için Web Color uyarısı (rengin eşlemesi
    yok, renk panelde yok) açmaz, ilan Web Color söylemese de. Uyarı yalnız bağı kopan ya da kaldırılan, ilanı onay bekleyen ya da
    reddedilen varyanta yazılır: 24 bedenden biri koparsa yalnız o beden. Ölçü, ürün kartındaki "Eşleşti" ile aynıdır
    (`ProductListingHealth.cs` › `IsMatched`; `WebColorIssues.cs` › `IsLiveAsync`); onaysız listeden gelen ilanı çekim yayında saymaz. Açık uyarıyı
    çekim de günlük bakım da ancak varyant, Web Color alanı olan ve bağlı olduğu her mağazada yayındaysa kapatır; iki Trendyol mağazası olan
    firmada uyarı bu yüzden açılıp kapanmaz. Günlük bakım onaysız ilanı kayıtlı durumundan tanır (onay bekliyor, reddedildi); Trendyol'un panelin
    tanımadığı bir durumla verdiği onaysız ilanın durumu saklanmaz, onun uyarısını günlük bakım ilan onaylanmadan da kapatır. Kapanmış uyarı,
    varyant sonradan pazaryerinde bulunamaz olunca kendiliğinden yeniden açılmaz (ilanı yeniden yazan bir çekim açar): eksik eşlemeyi o zaman yayın kartı söyler ("'Web Color: Violet' için doğrulanmış Trendyol değer eşlemesi yok").
  - **Değer eşlemesi**: panel değeri o alanda güncel listedeki bir değere zaten eşliyse çekim aynı adlı ikinci bir eşleme eklemez ve var olan
    eşlemenin tarihini yenilemez; gönderilen değer sahibin seçtiği kalır (`CatalogAttributeService.cs` › `EnsureAttributeValuesAsync`).
  - **Benzer yazılan bedenler**: 36 ile 36" (inç), 90 ile 90+, 36 ile 36½ ayrı bedendir (`SizeMarks.cs` › `SizeMarks`); çekilen varyantın
    Beden seçeneği de ilandaki bedenle açılır, listenin sırası bunu değiştirmez; ama bir kart 36 ile 36"yı tek seçenek değerinde tutar:
    kartta biri zaten varsa öteki de ona bağlanır ve onun adıyla görünür (`CatalogImportService.ProductImportOptions.cs` › `UpsertCatalogOptions`). Kelime arasındaki + beden işareti sayılmaz
    ("Düğme + Fermuar" ile "Düğme - Fermuar" aynı değerdir). Panel ikisini tek
    değerde tuttuğundan çekim panel değerini yalnız kendi bedenine eşler; ötekini eşlemez, panel değerinin adını da değiştirmez. Öteki
    beden için **Kategori Özellikleri** penceresinde ayrı adla (ör. "36 inç") bir panel değeri açılıp eşlenir. Trendyol'a gönderimde panel değeri
    (36) hem 36'ya hem 36"ya eşliyse kendi yazılışındaki beden gider; başka adlı bir panel değerinde ("36 inç") en son yapılan eşleme gider
    (`SizeMarks.cs` › `OwnSize`; `ProductPublicationComposer.cs` › `ChooseExternalValue`). Varyantın Beden seçeneği 34, panel değeri 34" ise
    (ya da tersi) gönderim o panel değerinin eşlemelerinden yalnız varyantın kendi bedeniyle aynı yazılanı kullanır: 34, pazaryerinin 34'ü olarak,
    34" pazaryerinin 34"si olarak gider; öyle bir eşleme yoksa beden için değer eşlemesi istenir (serbest metin kabul eden alana varyantın kendi yazısı
    gider). Aynı kartta 34 ve 34" birlikteyse ikisi aynı değerle gitmez: kendi yazılışı eşli olmayan bedende gönderim durur.
    Kartta tek başına duran 34" yalnız pazaryerinin 34'üne eşliyse ve o alanın güncel listesinde etkin bir 34" varsa da tahmin edilmez: gönderim durur
    ve o bedenin eşlenmesi istenir (tersi de öyle); listede 34" yoksa yapılan eşleme gider. Eşleme yalnız güncel listede geçerlidir: liste elde yoksa
    gönderim eşlemesiz değerdeki gibi durur (`SizeMarks.cs` › `ListedAlikeAsync`). 34/36, 34+ ve 34½ ayrı
    bedendir (Trendyol, Hepsiburada, n11 ve Pazarama; `SizeMarks.cs` › `Option`, `VariantOptionRows.cs` › `OfCardAsync`). Yayın kontrolü aynı kuralla
    önceden söyler: bedenin panelde hangi değerle durduğunu ve o değere hangi pazaryeri değerinin de eşleneceğini yazar (`PublicationValueRefusal.cs` › `Option`).
- **Seçenek**: Renk/Beden panel seçeneği ve değerleri açılır ya da yeniden kullanılır.
- **Marka** (sahip kararı 12 Kas 2026): çekim ilanın markasını **kategori gibi kendisi kurar**, pazaryerine ayrıca soru sormadan, yalnız
  ilanın taşıdığından (`ImportedBrandRule.cs` › `ImportedBrandRule`; `CatalogImportService.ProductImportUpsert.cs` › `ImportBrandId`):
  1. bu bağlantıda ilanın marka numarasına bir eşleme varsa o panel markası (doğrulanmamışsa doğrulanır);
  2. yoksa **aynı adlı panel markası** alınır ve eşlenir;
  3. o da yoksa ilanın adıyla **yeni panel markası açılır** ve eşlenir (doğrulanmış, kaynağı "çekim").
  - Eşleme yalnız marka numarası taşıyan ilanda yazılır (Trendyol). Hepsiburada, N11, Pazarama, PttAVM ve Shopify ilanları
    yalnız marka adı taşır (PttAVM hiç taşımaz): çekimin açtığı üründe marka panelde ada göre bulunur ya da açılır,
    **eşleme yazılmaz**.
  - Kapatılmış panel markası yalnız **Mevcut Ürün Bilgilerini Güncelle** işaretli çekimde yeniden açılır, işaretsizken ürün markasız kalır; bir pazaryeri markası iki panel markasına eşliyse ya da aynı adlı panel
    markası başka bir markaya eşliyse ürün markasız kalır ve marka **Eşlenmemiş {Platform} Markaları** listesine düşer
    ("…çekimde eşlenemedi: … Eşleştirmeler › Marka Eşleme'de kontrol edin.", `ImportedBrandRule.cs` › `UnusableSummary`).
  - Marka bir model alanıdır (3.1): çekim **var olan** modelin markasını değiştirmez; farklı markayla gelen renk modelin
    markasını alır. Marka kuralı yalnız yeni açılan modelde (ilk getirilen kart) ya da markası boş modelde işler. Yalnız
    fiyat/stok ve **Ürün Eşleme** markaya hiç dokunmaz.
- Shopify, HB, N11, Pazarama, PttAVM **yalnız gözlem** modundadır: mevcut ürünün içeriğine, markasına ve kategorisine
  dokunmaz, yalnız eşleşen panel ürününe bağlanır; panelde olmayan ürünü açarken marka ve eşlenen kategoriyi verir.
  Bağlı ilan bağlı olduğu varyantta kalır, başka renk kartında olsa da: pazaryerindeki stok kodu ya da barkod başka bir varyantı gösterse de
  yeniden çekim ürün ekranında elle yazılan kodu geri almaz (`CatalogImportService.ProductImportVariants.cs` › `UpsertCatalogVariant`). Stok kodu,
  Shopify'da da barkod, yalnız henüz bağı olmayan ilanın yerini bulur. Hepsiburada kodu büyük harfle saklanır (`ProductMarketplaceCodesService.cs` ›
  `MarketplaceCode`). Panelden açılmamış bir Shopify ürününe bağlı kartta **Güncelle** bağı silmez: ürün bilgisi gönderilmez ve nedeni yazar,
  fiyat ve stok bağdan gitmeye devam eder (`ShopifyMatchedCard.cs` › `KeepAsync`).
  Mevcut ürünün **ortak özelliklerine** (Cinsiyet, Kalıp gibi) de dokunmaz: ne yazar ne siler
  (`CatalogImportService.ProductImportUpsert.cs` › `UpsertListingVariants`).
  Panel kategorisinin **zorunlu özellik kuralı** da panelindir: kayıtlı kural değişmez, kategoriye ilk kez gelen özellik isteğe
  bağlı açılır; yalnız çekimin kendi açtığı kategori pazaryerinin zorunlularını alır (`CatalogAttributeService.cs` › `EnsureMappedAttribute`).
  Var olan panel özelliğinin **adı ve türü** de kalır: çok seçimli özellik tek seçimliye dönmez (n11 ve Pazarama kaç değer aldığını
  bildirmez), metin özelliği metin kalır ve ilanın değeri metin olarak yazılır (`ImportedAttributeDefinition.cs` › `EnsureAsync`).
  Varyantlarının hepsi başka panel ürünlerine çıktığı için açılmayan ürünün yeni markası da açılmaz.
- İş türleri: `PRODUCT_SYNC`, `SHOPIFY_PRODUCT_SYNC`, `HEPSIBURADA_PRODUCT_SYNC`; her seçili bağlantıya ayrı iş. İlerleme
  kartı **Devam Eden Çekimler** (Alınan / İşlenen / Atlanan / Hatalı; **Durdur**). Bir ürün grubu hata verirse
  `PRODUCT_IMPORT_FAILED` yazılır ve devam edilir; hepsi başarısızsa iş incelemeye düşer. Trendyol ve Hepsiburada'da alınamayan model
  30 dakika, 2 saat ve 8 saat arayla kendi işinde üç kez yeniden okunur; düzelip sonra yeniden bozulan model yeni üç deneme alır, hiç
  düzelmeyen almaz (`ProductImportRetryPolicy.cs` › `JobDedupKey`).

## 3.12 Excel ile içe / dışa aktarma

_Son doğrulama: 9 Aralık 2026._

**İçe / Dışa Aktar** → "Ürünleri İçe / Dışa Aktar" (`ProductTransferDialog.tsx` › `ProductTransferDialog`).

**Dışa aktarma** (**Excel'e Aktar**): kapsam **Tüm Varyantlar**, **Maliyeti Eksik Olanlar**, **Desisi Eksik Olanlar**.
1 satır = 1 varyant; arşivlenmemiş ürün ve varyantlar. Kolonlar: Ürün Adı, Varyant, Stok Kodu, Barkod, Model Kodu, Marka,
Kategori, Durum, Panel Satış Fiyatı, Panel Liste Fiyatı, KDV Oranı, Stok (ana depo), Maliyet (₺), Desi, **Açıklama**; her
mağaza için "<Mağaza> Satış Fiyatı" ve "<Mağaza> Liste Fiyatı"; en sonda **İndirilen Stok**, dosya indirilirkenki stok (`ProductTransferService.cs` › `ExportAsync`). Açıklama sütunu modelin
açıklamasını her satıra yazar; Excel hücresinin sınırını (32.767 karakter) aşan açıklama boş bırakılır ve notlarda modeliyle
adı geçer. İkinci sayfa ("Açıklama" adlı) dosyanın nasıl düzenleneceğini anlatan notlardır.

**İçe aktarma** (.xlsx ya da .csv, en çok 10 MiB, 20.000 satır):

- **Panele Aktarılacak Alanlar**; varsayılan yalnız **Maliyet + Desi**. Gruplar: Ürün Bilgileri (Ürün Adı,
  **Açıklama**, **Marka**, Barkod, Model Kodu), Fiyat ve Vergi (Panel Fiyatı, KDV Oranı), Stok ve Lojistik (Stok — ana depoya
  `MANUAL_ADJUSTMENT` "Excel"; Desi), Maliyet, Mağaza Fiyatları.
- **Rol** (SEC-003, 6 Ara 2026): Stok, Mağaza Fiyatları, Panel Fiyatı ve Marka pazaryerine ulaşan alanlardır; bunları içeren
  bir dosyayı yalnız hesap sahibi ve yöneticiler uygulayabilir (Toplu Değer Ata gibi; diğer rollere 403
  `PRODUCT_TRANSFER_ELEVATED_REQUIRED`, pencerede bu kutular kilitli). Maliyet, Desi, Ürün Adı, Açıklama, Barkod, Model Kodu
  ve KDV Operasyon rolüne açık kalır. **Dışa aktarma** maliyet taşıdığı için Salt Okunur role kapalıdır (SEC-009).
- **Fiyat koruması** (dosyanın kendi sınırı): dosya 50'den fazla mağaza/panel fiyatını değiştiriyorsa ya da tek bir fiyatı
  %30'dan fazla değiştiriyorsa (ilk kez verilen fiyat yalnız sayıya girer: karşılaştırılacak eski fiyat yoktur, otomatik gönderim ilk fiyatı da gönderir)
  önizleme "Fiyat değişikliği beklenenden fazla" der ve **Büyük Fiyat Değişikliğini Onaylıyorum** işaretlenmeden kaydetmez; sunucu da kayıtlı fiyatlarla yeniden ölçer ve onaysız isteği 409
  `PRODUCT_TRANSFER_PRICE_GUARD` ile hiçbir şey yazmadan reddeder. Onaylanan dosya yazılır ve gönderilir.
  Koruma tek istek başına ve yalnız fiyatlara bakar: dosyayı parçalara bölmek onu aşar, stok değişikliği hiç ölçülmez;
  bu yüzden pazaryerine ulaşan bu alanlar ayrıca yalnız sahip ve yöneticilere açıktır. Panel fiyatı değişince Özel Fiyat
  seçili olmayan mağaza fiyatları da güncellenip gönderilir; fiyat kaydı olmayan bağlı varyant panel fiyatıyla gider.
- **Model genelindeki alanlar**: Ürün Adı, Açıklama, KDV Oranı, Desi ve Marka modelindir (3.1). Değişen değer modele ve bütün
  renklerine yazılır; sonuç "Model İçindeki N Renge Uygulandı" der. Karşılaştırma yalnız o alanı **değiştiren** satırlar
  arasında yapılır: tek satırı değiştirmek yeter, eski değeri taşıyan diğer satırlar değişmemiş sayılır; bir modelin satırları
  iki farklı yeni değer isterse o modelin satırları reddedilir ve model adıyla bildirilir
  (`ProductTransferFileParser.cs` › `Disagreements`, model = marka + model kodu). Dosya bir modelin renklerine farklı model
  kodları yazıyorsa (ya da birine yeni kod yazıp ötekinin kodunu siliyorsa) modelin arşivde olmayan her rengine yeni kod yazılmalıdır;
  eksik renk varsa modelin kodu değişen satırları, eksik renklerin adıyla reddedilir. Bu satırlardan biri hatalıysa (okunamayan
  hücre, stok, fiyat, barkod …) modelin bütün kod değişiklikleri reddedilir. Yalnız bir taslak rengin kodunu silmek öteki
  renkleri taşımaz, onlar dosyada istenmez. Kodları ayıran ya da silen dosyada o modelin bu beş alanından hiçbiri değiştirilemez: kodu ya da bu alanları değiştiren satırları, karışan
  alanların adıyla reddedilir, kodlar tek başına yüklenebilir (`ProductTransferFileParser.cs` › `ModelSplits`,
  `ProductTransferModelSplit.cs`). Kategori, teslimat süresi ve garanti dosyayla yazılamaz.
- **Açıklama**: HTML yazılabilir; düzenleyicinin kurallarıyla temizlenir, en çok 60.000 karakter, boş olamaz. Tablo
  tutulmaz, metni kalır: hücreler boşlukla, satırlar satır sonuyla ayrılır (`ImportedHtmlSanitizer.cs` › `SeparateTableText`). Boş hücre
  açıklamayı değiştirmez ve silmez. Önizleme değişen açıklamayı tek satırda "Açıklama Değişti (N Karakter)" diye gösterir.
- Formül gibi başlayan metin (`=`, `+`, `-`, `@` …) Ürün Adı ve Açıklama'da yalnız **değişen** değerde reddedilir; panelin
  zaten tuttuğu böyle bir metin dosyada olduğu gibi geri yüklenirse değişiklik sayılmaz.
- **Eşleştirme anahtarı**: önce Stok Kodu, yoksa Barkod. Barkod alanı seçiliyse satır **yalnız** stok koduyla eşleşir. Stok
  kodu asla yazılmaz. Kolon sırası önemsizdir.
- **Boş hücre = değişiklik yok.** "-", "–", "—" ya da "sil" yalnız Maliyet ve Model Kodu'nu siler (taslak olmayan kartta Model Kodu silinemez, 3.2). Desi hiçbir kartta silinemez: "Desi silinemez; yeni desiyi yazın ya da hücreyi boş bırakın." **Maliyet 0 =
  mevcut maliyeti siler** (sahip kararı). Desi 0 olamaz ve en çok 9.999'dur.
- **Marka** sütunu (başlık "MARKA", Ravencia'nın indirdiği dosyada da var): marka modelindir, yani modelin bütün renk
  kartlarına yazılır ve silinemez; modeli o markaya taşır, o markada aynı kodlu model varsa reddedilir. Ad `PanelBrandByName`
  ile bulunur ya da açılır (3.9); aynı modelin satırlarında farklı marka varsa satır hatalı sayılır; paneldeki kapalı marka
  "Eşleştirmeler › Marka Eşleme'den açın" hatası verir. Marka değişince
  ürünün pazaryeri bağları "yerel değişiklik" işaretlenir, pazaryerine bir şey gitmez (`ProductTransferService.cs`;
  `ProductTransferFileParser.cs`).
- **Yeni ürün açmaz**: eşleşmeyen satır "Eşleşmedi" olur. Eşleşmeyen, belirsiz ve hatalı satırlar kaydedilmez; diğerleri
  **Değişiklikleri Kaydet (n)** ile hepsi ya da hiçbiri yazılır. Önizlemeden sonra kayıt değiştiyse "…dosyayı yeniden
  yükleyin." Önizleme ilk 200 satırı gösterir; Kaydet hepsini yazar.
- Ad, barkod ya da model kodu değişirse ürünün pazaryeri bağları "yerel değişiklik" işaretlenir; pazaryerine bir şey gitmez.
- KDV Oranı değişirse de pazaryerine kendiliğinden bir şey gitmez; sonuç penceresi yeni oranın Ürün Bilgilerini Güncelle ile gideceğini söyler.
- **Panel Fiyatı** değişen bedenin panel fiyatını izleyen teklifleri (Özel Fiyat kapalı ya da seçimi
  hiç kaydedilmemiş; ilk panel fiyatında da) yeni panel fiyatına çekilir; aynı dosyada o teklife Mağaza Fiyatı da yazıldıysa o
  fiyat Özel Fiyat için saklanır (`PanelPriceOffers.RepriceFollowersAsync`).
- **Stok, indirilen stokla karşılaştırılır** (sahip kararı, 24 Ara 2026: "Değişen Satırlar Atlansın";
  `ProductTransferDownloadedStock.cs` › `Skip`). Stok hücresi İndirilen Stok ile aynıysa stok yazılmaz, satırın öteki alanları yazılır. Hücre
  değiştirilmiş ve panelin stoğu indirmeden sonra değişmişse satırın tamamı atlanır; önizleme ve sonuç atlanan satırları indirilen, dosyadaki ve
  şimdiki stokla listeler. İndirilen Stok sütunu olmayan (eski) dosyada ya da bu hücresi boş satırda stok karşılaştırılamaz: dosyadaki sayı
  yazılır ve önizleme "N satırın stoğu karşılaştırılamadı" diye uyarır.
- **Mağaza Fiyatları** değişen etkin teklifler için fiyat gönderim işi açar — ama yalnız bağlantının otomatik fiyat **ve**
  stok yazması açıksa (`ProductTransferApplyRun.cs` › `EnqueuePriceChangesAsync`). Giden, geçerli fiyattır (2. bölüm): Özel
  Fiyat'ı kapalı ve panel fiyatı kayıtlı teklifte dosyanın mağaza fiyatı saklanır (`ChannelOffer.OwnSalePrice`), panel fiyatı
  gitmeye devam eder ve gönderim işi açılmaz; dosya Özel Fiyat'ı açmaz (`ProductTransferApplyRun.cs` › `WaitsForOwnPrice`). Özel Fiyat
  açılınca saklanan fiyat kutuya gelir ve Kaydet ile gider (`own-price-amount.ts` › `waitingOwnPrice`). İndirilen dosyada mağaza
  sütunu saklanan fiyatı gösterir; sonuç kaç fiyatın saklandığını söyler.

## 3.13 Yayınlama ve güncelleme

_Son doğrulama: 22 Aralık 2026 (yayın kontrolü gönderimin kendisidir, her eksik bir kez yazılır ve kendi alanını açar; onay kontrolünün takibi ve Trendyol'da bulunamayan ürün; değer kuralı tek; Trendyol'da isteğe bağlı alanın eşlenmemiş değeri sarı uyarı, gönderilmez; silme kontrolü önce kartın son okumasına bakar)._

**Yayınla** (4. adım): mağaza kartları seçilir; düğme **Yayınla** (yeni kartta **Ürünü Oluştur**). Sıra: ürünü kaydeder →
seçili mağazalara kanal fiyatı yazar → her renk kartı için yayın işi açar; zaten yayında ya da yayını sürmekte olan kart
atlanır (pazaryerinin kabul edip onayını beklediği "Onay Bekliyor" kartı da sürüyor sayılır, yeniden gönderilmez;
  `publication-status.ts` › `isPublicationStatusPending`) (`product-publication-submit.ts` › `marketplacePublishLines`; `ProductEditorSaveService.cs` › `UpdateProductAsync`).
Kartın yalnız eksik varyantları gidince sonuç bildirimi gönderime alınmayanları ayrı sayar: "zaten yayında", "onay bekliyor" ya da
"önceki gönderim sonucu bilinmiyor"; sonuncusu varken bildirim başarılı değil **İnceleme Bekliyor** başlığıyla gelir; hiç varyant gitmediyse başlık **Yeni Gönderim Yapılmadı**'dır
(`job-outcome.ts` › `jobOutcome`; `PublicationUnsentVariants.cs` › `PresenceAsync`).
Dörtten çok iş izlenirken sorunsuz görünen işler, bitince en çok 200 tanesine kadar tek tek okunup atlanan varyantları aranır;
okunamayan ya da sınırın üstünde kalan varsa bildirim bunu sayısıyla söyler (`job-outcome.ts` › `followJobOutcomes`).
İşi bitmiş ama sonucu öğrenilememiş gönderim (pazaryeri yanıtında her varyant yoktu ya da satış durumu geri okunamadı)
açık ekranda da zildeki sözle yazılır: "gönderildi ama sonucu bilinmiyor", başarılı sayılmaz ve bildirim kutusunda kalır
(`job-outcome.ts` › `endedUnknown`; sunucuda `RunningSendNoticeText.cs` › `EndedUnknown`).

- Hazırlık kontrolleri: temel ürün verileri, kaydın istediği zorunlu alanlar (3.2: desi, garanti, teslimat süresi, stok kodu,
  fiyatlar, KDV), görseller, varyantlar, kategori özellikleri ve seçenekler, varyant görselleri, Web Color (Trendyol); Shopify
  yalnız ad, açıklama, görsel, varyant ve kategori ister. Zorunlu eksiği olan kart seçilemez (**Zorunlu Eksik**); "Kategori
  Eşle", "Marka Eşle" ve "Şimdi eşle" (**Eksik Değer Eşlemeleri**) buradan açılır.
- **Reddedilecek mağaza seçilemez** (sahip, 22 Ara 2026). Üç yayın
  yeri de mağaza seçilmeden önce sunucuya sorar (`POST /products/publication-readiness`): sunucu, Yayınla'nın kendi hazırlığını
  (mağaza koşulları ve pazaryerinin ürün derleyicisi) hiçbir şey göndermeden ve yazmadan çalıştırır, bulduğu **bütün** nedenleri
  döner (`CatalogPublicationService.cs` › `CheckAsync`, `PublicationDryRun.cs`, `PublicationReadinessService.cs`). Kural tek yerdedir:
  gönderimin reddettiği şey pencerede aynı cümleyle görünür. Örnekler: eşlenmemiş marka (Trendyol, Pazarama), mağazada başka bir
  üründe olan barkod, pazaryerinin ad uzunluğu, KDV oranı, desi, N11 kargo şablonu, kapalı dış yazma. Her nedenin adı ve
  düzeltme yeri `PublicationGapCatalog` listesindedir; listede olmayan ret kodu testi kırar (`PublicationGapCatalogTests`).
  Pazaryerine bağlanılmaz: yalnız pazaryerinin verebileceği ret gönderimden sonra gelir. Kontrolün bilemediği tek ret
  Hepsiburada görsel kopyasıdır (`PRODUCT_MEDIA_COPY_FAILED`), kopya gönderimde hazırlanır.
  - İlk yayında mağazada fiyat satırı yoktur; kontrol, Yayınla'nın yazacağı satırları hesaplar (`PublicationOfferPlan.cs`).
  - Düzenleyicide kaydedilmemiş değişiklik ya da henüz kaydedilmemiş ürün varsa sunucuya yalnız mağaza ve marka sorulur; ötekini
    form kontrolleri söyler. Yayınla önce kaydeder, gönderim yeniden denetler.
  - Modelin renk kartlarından yalnız bazıları gidemiyorsa mağaza seçilir, gidemeyenler sarı uyarıda nedeniyle yazar.
  - **Gönderilmeyecek varyant**: Trendyol'da zaten olan karta varyant eklenirken fiyatı, görseli, stoğu, barkodu ya da bir özelliği
    uygun olmayan varyant geride kalır, ötekiler gider (sahip, 11 Kas 2026). Kontrol geride kalacakları gönderimin kendi cümlesiyle ve stok
    koduyla söyler: kart seçilebilir, "Yayın için seçildi, 2 varyant gönderilmeyecek" yazar, sarı rozetinde her neden düzeltme yeriyle durur;
    Eksikleri Gider'de adımların altında ayrı bölümdedir ve adım sayılmaz. Hiçbir varyant gidemiyorsa aynı nedenler zorunlu eksiktir. Sonuç
    da (tekli ve toplu) gönderilmeyen varyantları nedeniyle yazar (`PublicationDryRun.cs` › `LeaveOut`, `BulkPublicationResult.LeftOut`,
    `publication-left-out-variants.ts`). Toplu Yayınla, pazaryerinde duran kartı yeniden göndermez; yalnız bir varyantı orada bulunamayan
    ya da reddedilen kartı gönderir, bu uyarı orada o kartlarda çıkar. Toplu pencerenin kontrolü de aynı kuralı okur: bağlantısı koparılmış
    ya da eşli varyantı olan karta yeni varyant eklenmişse kart hazır değil, zaten orada sayılır (`BulkPublicationSkip.cs` › `StateOf`).
  - PttAVM ve Shopify model ailesini tek ürün olarak alır, ama her renk kartı kendi durumuyla değerlendirilir: taslak ya da arşivli
    kart yalnız kendini engeller ve aile onsuz gider; kartın kendi yayın kaydı, eşleşmesi ve süren gönderimi kardeşine geçmez.
  - **Gönderilmiş kartın kategori ya da marka eşlemesi değişmişse** gönderim durur (`LISTING_MAPPING_CONFLICT`): panel gönderilmiş ürünü
    pazaryerinde başka kategoriye ya da markaya taşımaz. Uyarı eski ve yeni adı ve nereden eskisine döndürüleceğini yazar
    (`ListingMappingConflict.cs` › `ListingMappingConflict`; Trendyol, Hepsiburada, N11, Pazarama, PttAVM).
  - **Shopify'da yayındaki modelin markası ya da model kodu değişmişse** Yayınla da Güncelle de durur
    (`SHOPIFY_PRODUCT_ADDRESS_CHANGED`): ürünün Shopify adresi bu ikisinden üretilir, gönderilse ikinci ürün açılırdı. Marka ve model kodu
    eskisine döndürülünce ya da eski ürün Shopify'dan silinip Bulunamadı olunca yine gider (`ShopifyMovedAddress.cs` › `ShopifyMovedAddress`).
    Eski üründe modelin başka renkleri de duruyorsa o ürün silinmez, kodlar geri alınır. Dosyayla modelin yalnız bir rengini başka model
    koduna ayırmak da, renk Shopify'da yayındaysa (kendi gönderimiyle ya da kardeş rengin gönderimiyle gitmiş olsun) bu engele takılır.
  - **Durum Okunamadı**: sunucudan bir kart için yanıt gelmediyse mağaza hazır sayılmaz ve seçilemez; çipe basınca yeniden sorulur.
    Toplu yayında okunamayan kayıt eksik sayılmaz: kartta ayrı yazar ("1 hazır, 1 eksik, 1 okunamadı"), **Yeniden Dene** yalnız
    onları yeniden sorar, Yayınla onları göndermez (`bulk-publish-readiness.ts` › `summarizeConnectionReadiness`). Bir kaydın kontrolü
    beklenmeyen bir hatayla durursa o kayıt da okunamamış sayılır; ötekilerin kontrolü biter ve Yayınla açılır.
  - Her neden hangi pazaryeri alanı ve hangi panel değeri için olduğunu kimliği ve adıyla söyler (`PublicationRefusalTarget.cs`):
    pencerenin kendi kontrolünün de bulduğu eksik bir kez yazılır, çipi o alanı açar ("Kol Tipi"). Alana serbest metin yazılmışsa
    eşlenecek değer yoktur, düzeltme ürünün formundadır. Varyant seçeneğinin (Beden: 4XL) panelin etkin değerleri arasında karşılığı
    yoksa da eşlenecek değer yoktur: çip **Ürün Varyantları** adımını açar; panel değeri olup mağazada eşlenmemişse değer eşlemesini açar.
    Aynı nedenden birkaç tane varsa (güncel listede kalmamış iki özellik eşlemesi, iki beden) her biri ayrı yazılır.
  - Her kart sunucuya bir kez sorulur. Toplu yayında istek başına 25 kayıt gider, aynı anda en çok 4 istek; ürünler de 25'er 25'er
    okunur (`POST /products/views`, yalnız okur).
  - Panelde yapılan her kayıttan sonra (ürün, fiyat, görsel, eşleme, bağlantı) açık pencere sunucuya yeniden sorar; kayıttan önce
    sorulmuş bir yanıt kullanılmaz (`shared/api/writes.ts`, `publication-server-readiness.ts`). Yeni yanıt gelene kadar seçili kart
    "Zorunlu alanlar kontrol ediliyor…" yazar ve **Yayınla** kapalıdır (`use-send-check.tsx`), nedeni düğmenin yanında yazar; bağlantı
    yoksa bunu söyler. Fiyat onayından gelen kayıt da kontrol sürerken gönderilmez. Aynı sorunun arka planda yeniden okunması Yayınla'yı
    kapatmaz (`readiness-checking.ts`). Yanıt alınamazsa eskisi geçerli sayılmaz, kart "Durum Okunamadı" olur. Toplu yayında mağaza, onu soran son kontrol bitince açılır (`use-bulk-readiness.ts`).
  - Dış yazma kapalıyken Yayınla ve Platformlarda Güncelle aynı cümleyi yazar (`CatalogPublicationService.cs` › `WritesClosedMessage`).
  - **Marka Eşlemesi** çipi **Marka Eşle** penceresini yayın penceresinin üstünde açar (`BrandMappingDialog.tsx`); marka adına göre
    hiçbir şey seçilmez, kaydedince kart yeniden kontrol edilir.
- **Değer kuralı tek** (sahip, 18 Ara 2026: "kırmızı hata yoktu ama gönderemedi"): üründe değeri olan bir özelliğin değeri o
  mağazada eşlenmemişse (ya da eşlemesi eski listedeyse) alan **isteğe bağlı olsa da** zorunlu eksiktir: kırmızı yazılır
  ("Ürün Detayı" çipi, "“Yıkamalı” değeri Trendyol’da eşlenmemiş."), Eksikleri Gider'in değer adımına düşer ve mağaza seçilemez;
  çünkü yayın işi bu değeri gönderemez ve kartı reddeder. Mağazanın kabul etmediği serbest değer de öyledir. **Trendyol'da**
  (sahip, 19 Ara 2026: "pazaryerinde zorunlu değilse sarı olmalı") Trendyol'un kategori listesinde zorunlu olmayan alanın
  eşlenmemiş ya da eski eşlemeli değeri sarı uyarıdır ("… eşlenmemiş. Alan zorunlu değil; eşlenene kadar bu değer
  gönderilmez."), mağaza seçilebilir ve yayın işi o alanı göndermeden kartı gönderir (`ProductPublicationComposer.cs` ›
  `LeftOutAssignments`); zorunlu alanda kırmızı kalır. Güncelleme de aynı kuralı izler (sahip, 19 Ara 2026: "sarı olan uyarılar
  engel olmasın"): isteğe bağlı alanın eşlenmemiş değeri güncellemeyi durdurmaz, değer gönderilmeden gider; sonuçta sarı satır
  "Eşlenmemiş değerler gönderilmedi: Ürün Detayı: Yıkamalı, Koleksiyon: Düğün/Nikah", güncelleme özetinde sarı "Trendyol'a
  gönderilmeyecek (eşlenmemiş): …" yazılır (`ProductUpdateQueued.LeftOutValues`, kod `ATTRIBUTE_VALUE_LEFT_OUT`). Tek istisna
  veri kaybıdır: Trendyol özellik listesini güncellemede bütün olarak değiştirir ("Attribute'lardan herhangi biri
  güncellenecekse tüm attribute ve değerleri gönderilmelidir"), bu yüzden özellik listesini gönderen güncelleme (onaysız ürünün tam
  güncellemesi, onaylı üründe Özellikler seçiliyse) Trendyol'un tutuyor olabileceği bir değeri dışarıda bırakacaksa durur (kırmızı:
  "'Ürün Detayı: Yıkamalı' Trendyol'da kayıtlı olabilir ve bu gönderimle silinirdi …", `PublicationValueRefusal.WouldDelete`,
  bütün değerler virgülle). Tutuyor olabileceği değer önce kartın son okumasından bulunur (sahip, 19 Ara 2026): ürün
  çekimi (tam çekim; yalnız yeni, yalnız eşleme, yalnız fiyat ya da stok gibi odaklı çekimler yalnız kendi alanını yazar) ve gece
  doğrulaması Trendyol'un onaylı ürün listesini okurken her kartın alan ve değer kimliklerini yayın kaydına yazar
  (`channel_listing_profiles.RemoteAttributesJson` ve `RemoteAttributesReadAt`, `CardAttributeReads.cs`; ek istek yok, onay
  bekleyen liste okunmaz, değişmeyen listede yalnız okuma zamanı yenilenir). Okuma en çok 7 günlükse: okumada alan yoksa değer sarı
  kalır ve gönderim gider; alan varsa ya da okumadan sonra (ya da okumadan en çok bir gün önce biten) bir panel gönderimi o alanı
  taşıdıysa kırmızıdır. Okuma yoksa ya da 7 günden eskiyse gönderim geçmişi karar verir: kart içe aktarılmışsa, panelden çıkmış (hiç çalışmadan iptal edilen ya da kapalı bağlantı veya dış yazma yüzünden ilk çalışmasında duran iş sayılmaz) bir
  gönderim o alanı taşımışsa ya da özellik listesini taşıyan başarılı bir gönderimi bilinmiyorsa kırmızı
  (`PublicationLeftOutHistory.cs`; ürün oluşturma ve güncelleme işleri silinmez, kanıt onların yüküdür). Bir güncelleme yalnız gerçekten
  gönderdiği özellik listesiyle sayılır: onaylı üründe yalnız Görseller gönderen iş kartın bütün içeriğini yanında saklasa da özellik
  taşımış sayılmaz; hangi listeyi gönderdiği yazmayan iş özellik listesini ulaştırmış sayılmaz (`AttributeLists`). Onaylı üründe yalnız Görseller gibi özelliksiz bir güncelleme hiçbir değeri silmez, gider.
  Yayındaki karta yeni varyant eklerken de aynı kural geçer. Yayın kartı ve toplu yayın penceresi aynı geçmişi yayın durumundan okur
  (`PublicationStatusView.AttributeHistory`: `known`, `heldFieldIds`, `basis` READ ya da SENDS, `readAt`, `ownWebColors`;
  `blockLeftOutWhenAdding`): ekran ile sunucu aynı değerleri durdurur.
  **Web Color** (Trendyol, 30 Ara 2026): özellik listesini yazan her gönderimde (yayın, yayındaki karta varyant ekleme, Özellikler, onaysız
  ürünün tam güncellemesi) sıra şudur: kartta seçilen Web Color, rengin eşlemesi (Renk varyant seçeneği de olsa kart özelliği de), yoksa Trendyol'dan o renk için son okunan Web Color
  (`TrendyolOwnWebColors.cs` › `TrendyolOwnWebColors`). Sonuncusu panele yazılmaz, her gönderimde kartın son okumasından alınır (Trendyol'da yeni değiştirildiyse ürün yeniden çekilene ya da gece okumasına kadar eski değer gider): okuma, Renk
  alanının yanına ilanın rengini, Web Color değerini ve kategorisini de yazar (`CardAttributeReads.cs`). Yalnız kesin olan gider: bu mağazanın en çok
  7 günlük okuması, kartın gönderildiği kategoride, o renk için tek değer (aynı rengin iki içeriği ayrı değer söylüyorsa hiçbiri), değer
  kategorinin güncel listesinde, okumadan sonra (ya da en çok bir gün önce) panelden o renge başka bir değer gitmemiş. Kesin değilse:
  rengin panel değeri varsa gönderim "eşlemesi yok" diye durur; panelde o renk yoksa ve alan zorunlu değilse Web Color dışarıda kalan değer sayılır ve
  yukarıdaki kural geçer (Trendyol tutuyor olabilirse kırmızı, tutmuyorsa ya da ilk yayında gider). Yayın kartı aynı renkleri yayın
  durumundan okur (`ownWebColors`; `publication-attribute-readiness.ts` › `withoutOwnWebColors`).
  Sarı uyarı yalnız Trendyol'da hiç olmayan kartın ilk yayınındadır. Üründe değeri
  olmayan isteğe bağlı alan gönderilmez, uyarı da yazılmaz; zorunlu alan boşsa yine eksiktir. Sarı uyarı bunun dışında eşlenmemiş
  aynı adlı alan için de yazılır (değer o alana gitmez). Kontrol ile yayın aynı kuralı kullanır; iki taraf aynı vakaları çalıştırır
  (`publication-attribute-readiness.ts` › `checkFieldValues`; `PublicationValueRefusal.cs`; vakalar
  `publication-value-rule.cases.json`). Ret metni alanı ve değeri adlandırır: "'Ürün Detayı: Yıkamalı' için doğrulanmış Trendyol
  değer eşlemesi yok. …". Toplu yayın sonucunda her satır "MZ067 Kadın Roba Büzgülü… (Hepsiburada)" ve nedendir
  (`bulk-publish-run.ts` › `bulkPublishFailureDetails`).
- **Yayınla** düğmesi telefonda düzenleyicinin yayın adımında alt çubuktadır; Ürünler listesinden açılan **Platformlarda Yayınla**
  penceresinde ise pencerenin kendi altında, seçim durumunun yanında durur (`EditorPublishStep.tsx`).
- **Eksikler alan adıyla yazılır** (17 Ara 2026): her eksik alan bir çiptir (Materyal, Desi, Marka); panelin ve mağazanın birlikte
  istediği alan tek çiptir (`publish-gap-issues.ts` › `publishGapIssues`). Toplu yayın satırları da aynı adları kullanır.
  Çipe basınca (`use-publish-gap-fixes.tsx` › `usePublishGapFixes`):
  - Kategori özelliği, KDV Oranı, Desi, Garanti Süresi, Teslimat Süresi ve Marka için değeri soran küçük bir pencere açılır
    (`MissingFieldDialog.tsx`); hiçbir değer önceden seçili gelmez. **Ürün düzenleyicide** seçim açık forma yazılır, formdaki
    diğer değişiklikler kalır ve normal **Kaydet** kaydeder. Ürünler listesinden açılan **Platformlarda Yayınla** penceresinde
    değer modelin bütün renklerine kaydedilir ve kart yeniden kontrol edilir.
  - Yalnız formda doldurulan alan (ürün adı, açıklama, görseller, varyantlar, fiyat, kodlar, kategori) düzenleyicide kendi
    adımındaki alana götürür; pencereden ürünün formunu yayın penceresinin üstünde, o alanda açar (`ProductEditorWindow.tsx` ›
    `ProductEditorWindow`): **Kaydet** ürünü kaydeder, yayın penceresi altta kalır ve yeniden kontrol eder; kaydedilmemiş
    değişiklik varken kapatmak sorar. Bu pencerede yayın adımı ve Hızlı Güncelle yoktur.
  - İşletme rolü modelin tümüne yazamaz (3.8); pencerede bütün çipleri ürünün formuna gider.
  - **Eşleme çipi** (kırmızı ya da sarı) her yayın penceresinde aynı pencereyi, o alanda ve yayın penceresinin üstünde açar
    (`mapping-fix.ts` › `mappingFixOf`, `CategoryFieldsFixWindow.tsx` › `CategoryFieldsFixWindow`); sekme değişmez, seçimler kalır,
    kapanınca mağaza yeniden kontrol edilir. Toplu yayında alan birkaç kategoride eksikse önce kategorilerin listesi çıkar,
    **Sıradakini Eşle** hepsini sırayla açar (sahip, 22 Ara 2026; `BulkWarningFix.tsx` › `BulkWarningFix`).
- Yayın kartı adımları: **Hazırlık → Gönderim → Onay → Yayında**. Pazaryeri onayı 7 gün yoklanır: ilk 1 saat 15 dk, ilk 6 saat
  30 dk, ilk 48 saat 2 saat, sonra 6 saatte bir; Hepsiburada ilk yarım saat 5-8 dakikada bir (dosyası işlenirken ilk sorular 1-4 dakikada bir), sonra
  öbürleri gibi (`HepsiburadaRecheckDelay`). Süre dolarsa `PRODUCT_APPROVAL_DEADLINE_EXPIRED` ile elle kontrole düşer
  ve zile bildirim gelir (`ProductApprovalReconciliationPolicy.cs` › `PendingRecheckDelay`).
  Süre dolunca yazılan ileti mağazanın kendi adını ve aranacak anahtarı söyler (`ProductApprovalReconciliationPolicy.cs` ›
  `DeadlineExpiredMessage`): Trendyol, Pazarama ve PttAVM'de barkod, Hepsiburada, N11 ve Shopify'da stok kodu; Hepsiburada'da bakılacak yer
  Merchant Panel > Aksiyon Bekleyen Ürünler'dir. Hepsiburada için "Trendyol" adıyla, N11 ve Shopify için
  "Barkodu" diyerek kaydedilmiş eski ileti Sorunlar'da, işin listesinde ve ayrıntısında, Kuyruk ve Kota ile API Sağlık hata
  pencerelerinde ve Panel'in Entegrasyon Durumu'nda mağazanın bugünkü iletisiyle gösterilir; kayıt değiştirilmez
  (`OperationalIssueShownText.cs` › `ForMarketplace`).
- **Aynı içerikle yeniden Yayınla**: önceki başarılı gönderim hâlâ geçerliyse yeni iş açılmaz. Pazaryeri kartı sonradan reddettiyse, kart
  arada başka içerikle gönderildiyse ya da varyantı pazaryerinde bulunamıyorsa yeniden gönderilir (`PublicationResend.cs` ›
  `PublicationResend`). Shopify'da Güncelle her zaman yeni iş açar; ürün Shopify'daki içerikle aynıysa üstüne yazılmaz.
- **Onay bekleyen kart kontrolsüz kalmaz** (22 Ara 2026; `ApprovalCheckQueue.cs` › `ApprovalCheckQueue`): her gönderimin ardından kendi onay
  kontrolü gelir; aynı içerik ikinci kez gönderilse de (önceki kontrol bitmişse anahtarını bırakır, sürüyorsa o kontrol geçerlidir).
  Ayrıca zamanlayıcının beş dakikalık bakım geçişi, panelden gönderilip "Onay Bekliyor"da duran ve ne gönderimi ne kontrolü açık olan
  kartı bulur ve kontrolünü kuyruğa koyar (yalnız okuma; kart başına günde en çok bir kez). Kartın kendisi başka bir durumda olsa da
  bekleyen bedeni varsa ve gönderim işi yanıtı okuyamadan bitmişse (ölü ya da elle durdurulmuş) aynı geçiş onu da kontrole koyar. İçe
  aktarılmış kart, panelden güncellendiyse gönderim başına bir kez kontrol edilir; hiç gönderimi yoksa durumunu katalog okumaları yazar:
  Trendyol'un onaysız listesinden gelen kartın sonucunu gece ürün doğrulaması da okur (`ImportedApprovalStates.cs` › `SettleWaitingAsync`).
- **Hepsiburada görev açtıysa ya da ürünü eşleştirdiyse** varyant yine **Bekliyor** görünür; onay kontrolü işinin **Varyant Sonuçları** tablosunda
  Neden sütunu Hepsiburada'nın yazdığı durumu ve istediğini söyler (ör. "Hepsiburada'daki durumu: Görev açılmış; Görsel eksik";
  `HepsiburadaWaitingLine.cs` › `HepsiburadaWaitingLine`).
- **Trendyol'da artık olmayan onaylı ürün** (22 Ara 2026; `ApprovedListingAnswers.cs` › `ApprovedListingAnswers`): onay kontrolü daha önce onaylanmış bir
  varyantı Trendyol'un onaylı, onaysız ve arşiv listelerinin hiçbirinde bulamazsa 15 dakika sonra bir kez daha sorar; ikinci kez de yoksa bağı
  **Bulunamadı** olur, kart listede "Trendyol: Pazaryerinde Bulunamadı" (kırmızı) yazar ve bildirim kalır. Fiyat ve stok ilk "bulunamadı"
  yanıtından itibaren gitmez. Kart sıfırlanmaz ve hiçbir şey kendiliğinden yeniden açılmaz; ilan yeniden görülürse bağ iyileşir. Varyantların bir
  kısmı duruyorsa kart "Kısmen Yayında" olur. Arşivdeki ürün bulunamadı sayılmaz: "Satışa Kapalı, Arşivde" okunur. İlk kez gönderilmiş,
  hiç onaylanmamış ürün 7 gün beklenir. Panel nedeni bilemediği için hiçbir yerde "silindi" yazmaz.
- **Trendyol'da sonucu alınamayan ilk gönderim**: Trendyol gönderimin sonucunu hiç bildirmediyse ve ürün listesinde de görünmüyorsa kart ilk
  24 saat yayınlanmamış sayılmaz, kontrol sürer: Trendyol ürünü geç listeleyebilir, erken dönen kart ikinci kez gönderilirdi. 24 saat sonra
  hiçbir bedeni bulunamazsa kart yayınlanmamış sayılır (`ProductApprovalReconciliationPolicy.cs` › `ShouldResetMissingPublication`).
- **"Hepsiburada kabul etti, inceleniyor"da kalan beden** (22 Ara 2026; `ApprovalCheckQueue.cs` › `SettleByListingReadsAsync`): Hepsiburada'nın
  onay kontrolü gönderimin takip numarasını sorar. Bu kontrol sonuçsuz bittiyse ya da gönderim hiç kontrol edilmeden 7 günü geçtiyse sözü mağazanın
  ilan listesi söyler: gönderimden sonraki bir okuma bedeni kendi HB SKU'suyla listede gösterdiyse beden **Yayında** olur (satışa kapalı ilan da
  ilandır); tarama ve ardından tekil sorgu bulamadıysa bağ **Bulunamadı**, bedenin durumu bilinmiyor olur. Yalnız ilk taramada görülmeyen beden
  olduğu gibi bekler. Reddedilen ve Hepsiburada'nın "incelemede" dediği beden bu yolla değişmez. Bakım geçişi (beş dakikada bir) yalnız
  panelin kendi kaydını okur; Hepsiburada'ya istek atmaz, hiçbir şey göndermez.
- **Hepsiburada'nın sonucunda adı geçmeyen beden** (`HepsiburadaMissingLines.cs` › `AsWaiting`): Hepsiburada gönderilen bedenlerin bir
  kısmına yanıt verdiyse yanıtı gelen bedenler sonucunu alır, geri kalan beden **onay bekliyor** kalır ve yeniden sorulur. Hiç satır
  gelmezse, aynı kod iki kez ya da gönderilmemiş bir kod gelirse kartın tamamı incelemeye düşer.
- **Hepsiburada'da onayı okunamamış kendi ürünümüz** (sahip, 21 Ara 2026; `OwnCreatedListingLinks.cs` › `OwnCreatedListingLinks`): panelin
  oluşturduğu ve Hepsiburada'nın kabul ettiği (ya da yalnız "katalog sürecinde" diye yanıtladığı) bir bedenin onayı hiç okunamadıysa (kontrolü yanıtsız bitip incelemeye düşen beden dahil),
  gece ürün doğrulama taraması mağazanın listesinde tam o stok kodunu tek bir HB SKU ile görünce bağı onay okuması gibi yazar
  (HB SKU ile), bedeni Yayında yapar ve kartın her bedeni bağlandıysa takılı onay kontrolünü kapatır
  (`PRODUCT_APPROVAL_SETTLED_BY_READ`). Yalnız kesin durumda: bağlantıda o stok koduyla tek liste satırı, bağı olmayan beden, başka
  bağda olmayan HB SKU. Hiçbir şey yeniden gönderilmez; sonra fiyat ve stok olağan kurallarla gider (panel stok kaynağıdır).
- **Hepsiburada'da elle yazılan kod** (**Pazaryeri Kodları**) yalnız HB SKU'dur; fiyat ve stok gönderimi yanında satıcı stok kodunu da ister, yoksa varyantı
  atlar. Eksik satıcı stok kodunu ve stoğu kimin tuttuğunu, o ilanı listeleyen ilk okuma yazar: gece ürün doğrulama taraması, Pazaryeri Karşılaştırması, Stok ve
  Fiyat Kontrolü'nün saatlik ve gece okuması (`VariantLinkBookkeeping.cs` › `FillTypedLinkCodesAsync`; ürün içe aktarma da yazar). Yalnız boş alan dolar: yazılı kod,
  varyant ve gönderilmiş işareti değişmez; koparılmış bağa dokunulmaz. Satıcı stok kodu dönmeyen, içinde boşluk olan
  ya da iki ilanda birden görünen kod yazılmaz: Hepsiburada öyle bir satırda bütün gönderimi reddeder.
- Hepsiburada'nın ilanı panelden başka bir satıcı stok koduyla tuttuğu varyantta fiyat, stok, ürün bilgisi ve teslimat süresi o kodla gider. Kodunda boşluk
  olan ya da kodu mağazada iki varyantta duran ilan gönderime alınmaz, ötekiler gider: fiyat ve stokta Sorunlar'a yazılır, Platformlarda Güncelle'de
  atlanan varyant olarak nedeniyle görünür (`HepsiburadaListedCodes.cs` › `UnsendableAsync`, `HEPSIBURADA_LISTING_CODE_INVALID`).
- **Hepsiburada'nın renk ve bedeni, bağlı varyantınkiyle aynı mı** (`HepsiburadaListingOptionCheck.cs` › `HepsiburadaListingOptionCheck`): ilan listesi renk ve beden
  vermez, bağ satıcı stok koduna göre kurulur. Gece ürün doğrulama taramasının başında mağazanın Hepsiburada ürün listesi (özellik değerleriyle) okunur ve her bağlı
  varyantın rengi ve bedeni karşılaştırılır; tutmayanların iki yandaki adları ve sayısı da yazılır ("Buz Mavi > Açık Buz Mavisi: 3"). Yalnız sayar: sonuç bağlantının kaydında durur (`LISTING_OPTION_CHECK`), hiçbir bağı, fiyatı, stoğu değiştirmez, uyarı yazmaz.
- Toplu: Ürünler › seçim çubuğunun ya da liste başlığının **Toplu İşlemler**'i › Pazaryeri › **Yayınla** (`bulk-actions.ts` › `bulkActions`);
  **Platformlarda Yayınla** penceresi açılır (`BulkPublishDialog.tsx` › `BulkPublishDialog`). Tek seferde en çok 1000 kart; eksik pazaryeri fiyatı genel fiyattan doldurulur.
  Genel fiyatı olmayan beden başka pazaryerindeki **kendi** fiyatıyla ve o fiyatın "KDV dahil" bilgisiyle gider; hiç fiyatı olmayan
  beden başka bedenin fiyatını almaz, kart durur ve fiyat ister (`PublicationOfferPlan.cs` › `Missing`).

**Toplu yayında Eksikleri Gider** (sahip, 17 Ara 2026; `PublishGapsTab.tsx` › `PublishGapsTab`): birden çok kart seçilince açılan
pencerenin ikinci sekmesi. Eksikler ürün ürün değil **nedenine göre** ve bütün mağazalar için tek listededir; sekmedeki ve
mağaza süzgecindeki sayılar ürünü değil **kararı** sayar (`collect-gaps.ts` › `collectPublishGaps`). Mağaza kartındaki kırmızı
"N Üründe Zorunlu Eksik" sekmeyi o mağazaya süzülü açar.

- **Kategori Eşlemeleri**: panel kategorisi başına bir satır, eksiği olan mağaza başına bir sütun. Mağazanın kategori listesi
  seçici ilk açıldığında okunur; yalnız etkin, en alt düzey kategoriler yoluyla listelenir.
- **Değer Eşlemeleri**: seçili ürünlerin kullandığı, o mağaza kategorisinde karşılığı olmayan panel değerleri. Seçim, Eksik Değer
  Eşlemeleri penceresindeki gibi şablona da yazılır ve mağazanın öteki kategorilerini doldurur; bu yüzden aynı mağazanın birkaç
  kategorisinde eksik olan değer (XL) **tek satırdır**, alt satırında kategorileri yazar ve bir kez sayılır. Yalnız ortak değerler
  listelenir. Bir kategori başka bir pazaryeri değeri istiyorsa ya da eşlemesi eskimişse kendi satırında kalır (`value-rows.ts` ›
  `mergeCategories`). Hiç eşlenmemiş alan **Alanı Eşle** ile Kategori Özellikleri penceresini bu pencerenin üstünde açar.
- **Boş Ürün Bilgileri**: ürünün kendi eksiği; kaç model, kategori ve mağaza isterse istesin alan başına bir satır. Bir modelde boş,
  ötekinde mağazanın reddettiği alanda her model kendi nedenini yazar. **Doldur**,
  yayın kartının çipindeki küçük pencereyi satırın bütün modelleriyle açar (`FieldFillWindow.tsx` › `FieldFillWindow`): **Hepsine Aynı
  Değer** ya da **Modele Göre**. Kaydedince yalnız yazılan modellerin seçili kayıtları yeniden kontrol edilir; yazılamayan model
  nedeniyle satırında kalır. Yalnız formda doldurulan alan (açıklama, fiyat, kodlar) **Ürünü Aç** ile o alanda, bu pencerenin üstünde
  açılır; seçim ve yapılan eşlemeler kalır, kaydedip kapatınca o modelin kayıtları yeniden kontrol edilir. Yeni sekmede açılan iki
  yer kaldı: kategorinin alan tanımı (**Eşleştirmeleri Aç**) ve mağazanın kendi ayarı (Entegrasyonlar); ikisi de tek ürünün değil,
  bütün panelin ayarıdır. Doldur sahip ve yöneticinindir, Operasyon bütün satırlarda Ürünü Aç görür.
- **Varyant Görselleri**: model başına bir satır, **Görsel Ata** burada atar; hiç görseli olmayan ürünü **Ürünü Aç** bu pencerenin üstünde, görsel alanında açar.
- Eksikler yayın kartındaki çiplerle aynı adı taşır; mağazanın alan adı başkaysa alt satırda parantez içinde yazar.
- **Bağlantı ve Kontrol**: Shopify izni gibi mağazanın kendi sorunu, gönderimin reddedeceği öteki nedenler ve okunamayan kontroller.
  Kartın kendi yayın kaydı ya da eşleşmesi yüzünden olan ret mağazanın sorunu sayılmaz: satır model koduyla başlar, altında nedeni
  yazar, Entegrasyonlar'a göndermez. Yalnız böyle retler varsa adımın adı **Ürüne Özel Engeller**dir.
  Ürünü ya da panel kategorisi okunamayan mağaza "Hazır" değil "Okunamayan kayıt var" yazar; kayıt eksik sayılmaz, Ürün
  Bilgileri'nde ayrı sayılır ("2 eksik, 1 okunamadı"). Okunamayan Kayıtlar adımında **Yeniden Dene**, mağazanın görünümünde
  **Yeniden Kontrol Et** onu yeniden okur (`GapSide.tsx` › `storeStatus`). Yalnız marka eksikse
  adımın adı **Marka Eşleme**dir ve **Marka Eşle** penceresini bu pencerenin üstünde açar.
- Hiçbir şey ada göre eşlenmez ve önceden seçilmez; benzer değerler yalnız listenin başında durur.
- **Kaydet ve Yeniden Kontrol Et** seçimleri sırayla kaydeder (önce kategoriler); reddedilen seçim nedeniyle satırında kalır,
  ötekiler kaydedilir (`save-choices.ts` › `saveChoices`). Sonra yalnız dokunulan mağaza ve kategoriler yeniden kontrol edilir
  (`bulk-publish-recheck.ts` › `recheckTargets`). Eşlenen kategorinin özellik listesi pazaryerinden istenir: 3 saniyede bir, en
  çok 90 saniye beklenir (`publication-readiness-wait.ts` › `READINESS_WAIT_LIMIT_MS`) ve yeni değer eksikleri kendiliğinden eklenir;
  o sırada mağaza "Kontrol ediliyor" yazar.
- Eşleme kaydı pazaryerine ürün, fiyat ya da stok **göndermez**; yalnız o kategorinin alan ve değer listelerini okuyan iş açılır
  (`ReferenceDataService.cs` › `UpsertMappingAsync`; `ConnectionReferencePlan.cs` › `QueueForSavedCategoryMappingAsync`).
- Eşlemeyi hesap sahibi, yönetici ve Operasyon kaydeder; öteki roller eksikleri seçicisiz görür (`elevated-role.ts` › `canSaveMappings`).
- Kaydedilmemiş seçimler sekme değişince ve Doldur penceresi açılıp kaydedilince durur; pencere kapanırken sorulur.

**Hızlı Güncelle ve Platformlarda Güncelle:**

- **Boş zorunlu özellik** yalnız onu isteyen gönderimi durdurur (`RequiredAttributeGaps.cs` › `RequiredAttributeGaps`). Mağazanın özellik
  varsayılanı ya da ürün alanı kaynağı boşluğu dolduruyorsa eksik sayılmaz.
  - Fiyat ve stok her pazaryerine gider.
  - Trendyol'da onaylı ürünün adı, açıklaması, görselleri, desisi, KDV'si ve teslimatı gider; Kategori Özellikleri gitmez. Onaysız üründe
    hiçbir ürün bilgisi gitmez, çünkü kartın tamamı tek istektir.
  - N11'de açıklama, KDV ve teslimat gider; Kategori Özellikleri gitmez.
  - Hepsiburada'da ürün düzenleme ekranından gönderilen Ürün Adı, Açıklama, Görseller (tek tek ya da birlikte) ve Teslimat Süresi
    gider. Yanlarında başka bir ürün bilgisi seçilirse ürün bilgileri tek pakettir ve gitmez. Ürünler listesinden gönderimde (tek ürün
    seçilse de) Ürün Adı ve Açıklama yine paketle gider, boş özellikte durur ve nedenini söyler; Görseller tek başına gider.
  - Pazarama'nın KDV'si, Shopify ve PttAVM gönderimleri zorunlu özellik aramaz.
  - Seçimde ikisi birden varsa gidebilen gider, kalan bölüm nedeni ve alan adıyla bildirimde ve gönderim özetinde yazar; gidecek bir şey
    kalmıyorsa o mağazanın işi açılmaz, öteki mağazalar etkilenmez. Sorunlar'a kayıt düşmez. Seçimdeki Teslimat Süresi de kartta
    boşsa ret iki nedeni birlikte söyler; tek renkli üründe fiyat ve stok yine gider.
- **Hızlı Güncelle**: pencere açmadan, ayar okundaki **Platformlarda Güncelle** penceresinde en son **Kaydet**lenen alan ve
  mağaza seçimini gönderir. Ayar yoksa yalnız **Fiyat + Stok** gider. **Seçim hesap başına sunucuda saklanır**
  (`GET/PUT /settings/platform-update`; doğrulanır, İşletme de kaydedebilir); her cihaz aynı seçimi gönderir. Tarayıcıda
  kalmış eski yerel seçim bir kez sunucuya taşınır (`use-platform-update-choice.ts` › `usePlatformUpdateChoice`; `PlatformUpdateChoiceSchema.cs` › `PlatformUpdateChoiceSchema`).
- Aynı kartın aynı mağazaya giden yayını, güncellemesi ya da arşiv işi sürerken **yeni güncelleme alınmaz** (yayındaki kural): "Ürün için
  devam eden bir yayın, güncelleme ya da onay kontrolü var" der, süren iş yarıda kesilmez ve sonucu okunur. Aynı içerikteki istek süren işi
  gösterir (`CatalogPublicationService.cs` › `HasRunningProductWriteAsync`).
- Yeni güncelleme, gönderdiği bedenlerin önceki ret kaydını siler; sonucu yalnız kendi cevabı belirler (Shopify ve PttAVM'de böyle bir ret kaydı tutulmaz)
  (`CatalogPublicationService.cs` › `EnqueueProductUpdateCoreAsync`).
- Pencere alanları: Ürün Bilgileri (Ürün Adı, Açıklama, Görseller, Kategori Özellikleri, Garanti Süresi), Kargo ve Teslimat
  (Desi, Teslimat Süresi), Satış Bilgileri (Fiyat, Stok, KDV Oranı). **Kaydet** seçimi saklar, **Gönder** saklar ve gönderir.
  Gönder'e basmadan önce pencere kapalı **Dış Yazma Ana Anahtarı**'nı ya da PttAVM'nin kapalı **Manuel Dış Yazmalar**
  iznini uyarı olarak gösterir (Kaydet yine seçimi saklar); elle başlatılan fiyat/stok gönderiminin otomatik yazma kapalıyken
  de gittiğini pencere, Hızlı Güncelle ipucu ve yayın adımı söyler. Shopify'da seçilen alanlar gönderimi daraltmaz, kartın
  tamamı gider ve pencere bunu yazar.
- İkisi de önce formu kaydeder, sonra her renk kartı için ürün bilgisi işi ve fiyat/stok işi açar. Pazaryerinde olmayan renk
  gönderilmez: "…renk bu mağazada yok…; önce Yayınla ile gönderilmeleri gerekir."
- Toplu: Ürünler › **Ürün Bilgilerini Güncelle** (seçim çubuğu, satır menüsü ve liste başlığının filtre kapsamı;
  `BulkPlatformUpdateDialog.tsx` › `BulkPlatformUpdateDialog`): kaydetmez, teklif yazmaz; yalnız mağazada yayında/eşleşmiş ürünleri
  gönderir; taslak ve zorunlu eksikli ürünler tutulur. Kartlar tek tek okunmaz (19 Ara 2026): hazırlık 500'er kartlık isteklerle
  denetlenir (`POST /products/update-readiness`, `ProductUpdatePreviewService.cs` › `ReadinessAsync`; zorunlu alan kuralı sunucunun,
  `ProductRequiredFields.cs` › `ProductRequiredFields`), işler 50'şer işlik isteklerle kuyruğa alınır (`POST /products/bulk-update-jobs`,
  `ProductBulkUpdateEndpoints.cs` › `ProductBulkUpdateEndpoints`). Her iş tek istekteki gibi çalışır: aynı yazma anahtarları, aynı
  içerik denetimleri ve Trendyol özellik kuralı, aynı tekrar engeli; birinin reddi ötekileri durdurmaz. **Görsel şartı** (sahip, 19 Ara 2026; düzenleyicinin kuralı):
  seçim görselleri bir mağazaya götürüyorsa (Görseller, Hepsiburada paketi, onay bekleyen Trendyol kartına herhangi bir ürün
  bilgisi), rengine ait görseli olmayan varyantı bulunan kart o mağazaya gönderilmez, ne ürün bilgisi ne fiyat-stok işi; diğer
  mağazalara gider. Penceredeki listede "Görseli eşlenmemiş: N varyant" diye en üstte durur. Denetim için her model bir kez okunur
  (`use-bulk-update-checks.ts` › `useBulkUpdateChecks`; okunamayan kartlar pencerede **Yeniden Dene** ile yeniden okunur; kural `variant-pictures.ts` › `savedVariantsWithoutPicture`). Filtre
  kapsamında Gönder önce sayıyla sorar ("Filtredeki 223 modelin seçili bilgileri 6 mağazaya gönderilecek.", görseli eşlenmemiş
  ürünler model koduyla ve tutulanlar ayrı satırda; `bulk-platform-update.ts` › `bulkUpdateConfirmation`); sonuç bildirimi görsel
  yüzünden gönderilmeyenleri de yazar.
- **Otomatik fiyat/stok kapalıyken de** bu düğmeler fiyat ve stoğu gönderir; yalnız Dış Yazma Ana Anahtarı'na bakarlar
  (`PriceStockSendPolicies.cs` › `PanelPriceStockSendPolicy`; `InventoryService.cs` › `PanelPriceStockSendPolicy`).
  Hepsiburada test (SIT) bağlantısındaki fiyat-stok yüklemesi de bu kapıdan geçer: iki anahtar kapalıyken reddedilir
  (`InventoryService.cs` › `EnqueueHepsiburadaStagePriceInventoryAsync`; `PriceStockService.SyncPriceInventory.cs` › `CheckSubmitGates`).

| Platform | Gönderilebilen | Not |
|---|---|---|
| Trendyol | Ad, Açıklama, Görseller, Kategori Özellikleri, Desi, KDV, Teslimat; Fiyat, Stok | Garanti gitmez; onaysız üründe tüm kart gider |
| Hepsiburada | ürün düzenleme ekranından yalnız Ad, Açıklama, Görseller seçilirse yalnız seçilenler; başka seçimde tek paket: Ad, Açıklama, Görseller, Özellikler, Garanti, Desi, KDV; Teslimat ayrı; fiyat yalnız satış | panelde boş olan garanti ve desi gönderilmez, Hepsiburada'daki değer kalır (`HepsiburadaProductUpdateComposer.cs` › `UpdateItem`); Ürünler listesinden yalnız Görseller tek başına gider (`HepsiburadaNarrowContent.cs` › `HepsiburadaNarrowContent`); hbSku bağı olmayan varyant (Hepsiburada'da henüz yok) gönderilmez, adıyla bildirilir (`HEPSIBURADA_VARIANT_NOT_LISTED`); rengin hiçbir varyantı bağlı değilse `HEPSIBURADA_HB_SKU_REQUIRED` |
| Shopify | seçim ne olursa olsun tüm model kartı tek istekte | ayrı fiyat/stok işi yok; kuyrukta bekleyen yayın, gönderildiği andaki panel fiyatı ve stoğuyla gider (`ShopifyFreshOffer.cs` › `Apply`) |
| Pazarama | yalnız KDV + Fiyat/Stok | içerik güncellenmez |
| N11 | Açıklama, Kategori Özellikleri, KDV, Teslimat; Fiyat + Stok | ad, görsel, marka, kategori, barkod, desi API ile değişmez |
| PttAVM | Ad, Açıklama, Görseller, Garanti, Desi, Teslimat, KDV; Fiyat + Stok | özellik gitmez; **Manuel Dış Yazmalar** izni gerekir |

(`platform-update-fields.ts` › `profiles`; `MarketplaceProductContracts.cs` › `SupportedBy`)

## 3.14 Ürün Hareketleri (ürün etkinlik logu)

_Son doğrulama: 9 Aralık 2026._

Yer: İşlem Takibi › Loglar › **Ürün Hareketleri** (diğer sekme **Pazaryeri Gönderimleri**) (`OperationLogs.tsx` › `OperationLogs`).

- Kolonlar: Zaman, Ürün, Değişiklik, Kaynak, Platform, Kullanıcı. İlk sayfa 30 sn'de bir yenilenir.
- Tür: **Stok, Fiyat, Durum, İade, Ürün Bilgisi**. Hareket Türü: Satış, Sipariş İptali / Değişikliği, Stok Yetersiz, Stok Düzenleme,
  Açılış Stoğu, Pazaryeri Stoğu, İade Stoğa Eklendi, İade Stoğa Eklenmedi, Mağaza Fiyatı, Panel Fiyatı, Satış Durumu.
  "İlk Fiyatları Göster" varsayılan kapalı (`product-activity.ts` › `emptyActivityFilters`).
- Kaynak: Sipariş, İade, Elle, Ürün Düzenleme, Toplu Düzenleme, Fiyat Düzenleme, Excel, Pazaryerinden Çekim, Toplu Yayın,
  İçe Aktarım, Hızlı Güncelle, Platformlarda Güncelle (iki son kaynak mağaza fiyatını kendi
  adıyla yazar; 12 Kas 2026'dan önceki satırlar ikisini ayıramaz ve Platformlarda Güncelle sayılır).
- Arama (stok kodu, barkod, model kodu, ürün adı) eşleşen bütün varyantları tarar
  (`ProductActivityService.cs` › `search_variants`).
- Veri ayrı bir tablodan değil; stok defteri, iade stok kararları, kanal fiyat geçmişi ve durum/panel fiyatı değişiklikleri
  (4 Kas 2026'dan itibaren) birleştirilir (`ProductActivityService.cs` › `ProductActivityService`).
- Kayıtlar ürün silinince, bağlantı verisi silinince ya da panel sıfırlamasında gider. Ayrıca Worker'ın saklama turu ürün
  bilgisi kayıtlarını (`catalog.product_change_entries`) ve mağaza fiyat geçmişini (`inventory.channel_price_history`, her
  teklifin son 50 sürümü kalır) varsayılan olarak **730 günden** eski olunca siler (`HistoryRetentionPolicy.cs` › `ProductChangeEntries`; `JobRetentionService.cs` › `KeptPriceVersions`; `docs/SAKLAMA-SURELERI.md`).
- **Ürün Bilgisi** (beşinci tür): maliyet, desi, ürün adı, barkod, model kodu, stok kodu, KDV (oran ve KDV dahil mi birlikte),
  marka, kategori, garanti, teslimat süresi ve açıklama değişiklikleri eski → yeni metniyle görünür. Düzenleyici, Toplu Değer
  Ata, Toplu KDV Ata ve Excel içe aktarma 12 Kas 2026'dan itibaren kaydeder; Excel'de bir satırın değeri model üzerinden başka
  renk ve bedenlere de ulaştıysa o kartlar da modelden uygulandığı işaretlenerek kaydedilir; Hareket Türü süzgeci alan başına bir giriş sunar
  (`ProductFieldChangeRecorder.cs` › `ProductFieldChangeRecorder`; `product-activity.ts` › `activityFieldMovements`). Açıklama metninin ilk 120 karakteri tutulur.
- Üstteki beş tür anahtarı (Stok, Fiyat, Durum, İade, Ürün Bilgisi) özet çubuğudur (uygun olup olmadığı sahip kararı bekliyor, 9.1; `product-activity.ts` › `activityKinds`).
