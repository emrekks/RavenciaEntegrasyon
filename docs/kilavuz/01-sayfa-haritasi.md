[İşleyiş Kılavuzu](../ISLEYIS-KILAVUZU.md) › Bölüm 1

# 1. Sayfa Haritası ve Panelin Kabuğu

## 1.1 Menü ve sayfalar

_Son doğrulama: 9 Aralık 2026._

**Sol menü** sırasıyla: Genel Bakış, Ürünler, Siparişler, İadeler, Faturalar, Ürün Soruları, Raporlar, Promosyon,
Entegrasyonlar, Eşleştirmeler, İşlem Takibi. Altta **Sistem Ayarları** ve **Oturumu Kapat** var (menü tanımı `App.tsx` › `menuGroups`, ayarlar girdisi `App.tsx` › `settingsEntry`, çıkış `App.tsx` › `logout`).

| Sayfa (adres) | Ne işe yarar | Ayrıntı |
|---|---|---|
| **Genel Bakış** (`/dashboard`) | Günlük operasyon merkezi: Bekleyen Siparişler, Geciken Siparişler, Bekleyen İadeler, Faturalar (Bekleyen / Yaklaşan), İptal (bugün), Yeniden Gönderim kartları (`DashboardPage.tsx` › `opsRead`); dönem ve mağaza seçimiyle satış özeti; **Raporu İndir** (CSV). Her kart ilgili listeyi filtreli açar. | 5.2 |
| **Ürünler** (`/products`) | Ana katalog. Sekmeler: Tüm Ürünler, Satışa Açık, Taslak, Satışa Kapalı. Yeni Ürün (`/products/new`) ve ürün düzenleyici (`/products/:id`, beden tablosu yapay zekâsı burada) buradan açılır. | 3 |
| **Siparişler** (`/orders`) | Bütün pazaryerlerinin siparişleri; durum sekmeleri, kargo/fatura/alıcı tipi filtreleri, İşleme Al, Paket Oluştur, etiket, fatura menüsü. | 4.2 |
| **İadeler** (`/returns`, detay `/returns/:id`) | İade talepleri; onay/ret, toplu karar, stoğa geri alma (Satılabilir — Stoğa Ekle, Karantina, Hasarlı, Teslim Alınmadı). | 4.3 |
| **Faturalar** (`/invoices`, detay `/invoices/:id`) | Fatura çalışma alanı. Sekmeler: Tümü, Fatura Bekleyen, Faturalandırılmışlar, Süresi Yaklaşanlar, İncelenecekler, İptaller, İadeler (`invoicing/pages.tsx` › `InvoicesPage`). Fatura kesmek sahip/yönetici onayı ister. | 4.4 |
| **Ürün Soruları** (`/questions`) | Pazaryeri müşteri soruları; Cevap Bekleyenler, Cevaplananlar, Süresi Dolanlar, Diğer Durumlar, Tümü; Hazır Cevaplar. | 4.6 |
| **Raporlar** (`/reports`) | Dönem raporları. Sekmeler: Genel Bakış, Kârlılık, Hakediş, Sipariş Kârlılığı, Ürünler, Stok, Operasyon, Müşteriler, Coğrafya (`ReportsPage.tsx`). Açılış dönemi Son 30 Gün. | 5.3 |
| **Promosyon** (`/promotions`) | Trendyol promosyon kârlılığı: Ürün Komisyon Tarifesi, Plus Komisyon Tarifesi, Avantajlı Ürün Etiketi, Flash Ürünler. Pazaryerine hiçbir şey göndermez. | 5.4 |
| **Entegrasyonlar** (`/integrations`, `/integrations/:id`) | Pazaryeri ve E-Faturam bağlantıları; bağlantı menüsü, akışlar, dış yazma anahtarları, Verileri Sıfırla. | 2 |
| **Eşleştirmeler** (`/mappings/categories`) | İki sekme: **Kategori Eşleme** ve **Marka Eşleme** (`mapping-shared.tsx` › `MappingViewTabs`). Panel kategori, seçenek, özellik ve markalarının pazaryeri karşılıkları. Markalar `?view=brands`. | 3.10 |
| **İşlem Takibi** (`/jobs`) | Arka plan işleri. Ana sekmeler: **İşler**, **Loglar** (Ürün Hareketleri, Pazaryeri Gönderimleri), **Sorunlar**, **API Sağlık**, **Pazaryeri Karşılaştırması** (yalnız yetkili roller) ve **Bildirimler** (`operations/pages.tsx` › `JobsPage`). | 6.10 |
| **Sistem Ayarları** (`/settings`) | Güvenlik ve Oturumlar, Kullanıcılar, Paketim (kurulumun kendi çalışma alanında yok), Veri, Yapay Zekâ (yalnız onda), Kargo Ayarları, Görünüm. | 7 |

Kurulumun yöneticisinin menüsünde Sistem Ayarları'nın üstünde **Admin Paneli** (`/admin`) de vardır: kendi menüsü, zili ve rengiyle Firmalar, Paketler (`/admin/paketler`), Sunucu (`/admin/sunucu`) ve
Bildirimler (`/admin/bildirimler`; `app/admin-panel.ts`, `features/platform/PlatformPage.tsx`; bölüm 7.5). Sunucu sayfasının sekmeleri **Durum**, **Kuyruk ve Kota**, **Yedek** ve **Alarm E-postası**'dır. Başkasının menüsünde görünmez (`App.tsx` › `systemEntries`).

Menüde olmayan detay sayfaları: Gönderi Ayrıntıları (`/shipments/:id`), Fatura detayı (`/invoices/:id`), Okunamayan Siparişler (`/orders/unreadable`), Okunamayan İadeler (`/returns/unreadable`);
**Google ile Bağlan**'ın dönüş adresi `/settings/google-drive-callback` sonucu Sistem Ayarları'nda gösterir (`GoogleDriveCallbackPage.tsx` › `GoogleDriveCallbackPage`). iOS uygulamasında Google izin sayfası açılamadığından bu düğmenin yerinde "Bu adım bilgisayardaki tarayıcıdan yapılır." yazar. Ayrı Kategoriler/Markalar/Özellikler sayfası yoktur; hepsi Eşleştirmeler'dedir.

**Eski adresler** yönlendirilir (`App.tsx` › `ShellPages`): `/settings/security` → `?tab=auth`, `/settings/appearance` →
`?tab=read`, `/catalog/categories`, `/catalog/attributes`, `/mappings/attributes` ve `/mappings/product-matches` → Eşleştirmeler, `/catalog/brands` → Marka Eşleme,
`/shipments` → Siparişler (Kargoda), `/orders/:id` → Siparişler, bilinmeyen her adres → Genel Bakış.

## 1.2 Menü rozetleri

_Son doğrulama: 9 Aralık 2026._

- **Siparişler**: bekleyen sipariş sayısı. Genel Bakış'taki "Bekleyen Siparişler" kartıyla aynı sorgu (`order-navigation-count.ts` › `pendingOrdersQuery`).
- **İadeler**: bekleyen iade sayısı (yalnız **Aksiyon Bekliyor** talepler, 4.3).
- **Faturalar**: süresi yaklaşan fatura sayısı; 0'dan büyükse rozet uyarı rengine döner.
- **Ürün Soruları**: cevap bekleyen soru sayısı.
- **İşlem Takibi**: görülmemiş açık sorun sayısı (uyarı rengindedir).
- 999'dan büyük sayı "999" görünür. Rozetler sekme ekrandayken belirli aralıklarla yenilenir; bu yenilemeler kullanıcı hareketi
  sayılmaz, açık kalan sekme oturumun boşta kalma süresini uzatmaz (`App.tsx` › `hubPoll`, `menu-badge-refresh.ts` › `menuBadgeRefetchInterval`).
- Panel sekmesi ekranda değilken (başka sekme, küçültülmüş pencere) liste ve sayıların aralıklı okumaları durur, değişiklik duyuruları da onları
  okutmaz; duyurulan her şey sekmeye dönüldüğü anda okunur (`useOperationsRealtime.ts` › `useOperationsRealtime`). Şu okumalar gizli sekmede de sürer:
  - Canlı bağlantı kopup geri gelirse duyuruyla yenilenen açık liste ve sayılar bir kez okunur (`realtime-catch-up.ts` › `installRealtimeCatchUp`).
  - Başlatılan bir işin sonucunu izleyen okumalar sürer; örneğin gönderim sonucu (`job-outcome.ts` › `followJobOutcomes`), Stok ve Fiyatı
    Yeniden Gönder penceresi (`StockResendDialog.tsx`), toplu fatura (`invoice-bulk-outcome.ts` › `followPendingInvoices`), toplu sıfırlama
    (`marketplace-bulk-reset.ts` › `runMarketplaceResets`), ürün düzenleyicide yayın (`PublishPlatformCard.tsx` › `refetchIntervalInBackground`),
    eşlemede değer listesinin çekilmesi (`ValueMappingEditors.tsx` › `syncJob`), Ürünler'de içe aktarma (`ProductsPage.tsx` ›
    `productSyncJobsQuery`; penceresi açıkken ve iş sürerken ürün listesi ile özeti de yenilenir).

## 1.3 Üst çubuk, arama, tema

_Son doğrulama: 28 Aralık 2026._

- **Çalışma alanının adı**: üst çubuktaki sayfa yolu, içinde bulunulan çalışma alanının (firmanın) adıyla başlar; ad yoksa
  "Operasyon Merkezi" yazar. Telefonda ad, tam ekran menüdeki kişi kartındadır (`App.tsx`, `BottomDock.tsx`; `GET /auth/me` › `workspaceName`).
- **Menüyü sabitle / daralt**: üstteki iğne düğmesi; tercih yalnız bu tarayıcıda tutulur (`App.tsx` › `toggleSidebarPinned`). Daralmış
  menü fare üstüne gelince geçici açılır, sayfa kaymaz.
- **Tablet (≤768 px)**: sol menü gizlenir, üst çubukta **Ana menüyü aç** düğmesi çıkar, menü çekmece olarak açılır.
  **Telefon (≤760 px)**: çekmece ve düğme yerine alttaki çubuk (dock) ile tam ekran menü gelir. Telefonda aşağı kaydırınca
  üst çubuk gizlenir, yukarı kaydırınca gelir (64 px'ten sonra, tek yönde 12 px eşikle; `App.tsx` › `topbarHidden`).
  Telefonda klavye açılınca yazılan alanın penceresi klavyenin üst kenarına çıkar, kapanınca yerine döner (`shared/keyboard-room.ts`).
  Tablo başlığındaki süzgeçler telefonda **Filtre** penceresinde birer alandır; Siparişler ve Ürünler'de Platform da oradadır.
- **Sayfa değişince** sayfa en üstten açılır (sahip kararı, 12 Kas). Aynı sayfada filtre ya da sekme değişince kaydırma
  korunur (`page-scroll.ts` › `shouldResetScroll`). Açık açılır menüler sayfa değişince kapanır (`App.tsx` › `closeAllDismissables`).
- **Ekran indirilemezse**: bir ekranın ya da pencerenin kodu inmezse panel 0,5 ve 1,5 saniye sonra yeniden dener. Sunucu artık başka
  bir sürüm çalıştırıyorsa sayfa bir kez kendiliğinden yenilenir (30 saniyede en çok bir kez); yalnız internet kesildiyse sayfa
  yenilenmez, o yerde **Tekrar Dene** kutusu çıkar (`lazy-page.ts` › `reloadIfBuildReplaced`). Bildirimler ve Çalışanlar penceresi inmezse
  hata yalnız o pencerede görünür, panel çalışmayı sürdürür. Sürüm Notları penceresi inmezse sayfa hiç yenilenmez, bildirim "Sürüm Notları
  Açılamadı" der (`lazy-page.ts` › `loadWithoutReload`).
- **Hızlı Arama** (Ctrl+K / ⌘K ya da büyüteç): yalnız **sayfaya gitme** listesidir. Listede Genel Bakış, Ürünler,
  Siparişler, İadeler, Faturalar, Ürün Soruları, Raporlar, Promosyon, Entegrasyonlar, Eşleştirmeler, İşlem Takibi, Sistem
  Ayarları var, yani menünün bütün sayfaları (`App.tsx` › `quickSearchItems`). Sipariş, ürün ya da müşteri **aramaz**. Bir pencere
  açıkken Ctrl+K çalışmaz.
- **Liste aramaları** (sayfalardaki arama kutuları; 9 Ara 2026): her yerde aynı kural işler, Türkçe büyük/küçük harf ve aksan ayrımı
  yoktur (I/ı, İ/i, Ç/ç…; şapkalı harfler düz harfe, noktalı birleşik i düz i'ye iner) ve arama terimi 120 karaktere kesilir; sipariş ve
  iadelerde müşteri adı, sipariş kaydındaki saklanmış müşteri adına bakar. Harfi olmayan bir terim (telefon ya da kimlik numarası
  parçası) müşteri kaydında aranmaz, yalnız sipariş numarasında aranır. Salt Okunur rol alıcı adı, telefon ve e-postayla arayamaz (7.5)
  (`TurkishSearchText.cs` › `TurkishSearchText`).
- **Koyu Tema / Açık Tema** düğmesi: tercih yalnız bu tarayıcıda (`ravencia.visualTheme`), varsayılan koyu
  (`visual-theme.ts` › `readVisualThemePreference`). Giriş ekranı da bu tercihi okur.
- **Sayı alanları**: odaktaki sayı alanının üstünde fare tekerleği çevrilince alan odaktan çıkar; değer yanlışlıkla
  değişmez (`number-wheel.ts` › `blurNumberInputOnWheel`).
- **Zil** (bildirim geçmişi): 7.4. Kurulumun yöneticisinde solunda, Admin Paneli'nde acil bildirim varken kırmızı bir kalkan durur (7.5).
- **Sürüm Notları** (Admin Paneli'nin üst çubuğunda zilin yanındaki bülten simgesi; `ReleaseNotesButton.tsx` › `ReleaseNotesButton`): panelin bütün sürümlerini gösteren pencereyi açar. Yalnız kurulumun
  yöneticisinindir: kendi panelinde ve başka bir firmada simge çıkmaz, notları sunucu da başkasına vermez (sahip kararı, 30 Ara 2026; `ReleaseNotesEndpoints.cs` › `MapReleaseNotesEndpoints`). Bir sürüm,
  aynı günün notlarıdır. Simgedeki sayı henüz açılmamış sürümlerdir; pencereyi hiç açmamış kişide yalnız en yeni sürüm sayılır. Görüldü bilgisi kişiye
  özeldir ve yalnız bu tarayıcıda durur, oturum kapanınca silinmez (`release-notes-seen.ts` › `unseenReleases`).
  - Solda sürümler (tarih, değişiklik sayısı; görülmeyende nokta, bu sayfanın çalıştırdığı sürümde **Yüklü Sürüm**), sağda seçilen sürümün değişiklikleri
    kategoriye göre ince satırlar: tür (Yeni, İyileştirme, Düzeltme), başlık ve yer kaldıkça kısa özet; satırın sağında notun panele eklendiği saat (İstanbul saati, yalnız saat: `15:26`; gün üzerine gelince yazar; `release-note-times.sh`; bilinmiyorsa boş). Satıra basınca ayrıntılı anlatım altında açılır, yeniden
    basınca kapanır; birkaç satır birlikte açık kalabilir. Satıra sığmayan başlık "…" ile kesilir, tamamı açılan kısmın başında yazar (`ReleaseNotesWindow.tsx` › `ReleaseNotesWindow`).
  - Üstte tek satırda arama, **Kategori** ve **Tür** listeleri (yanlarında kaç değişiklik olduğu) durur; üçü de bütün sürümlere bakar,
    listede yalnız sonucu olan sürümler kalır. Aramanın getirdiği sürüm, üstüne tıklanmadıkça görüldü sayılmaz.
    Aranan söz başlıkta değil ayrıntıdaysa satır açık gelir; arama silinince satırlar eski hâline döner.
    **Tümünü Görüldü Yap** birden çok görülmemiş sürüm varken çıkar.
  - Telefonda pencere boydan boya bir sayfadır; sürüm de açılır listeden seçilir ve satırlarda yalnız tür ile başlık görünür.
- **Çalışanlar** (kendi panelin üst çubuğunda): yalnız süren işleri listeler; sonuç zile düşer (6.10).
- **Yeni Sürüm Hazır** kartı (`NewBuildNotice.tsx` › `NewBuildNotice`): sunucu bu sekmeden daha yeni bir sürüm çalıştırınca ekranın alt ortasında (telefonda menü çubuğunun üstünde) tek satırlık ince bir şerit olarak çıkar. Yalnız **Yenile** düğmesi vardır: sayfayı yeniler, kaydedilmemiş iş varsa önce sorar. Şerit sayfa yenilenene kadar durur, sayfayı kendiliğinden yenilemez; bir pencere ya da telefonun menüsü açıkken ve ekranın altında sayfanın kendi düğmeleri dururken (kaydetme, toplu seçim, soru cevaplama) görünmez, onlar kapanınca geri gelir. Her firmada çıkar ve sürümün ne getirdiğini yazmaz; o, yalnız sahibin gördüğü Sürüm Notları penceresindedir.

## 1.4 Oturum ve giriş

_Son doğrulama: 9 Aralık 2026._

- Giriş, ilk parola değişikliği ve iki adımlı doğrulama ekranları `AuthScreens.tsx` içindedir ve ayrı bir parça olarak yalnız giriş
  gerektiğinde yüklenir; tarayıcıda oturum izi yoksa indirme sayfa açılırken oturum sorgusuyla birlikte başlar (`App.tsx` ›
  `loadAuthScreens`). Oturumu olan tarayıcı bu kodu hiç indirmez (21 Aralık 2026).
- **Beni Hatırla (30 gün)** varsayılan açıktır; bu cihazda kapatıldıysa sonraki girişte kapalı gelir, iOS uygulamasında ise hep açık gelir (`AuthScreens.tsx` › `rememberMe`). Sunucu kuralları (`SessionLifetime.cs` › `SessionLifetime`):
  - **Hatırlanan oturum**: en çok 30 gün; 7 gün hiç kullanılmazsa kapanır; tarayıcı kapanınca da sürer.
  - **Hatırlanmayan oturum**: 30 dakika boşta kalınca, 12 saat dolunca ya da tarayıcı kapanınca biter.
  - **İkinci adımı tamamlanmamış oturum** (iki adımlı doğrulama ya da zorunlu parola değişikliği bekleyen): her zaman 30
    dakikalık kısa süre.
- iOS uygulamasında girişte telefonun **Parolalar**'ında panel için kayıtlı hesap klavyenin üstünde önerilir ve Face ID ile doldurulur. Girişten
  sonra iOS parolayı kaydetmeyi kendi penceresinde sorar (iOS 26.2 ve sonrası, hesap başına en çok 30 günde bir; panelde değiştirilen parolada
  her seferinde, başka cihazda değiştirilende ilk girişte). Parolayı uygulama değil iOS saklar (`save-password.ts` › `offerPasswordToPhone`, `Caddyfile.production` › `apple-app-site-association`).
- **Parolamı Unuttum** parola sıfırlamaz; yalnız "sistem yöneticinizle iletişime geçin" yazar (`AuthScreens.tsx` › `Login`). Admin Paneli'nde
  iletişim bilgisi yazılmışsa sonuna onu ekler (7.5, `SignInError.tsx`). Parolayı
  Sahip ya da Yönetici **Ayarlar › Kullanıcılar**'dan sıfırlar (7.5); kullanıcı yeni tek kullanımlık parola alır.
- **Yeni parola** 15–64 karakter; büyük ve küçük harf, rakam ve simge içermeli (`AuthScreens.tsx` › `ChangePassword`).
- Oturum açıkken sunucu "oturum yok" (401) derse çalışma alanı açık kalır ve üstünde **Oturum Doldu** penceresi çıkar
  (`SessionExpiredDialog.tsx` › `SessionExpiredDialog`); yarım doldurulmuş formlar bellekte kalır. Aynı kişi aynı çalışma
  alanına orada yeniden girince devam eder; başarısız olan yazma kendiliğinden yeniden gönderilmez. Başka bir hesapla
  girilirse sayfa baştan yüklenir. İkinci adımda telefon yoksa **Kurtarma Kodu Gir** ile kurtarma kodu da geçer.
- Aynı tarayıcının sekmeleri tek oturumu paylaşır. Panelin her isteği ekrandaki firmayı ve kişiyi söyler (`client.ts` › `screenAccountHeader`);
  başka sekmede başka bir hesapla ya da firmayla giriş yapıldıysa sunucu eski sekmenin isteğini okumadan ve yazmadan reddeder (`ScreenAccount.cs` › `Matches`)
  ve o sekmede **Başka Hesap Açıldı** penceresi çıkar: yeniden giriş yapan kaldığı yerden sürer, **Açık Hesaba Geç** sayfayı açık hesapla yeniler.
- Yönetici Admin Paneli'nden bir firmanın paneline girdiyse (7.5, **Paneline Gir**) her ekranın üstünde turuncu şerit durur (`SupportStrip.tsx`): firmanın adı, kalan süre ve **Kendi Panelime Dön**. Panel ayarları değiştirilebilir, mağazanın işleri salt okunurdur: öteki işlem düğmeleri kilitlidir. Süre dolunca firmanın sayfası kapanır ve Admin Paneli baştan yüklenir. Kendi panelinin açık kalan öteki sekmeleri o sırada **Firma Paneli Açık** diye bekler (`SessionElsewhere.tsx`), dönünce kaldıkları yerden sürer.
- **Oturumu Kapat** sunucuya ulaşamazsa sayfa yine baştan yüklenir; oturum hâlâ açıksa **Çıkış Yapılamadı** bildirimi çıkar
  (`sign-out.ts` › `takeSignOutFailure`).
- Yanıt gelmezse bekleme sınırlıdır: okuma ve yazma 90 saniye, dosya indirme 5 dakika, kayıttan önceki güvenlik anahtarı 30 saniye
  (`client.ts` › `requestDeadline`, `fileTimeoutMs`, `csrfTimeoutMs`); sonra hata yazılır ve düğme yeniden basılır.
- Tarayıcıda tutulan bildirim geçmişi ve hatırlanan sayılar **hesap ve kullanıcı başına** ayrı tutulur (`storage-scope.ts` › `scopedStorageKey`); çıkışta silinir, oturumu kendiliğinden dolan kişininki de sıradaki kişi girince silinir.
- İki adımlı doğrulama, oturum listesi, giriş hız sınırları: 7.1.
- Başka bir çalışma alanından gelen davet girişten sonra sorulur (7.5).

## 1.5 Pencereler

_Son doğrulama: 9 Aralık 2026._

- Panel pencerelerinin çoğu tek ortak bileşenle açılır: `RrModal` (`rr-modal.tsx` › `RrModal`, `rr-components.tsx` de dışa verir; görsel önizleme için
  `RrImagePreview`). Başlık, boyut (sm/md/lg/xl/img), Escape ile kapanma, odak, sayfa kaydırma kilidi ve onay penceresi rolü
  (`alertdialog`) hepsinde aynıdır. 9 Aralık 2026'da 46 dosyada 79 `RrModal` kullanımı var (kullanıcı yönetimi, Fiyat Hesapla,
  Hesaplama Kalemleri, bağlantı onayları, ürün düzenleyici onayları, Desi Hesapla, yedek içe aktarma pencereleri …).
- Pencereyi açan dokunuşun devamı pencereye sayılmaz: açılıştan sonraki yarım saniyede aynı yere gelen ikinci dokunuş (onay penceresinde
  her yere gelen), Enter ve Boşluk yok sayılır; basılı tutulan tuş hiçbir zaman düğmeye basmaz. Ekran okuyucunun basışı hemen geçer
  (`dialog-surface.tsx` › `usePressGuard`).
- Hâlâ elle yazılmış pencere taşıyan 17 dosya vardır, çoğu ürün düzenleyici ve yayın pencereleri (Platformlarda Güncelle,
  Pazaryeri Kodları, Varyant Görselleri, Toplu Yayın, yayın işi), eşleştirme pencereleri (Kategori Eşleme, eksik değer
  eşleme, Kategori Özellikleri, değer editörleri), fatura önizlemesi ve Faturalar, Entegrasyonlar ve İşlem Takibi sayfaları
  (sahip, 16 Kas 2026: taşıma ertelendi). Liste `eslint.config.js` › `handWrittenBackdropFiles`'tır ve yalnız kısalabilir:
  başka bir dosyada elle yazılmış pencere arka planı (`backdrop` ya da `rr-overlay` sınıfı) lint hatasıdır.
