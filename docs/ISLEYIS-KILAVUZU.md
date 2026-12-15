# Ravencia Marketplace Hub — İşleyiş Kılavuzu

Panelin bugün nasıl çalıştığını anlatan tam başvuru belgesidir: hangi ekran ne gösterir, veri nereden gelir, hangi düğme
pazaryerine ne gönderir, hangi kural nerede durur. Kaynak: `main` dalı. **Son gözden geçirme: 9 Aralık 2026**
(kaynak atıfları ve atıfların anlattığı kurallar kodla karşılaştırıldı; her bölümün altındaki "Son doğrulama" satırı o
bölümün hangi tarihte doğrulandığını gösterir (kod atıfları ve atıfsız ayrıntı cümleleri; 5.2.2 sonrası, 5.3 ve 5.4'te yanlış çıkan yoktur, yalnız
Net KDV oranı ve Plus/Avantajlı/Flash hesap ayrıntıları ile Aralık çubuğu ve ortalama formülleri koddan satır satır izlenmedi (Hakediş 9 Aralık'ta satır satır ve canlı veriyle doğrulandı, 5.3.4), bunlar
"doğrulanamadı" sayılır); canlı sayılar ve ölçümler koddan doğrulanamaz, yalnız yanındaki tarihle okunur; ilgili özellik değiştikçe
bölüm aynı commit'te güncellenir). Hangi sürümün canlıda olduğu bu
belgede tutulmaz, çünkü her yayında değişir: `/prod-logs status` (api, worker ve caddy'nin çalıştırdığı sha) ya da
`releases.tsv`.

---

## Bu kılavuz nasıl okunur

- **Ekran adları** panelde yazdığı gibidir (ör. **İşlem Takibi**, **Verileri Sıfırla**). Bir ad kalın yazılmışsa ekranda
  birebir o yazı vardır.
- **Kaynak referansları** dosya adı ve **sembol adıyla** verilir: `SchedulerLeaderLoops.cs` › `RunSchedulerAsync` (sınıf › yöntem),
  `fast-deploy.sh` › "Migration rehearsal" bloğu. Satır numarası yazılmaz, çünkü kod her gün değişir ve numara kayar
  (denetim OPS-015). Dosyalar `src/` altındadır ve adıyla bulunur; adı birden çok yerde geçen dosyada klasör de yazılır:
  `operations/pages.tsx`, `invoicing/pages.tsx`. `deploy/…`, `docs/…`, `.github/…` depo köküne göredir.
  Bu kuralı `DocReferenceTests` denetler: belgelerdeki her dosya yolu depoda var olmalı, yanındaki sembol o dosyada geçmeli,
  `dosya.uzantı:satır` biçimi yasaktır. Pazaryeri bilgisinin kaynağı `.claude/skills/marketplace-docs/<ad>.md` de başlık
  metniyle atıflanır: `.claude/skills/marketplace-docs/trendyol.md` › "Windows and paging".
- **(canlı: …)** notları canlı veritabanından ya da sunucudan salt okunur okunmuş bilgidir; tarihi yanındadır. 12 Kasım
  2026 akşamı bütün bağlantılar elle **Pasif** yapılmış ve 6 bağlantıda **Tam Sıfırlama** çalışmıştı; bu yüzden sipariş,
  iade, fatura, ürün ve finans tabloları o gün boştu ve birçok kural canlı veriyle değil koddan anlatılır.
- Teknik terimler ilk geçtikleri yerde tek cümleyle açıklanır; hepsi **8. Terimler Sözlüğü**'ndedir.
- Bir kural ile ekrandaki metin çelişiyorsa doğrusu bölümde yazılır, çelişki ya da bekleyen karar **9. Bilinen Tutarsızlıklar**'da listelenir.
- Sahibin verdiği ve sistemin uyduğu kararlar **10. Sahip Kuralları**'ndadır.

## İçindekiler

- [Panel bir bakışta](#panel-bir-bakışta)
- [1. Sayfa Haritası ve Panelin Kabuğu](#1-sayfa-haritası-ve-panelin-kabuğu)
- [2. Pazaryeri Bağlantıları ve Veri Eşitleme](#2-pazaryeri-bağlantıları-ve-veri-eşitleme)
- [3. Katalog ve Ürünler](#3-katalog-ve-ürünler)
- [4. Siparişler, İadeler, Faturalar, Stok ve Ürün Soruları](#4-siparişler-iadeler-faturalar-stok-ve-ürün-soruları)
- [5. Genel Bakış, Raporlar, Hakediş ve Promosyon](#5-genel-bakış-raporlar-hakediş-ve-promosyon)
- [6. Altyapı, Arka Plan İşleri ve İşlem Takibi](#6-altyapı-arka-plan-işleri-ve-işlem-takibi)
- [7. Sistem Ayarları, Kullanıcılar, Bildirimler ve Veri Temizliği](#7-sistem-ayarları-kullanıcılar-bildirimler-ve-veri-temizliği)
- [8. Terimler Sözlüğü](#8-terimler-sözlüğü)
- [9. Bilinen Tutarsızlıklar](#9-bilinen-tutarsızlıklar)
- [10. Sahip Kuralları](#10-sahip-kuralları)

---

## Panel bir bakışta
_Son doğrulama: 9 Aralık 2026._

Panel pazaryerleri ile satıcı arasında duran tek bir kayıt merkezidir. Veri üç yönde akar:

```
 PAZARYERLERİ (Trendyol, Hepsiburada, N11, Pazarama, PttAVM, Shopify)
      │  okuma işleri (zamanlayıcı + webhook + düğmeler)          ▲  yazma işleri (yalnız izin varsa)
      ▼                                                          │
 ┌────────────────────────── İŞ KUYRUĞU (integration.jobs) ───────────────────────────┐
 │  Worker işleri kiralar, kota ve kilit kurallarıyla sırayla çalıştırır               │
 └────────────────────────────────────────────────────────────────────────────────────┘
      │ yazar                                                    ▲ kuyruğa koyar
      ▼                                                          │
 PANEL TABLOLARI  (siparişler, paketler, iadeler, ürünler, stok, finans, faturalar)
      │ okunur                                                   │
      ▼                                                          │
 EKRANLAR  (Genel Bakış, Siparişler, İadeler, Faturalar, Raporlar …) ── düğmeler ──┘

 FATURALAR:  Faturalar ekranı ── sahip onayı ──► E-Faturam (fatura kesimi)
             E-Faturam ── belge/link ──► panel ──► pazaryeri (fatura linki iletimi)
```

1. **Pazaryerinden panele (okuma).** Her bağlantının **akışları** vardır: "Sipariş Çekimi", "İade
   Çekimi", "Cari Hesap ve Masraf Çekimi" gibi. Akış, bir okuma işini ne sıklıkla üreteceğini söyleyen ayardır.
   Zamanlayıcı bu ayarlara göre her birkaç dakikada bir **iş** (arka planda çalışan tek görev) kuyruğa koyar. Trendyol,
   Hepsiburada ve Shopify ayrıca **webhook** (pazaryerinin panele attığı anlık bildirim) gönderir; o zaman yoklama
   seyrekleşir ama doğruluk kaynağı yine okumadır. Okunan kayıtlar panel tablolarına yazılır (bkz. 2 ve 6).
2. **Panel tablolarından ekranlara.** Ekranlar tabloları okur. Bazı sayılar canlı sorgudur (Bekleyen Siparişler,
   performans paneli, Bekleyen İadeler), bazıları her 30 sn–5 dk yeniden kurulan özet tablodan gelir (Geciken Siparişler,
   Entegrasyon Durumu'ndaki istek sayısı). Hangisinin hangisi olduğu 5.2.1'de.
3. **Panelden pazaryerine (yazma).** Bir düğme (İşleme Al, İadeyi Onayla, Yayınla, Platformlarda Güncelle…) bir
   **yazma işi** açar. İş ancak kapılar açıksa gider: sunucu yazma bayrağı, bağlantının **Dış Yazma Ana Anahtarı**,
   işin türüne göre akış izni ve bağlantının **Bağlı ve Aktif** olması (2.5). Otomatik fiyat/stok gönderimi sahip
   kararıyla bütün bağlantılarda açıktır (30 Kas 2026); elle gönderim de çalışır.
4. **Faturalar → E-Faturam.** Panel hiçbir zaman kendiliğinden fatura kesmez. Sahip ya da yönetici önizlemede
   **Onayla ve Faturayı Kes** dediğinde iş E-Faturam'a gider; kesilen faturanın **linki** sonra pazaryerine
   kendiliğinden iletilir ve gerekirse yeniden denenir (4.4).
5. **Arka plan.** Her şey tek PostgreSQL veritabanındadır. Worker işleri çalıştırır, API paneli ve webhook'ları
   karşılar, Caddy HTTPS ucudur. Günde iki yedek alınır, sağlık izleme 5 dakikada bir bakar (6).

---

## 1. Sayfa Haritası ve Panelin Kabuğu

### 1.1 Menü ve sayfalar

_Son doğrulama: 9 Aralık 2026._

**Sol menü** sırasıyla: Genel Bakış, Ürünler, Siparişler, İadeler, Faturalar, Ürün Soruları, Raporlar, Promosyon,
Entegrasyonlar, Eşleştirmeler, İşlem Takibi. Altta **Sistem Ayarları** ve **Oturumu Kapat** var (menü tanımı `App.tsx` › `menuGroups`, ayarlar girdisi `App.tsx` › `settingsEntry`, çıkış `App.tsx` › `logout`).

| Sayfa (adres) | Ne işe yarar | Ayrıntı |
|---|---|---|
| **Genel Bakış** (`/dashboard`) | Günlük operasyon merkezi: Bekleyen Siparişler, Geciken Siparişler, Bekleyen İadeler, Faturalar (Bekleyen / Yaklaşan), İptal (bugün), Yeniden Gönderim kartları (`DashboardPage.tsx` › `opsRead`); dönem ve mağaza seçimiyle satış özeti; **Raporu İndir** (CSV). Her kart ilgili listeyi filtreli açar. | 5.2 |
| **Ürünler** (`/products`) | Ana katalog. Sekmeler: Tüm Ürünler, Satışa Açık, Taslak, Satışa Kapalı. Yeni Ürün (`/products/new`), ürün düzenleyici (`/products/:id`, beden tablosu yapay zekâsı burada), İçe Aktarımlar (`/imports`, menüde yok) buradan açılır. | 3 |
| **Siparişler** (`/orders`) | Bütün pazaryerlerinin siparişleri; durum sekmeleri, kargo/fatura/alıcı tipi filtreleri, İşleme Al, Paket Oluştur, etiket, fatura menüsü. | 4.2 |
| **İadeler** (`/returns`, detay `/returns/:id`) | İade talepleri; onay/ret, toplu karar, stoğa geri alma (Satılabilir — Stoğa Ekle, Karantina, Hasarlı, Teslim Alınmadı). | 4.3 |
| **Faturalar** (`/invoices`, detay `/invoices/:id`) | Fatura çalışma alanı. Sekmeler: Tümü, Fatura Bekleyen, Faturalandırılmışlar, Süresi Yaklaşanlar, İncelenecekler, İptaller, İadeler (`invoicing/pages.tsx` › `InvoicesPage`). Fatura kesmek sahip/yönetici onayı ister. | 4.4 |
| **Ürün Soruları** (`/questions`) | Pazaryeri müşteri soruları; Cevap Bekleyenler, Cevaplananlar, Süresi Dolanlar, Diğer Durumlar, Tümü; Hazır Cevaplar. | 4.6 |
| **Raporlar** (`/reports`) | Dönem raporları. Sekmeler: Genel Bakış, Kârlılık, Hakediş, Sipariş Kârlılığı, Ürünler, Stok, Operasyon, Müşteriler, Coğrafya (`ReportsPage.tsx`). Açılış dönemi Son 30 Gün. | 5.3 |
| **Promosyon** (`/promotions`) | Trendyol promosyon kârlılığı: Ürün Komisyon Tarifesi, Plus Komisyon Tarifesi, Avantajlı Ürün Etiketi, Flash Ürünler. Pazaryerine hiçbir şey göndermez. | 5.4 |
| **Entegrasyonlar** (`/integrations`, `/integrations/:id`) | Pazaryeri ve E-Faturam bağlantıları; bağlantı menüsü, akışlar, dış yazma anahtarları, Verileri Sıfırla. | 2 |
| **Eşleştirmeler** (`/mappings/categories`) | İki sekme: **Kategori Eşleme** ve **Marka Eşleme** (`mapping-shared.tsx` › `MappingViewTabs`). Panel kategori, seçenek, özellik ve markalarının pazaryeri karşılıkları. Markalar `?view=brands`. | 3.10 |
| **İşlem Takibi** (`/jobs`) | Arka plan işleri. Ana sekmeler: **İşler**, **Loglar** (Ürün Hareketleri, Pazaryeri Gönderimleri), **Sorunlar**, **API Sağlık**, **Kuyruk ve Kota**, **Pazaryeri Karşılaştırması** (yalnız yetkili roller) ve **Bildirimler** (`operations/pages.tsx` › `JobsPage`). | 6.10 |
| **Sistem Ayarları** (`/settings`) | Güvenlik ve Oturumlar, Kullanıcılar, Veri, Yapay Zekâ, Kargo Ayarları, Görünüm. | 7 |

Menüde olmayan detay sayfaları: Gönderi Ayrıntıları (`/shipments/:id`), Fatura detayı (`/invoices/:id`), İçe Aktarma
Ayrıntıları (`/imports/:id`). Ayrı Kategoriler/Markalar/Özellikler sayfası yoktur; hepsi Eşleştirmeler'dedir.

**Eski adresler** yönlendirilir (`App.tsx` › `ShellPages`): `/settings/security` → `?tab=auth`, `/settings/appearance` →
`?tab=read`, `/catalog/categories` ve `/catalog/attributes` → Eşleştirmeler, `/catalog/brands` → Marka Eşleme,
`/shipments` → Siparişler (Kargoda), `/orders/:id` → Siparişler, bilinmeyen her adres → Genel Bakış.

### 1.2 Menü rozetleri

_Son doğrulama: 9 Aralık 2026._

- **Siparişler**: bekleyen sipariş sayısı. Genel Bakış'taki "Bekleyen Siparişler" kartıyla aynı sorgu (`order-navigation-count.ts` › `pendingOrdersQuery`).
- **İadeler**: bekleyen iade sayısı (yalnız **Aksiyon Bekliyor** talepler, 4.3).
- **Faturalar**: süresi yaklaşan fatura sayısı; 0'dan büyükse rozet uyarı rengine döner.
- **Ürün Soruları**: cevap bekleyen soru sayısı.
- **İşlem Takibi**: görülmemiş açık sorun sayısı (uyarı rengindedir).
- 999'dan büyük sayı "999" görünür. Rozetler yalnız sekme ekrandayken yenilenir; bu yenilemeler kullanıcı hareketi
  sayılmaz, açık kalan sekme oturumun boşta kalma süresini uzatmaz (`App.tsx` › `hubPoll`, `menu-badge-refresh.ts` › `menuBadgeRefetchInterval`).

### 1.3 Üst çubuk, arama, tema

_Son doğrulama: 9 Aralık 2026._

- **Menüyü sabitle / daralt**: üstteki iğne düğmesi; tercih yalnız bu tarayıcıda tutulur (`App.tsx` › `toggleSidebarPinned`). Daralmış
  menü fare üstüne gelince geçici açılır, sayfa kaymaz.
- **Tablet (≤768 px)**: sol menü gizlenir, üst çubukta **Ana menüyü aç** düğmesi çıkar, menü çekmece olarak açılır.
  **Telefon (≤760 px)**: çekmece ve düğme yerine alttaki çubuk (dock) ile tam ekran menü gelir. Telefonda aşağı kaydırınca
  üst çubuk gizlenir, yukarı kaydırınca gelir (64 px'ten sonra, tek yönde 12 px eşikle; `App.tsx` › `topbarHidden`).
- **Sayfa değişince** sayfa en üstten açılır (sahip kararı, 12 Kas). Aynı sayfada filtre ya da sekme değişince kaydırma
  korunur (`page-scroll.ts` › `shouldResetScroll`). Açık açılır menüler sayfa değişince kapanır (`App.tsx` › `closeAllDismissables`).
- **Hızlı Arama** (Ctrl+K / ⌘K ya da büyüteç): yalnız **sayfaya gitme** listesidir. Listede Genel Bakış, Ürünler,
  Siparişler, İadeler, Faturalar, Ürün Soruları, Raporlar, Promosyon, Entegrasyonlar, Eşleştirmeler, İşlem Takibi, Sistem
  Ayarları var, yani menünün bütün sayfaları (`App.tsx` › `quickSearchItems`). Sipariş, ürün ya da müşteri **aramaz**.
- **Liste aramaları** (sayfalardaki arama kutuları; 9 Ara 2026): her yerde aynı kural işler, Türkçe büyük/küçük harf ve aksan ayrımı
  yoktur (I/ı, İ/i, Ç/ç…; şapkalı harfler düz harfe, noktalı birleşik i düz i'ye iner) ve arama terimi 120 karaktere kesilir; sipariş ve
  iadelerde müşteri adı, sipariş kaydındaki saklanmış müşteri adına bakar. Harfi olmayan bir terim (telefon ya da kimlik numarası
  parçası) müşteri kaydında aranmaz, yalnız sipariş numarasında aranır. Salt Okunur rol alıcı adı, telefon ve e-postayla arayamaz (7.5)
  (`TurkishSearchText.cs` › `TurkishSearchText`).
- **Koyu Tema / Açık Tema** düğmesi: tercih yalnız bu tarayıcıda (`ravencia.visualTheme`), varsayılan koyu
  (`visual-theme.ts` › `readVisualThemePreference`). Giriş ekranı da bu tercihi okur.
- **Sayı alanları**: odaktaki sayı alanının üstünde fare tekerleği çevrilince alan odaktan çıkar; değer yanlışlıkla
  değişmez (`number-wheel.ts` › `blurNumberInputOnWheel`).
- **Zil** (bildirim geçmişi): 7.4.

### 1.4 Oturum ve giriş

_Son doğrulama: 9 Aralık 2026._

- **Beni Hatırla (30 gün)** varsayılan açıktır (`App.tsx` › `rememberMe`). Sunucu kuralları (`SessionLifetime.cs` › `SessionLifetime`):
  - **Hatırlanan oturum**: en çok 30 gün; 7 gün hiç kullanılmazsa kapanır; tarayıcı kapanınca da sürer.
  - **Hatırlanmayan oturum**: 30 dakika boşta kalınca, 12 saat dolunca ya da tarayıcı kapanınca biter.
  - **İkinci adımı tamamlanmamış oturum** (iki adımlı doğrulama ya da zorunlu parola değişikliği bekleyen): her zaman 30
    dakikalık kısa süre.
- **Parolamı Unuttum** parola sıfırlamaz; yalnız "sistem yöneticinizle iletişime geçin" yazar (`App.tsx` › `Login`). Parolayı
  Sahip ya da Yönetici **Ayarlar › Kullanıcılar**'dan sıfırlar (7.5); kullanıcı yeni tek kullanımlık parola alır.
- **Yeni parola** 15–64 karakter; büyük ve küçük harf, rakam ve simge içermeli (`App.tsx` › `ChangePassword`).
- Oturum açıkken sunucu "oturum yok" (401) derse çalışma alanı açık kalır ve üstünde **Oturum Doldu** penceresi çıkar
  (`SessionExpiredDialog.tsx` › `SessionExpiredDialog`); yarım doldurulmuş formlar bellekte kalır. Aynı kişi aynı çalışma
  alanına orada yeniden girince devam eder; başarısız olan yazma kendiliğinden yeniden gönderilmez. Başka bir hesapla
  girilirse sayfa baştan yüklenir.
- Tarayıcıda tutulan bildirim geçmişi ve hatırlanan sayılar **hesap ve kullanıcı başına** ayrı tutulur (`storage-scope.ts` › `scopedStorageKey`).
- İki adımlı doğrulama, oturum listesi, giriş hız sınırları: 7.1.
- Başka bir çalışma alanından gelen davet girişten sonra sorulur (7.5).

### 1.5 Pencereler

_Son doğrulama: 9 Aralık 2026._

- Panel pencerelerinin çoğu tek ortak bileşenle açılır: `RrModal` (`rr-components.tsx` › `RrModal`; görsel önizleme için
  `RrImagePreview`). Başlık, boyut (sm/md/lg/xl/img), Escape ile kapanma, odak, sayfa kaydırma kilidi ve onay penceresi rolü
  (`alertdialog`) hepsinde aynıdır. 9 Aralık 2026'da 46 dosyada 79 `RrModal` kullanımı var (kullanıcı yönetimi, Fiyat Hesapla,
  Hesaplama Kalemleri, bağlantı onayları, ürün düzenleyici onayları, Desi Hesapla, yedek içe aktarma pencereleri …).
- Hâlâ elle yazılmış pencere taşıyan 17 dosya vardır, çoğu ürün düzenleyici ve yayın pencereleri (Platformlarda Güncelle,
  Pazaryeri Kodları, Varyant Görselleri, Toplu Yayın, yayın işi), eşleştirme pencereleri (Kategori Eşleme, eksik değer
  eşleme, Kategori Özellikleri, değer editörleri), fatura önizlemesi ve Faturalar, Entegrasyonlar ve İşlem Takibi sayfaları
  (sahip, 16 Kas 2026: taşıma ertelendi). Liste `eslint.config.js` › `handWrittenBackdropFiles`'tır ve yalnız kısalabilir:
  başka bir dosyada elle yazılmış pencere arka planı (`backdrop` ya da `rr-overlay` sınıfı) lint hatasıdır.

---

## 2. Pazaryeri Bağlantıları ve Veri Eşitleme

> (canlı, 12 Kas 2026 akşamı) Yedi bağlantının hepsi **Pasif** (`DISABLED`, 16:52Z'de elle); 6 pazaryeri bağlantısında
> **Tam Sıfırlama** başarıyla bitti. Panelde 0 sipariş, 0 iade, 0 finans kaydı, 0 ürün bağı, 0 kategori/marka listesi
> var; 3 webhook aboneliği `ACTIVE` duruyor. Bağlantılar yeniden aktifleşene kadar hiçbir akış çalışmaz.

### 2.1 Bağlantı kurma
_Son doğrulama: 10 Aralık 2026._

**Yeni Bağlantı penceresi** (Entegrasyonlar › Ekle): platform kartı seçilir, alanlar platforma göre değişir
(`IntegrationPages.tsx` › `IntegrationsPage`; sunucu doğrulaması `MarketplaceConnectionService.cs` › `CreateAsync`).
Pencerede yalnız Shopify, Hepsiburada, N11, Pazarama ve PttAVM kimlik bilgisi sorulur; Trendyol ve E-Faturam kimlik
bilgisi bağlantı açıldıktan sonra **Mağaza ve Kimlik** sekmesinde girilir.

| Platform | Ad alanı | Mağaza alanı | Kimlik bilgisi | Ortam |
|---|---|---|---|---|
| Trendyol | Bağlantı Adı | Mağaza Kimliği (Seller ID) | **User-Agent kimliği** (açılışta zorunlu; "SatıcıID - FirmaAdı" biçimi dışı yalnız uyarı, Türkçe harf ya da kontrol karakteri ret; `MarketplaceConnectionService.cs` › `TrendyolUserAgentPolicy.IsHeaderSafe`); API Key + API Secret açılıştan sonra Mağaza ve Kimlik sekmesinde | Canlı / Test Ortamı (Stage / SIT) |
| Hepsiburada | Mağaza Adı | Hepsiburada Mağaza ID | Entegratör Kullanıcı Adı (varsayılan `ravencia_dev`, `IntegrationPages.tsx` › `hepsiburadaDefaultIntegratorUsername`) + Servis Anahtarı | Canlı / Test Ortamı (SIT) |
| N11 | Bağlantı Adı | N11 Mağaza Adı (test, anahtarın bu mağazaya ait olduğunu denetler) | App Key + App Secret | yalnız Canlı |
| Pazarama | Bağlantı Adı | Pazarama Mağaza Adı (API doğrulamaz, yalnız ayırt etmek için) | Client Id + Client Secret | yalnız Canlı |
| PttAVM | Bağlantı Adı | Mağaza ID (yalnız rakam) | API Kullanıcı Adı + API Şifresi | yalnız Canlı |
| Shopify | Bağlantı Adı | Shopify Mağaza Adresi (kısa ad ya da myshopify.com) | Shopify Uygulama Tokenı (`shpat_…`) | yalnız Canlı |
| Trendyol E-Faturam | Bağlantı Adı | Yerel Bağlantı Kapsamı (açılış penceresindeki ad; ayarlar penceresinde VKN / TCKN) | Hesap E-Postası + Hesap Parolası (açılıştan sonra Mağaza ve Kimlik sekmesinde) | Canlı / Test |

- Kimlik bilgileri bağlantıya bağlı şifrelemeyle saklanır, bir daha gösterilmez (`MarketplaceConnectionService.cs` › `BoundSecret.ProtectForConnection`).
  Kartta "Kimlik Bilgileri: Şifreli kayıtlı / Bekleniyor" yazar (`IntegrationPages.tsx` › `credentialLabel`).
- **Kimlik yenilenince eski anahtar hemen silinir** (sahip, 12 Kas 2026: eski anahtarı hiçbir şey okumaz). Eskiden
  kalmış "iptal edilmiş" anahtarları saatlik temizlik siler (`MarketplaceConnectionService.cs` › `RotateCredentialAsync`;
  `ConnectionLeftovers.cs` › `RemoveRevokedCredentialsAsync`).
- Aynı platform + ortam + mağaza kimliği ikinci kez açılamaz (`CONNECTION_ALREADY_EXISTS`,
  `MarketplaceConnectionService.cs` › `CreateAsync`).
- Ortam ve mağaza bağlantı eklenirken belirlenir, **sonradan değiştirilemez**; başka mağaza ya da ortam = yeni bağlantı
  (`MarketplaceConnectionService.cs` › `ScopeImmutable`).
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
- **Trendyol webhook kaydı da dış yazmaya bağlıdır** (sahip kararı, 11 Aralık 2026). Webhook'u Aç / Kapat, Pasife Al ve
  aktifleştirmedeki kapatma ve yeniden açma, saatlik bakımın yeniden etkinleştirmesi ve eski kayıt temizliği Trendyol'a ancak
  iki anahtar da açıkken gider. Kapalıyken düğmeler `EXTERNAL_WRITES_DISABLED` ile reddedilir ("dış yazma kapalı olduğu için
  webhook Trendyol'da açılmadı / kapatılmadı"); otomatik yollar çağrı yapmaz, bağlantıya nedenini yazan bir not bırakır ve
  anahtar açılınca saatte bir yeniden dener. Yalnız anahtarlara bakılır, bağlantının durumuna değil. Tek istisna
  **Bağlantıyı Sil**: silinen bağlantının webhook'u anahtar kapalıyken de Trendyol'dan kaldırılır, yoksa Trendyol sahipsiz
  adrese bildirim göndermeye devam eder. Bildirim almak ve Trendyol'daki listeyi okumak yazma sayılmaz
  (`InstantNotificationService.cs` › `TrendyolWebhookWritesClosed`, `RemoveForDeletedConnectionAsync`).

**Bağlantı durumları** (iç ad → ekranda):

| İç durum | Kartta | Anlamı ve geçiş |
|---|---|---|
| `DRAFT` | **Test Edilmedi** | Yeni oluşturuldu ya da kimlik/User-Agent değişti (`MarketplaceConnectionService.cs` › `CreateAsync`, `UpdateAsync`, `RotateCredentialAsync`). Okuma yapmaz. |
| `VERIFIED` | **Bağlı, Aktifleştirilmedi** | Bağlantı testi geçti. Okur, ama canlı ortamda pazaryerine yazmaz; canlı ortamda menüde **Bağlantıyı Aktifleştir** çıkar (`IntegrationPages.tsx` › `ReferenceConnectionCard`). |
| `ACTIVE` | **Bağlı ve Aktif** | Etkinleştirildi. Şart: başarılı test **ve** pasife alındıktan sonra yeni bir test (`MarketplaceConnectionService.cs` › `SetActiveAsync`). |
| `DISABLED` | **Pasif** | **Bağlantıyı Pasife Al** (`MarketplaceConnectionService.cs` › `SetActiveAsync`). Okuma ve yazma durur; kimlik ve mağaza bilgisi kartta "Gizli" görünür. **Webhook da pasife alınır** (sahip, 13 Kas): Trendyol'da resmi Pasife Alma servisiyle (aynı kayıt ve adres kalır, aktifleşince Aktife Alma ile açılır; reddedilirse ya da kayıt yoksa yeni kayıt yapılır; kota, ağ ya da sunucu hatasında aynı kayıt saatte bir yeniden açılmaya çalışılır, eski pasif kayıt Trendyol'da silinmeden panelde kapatılmaz), Shopify'da pasif durum olmadığı için abonelikler silinir ve aktifleşince yeniden kurulur; panel aradaki siparişleri okur. Shopify 8 ardışık hatada aboneliği sildiği için aktifleştirmede ve saatlik bakımda Shopify listesi kontrol edilir, kayıt yoksa yeniden kurulur. Bağlantıyı Sil webhook'u siler; Hepsiburada webhook'u elle tanımlı olduğu için kapatılmaz (sahip kararı, 13 Kas; 2.6). |
| `HIDDEN` | Veriler Gizli | Ayarlar'daki veri görünürlüğü; doğrudan etkinleştirilemez (`MarketplaceConnectionService.cs` › `SetActiveAsync`). |
| `DELETED` | listede yok | **Bağlantıyı Sil** sonrası; ayarları ve satırı hemen ardından kaldırılır (2.7). |

Bağlantı penceresinin başlığı da aynı adları kullanır: kapatılmış bağlantı **Pasif**, hiç test edilmemiş ya da kimliği
değişmiş bağlantı **Test Edilmedi** (`integration-helpers.ts` › `connectionStatusLabel`); diğer durumlar ortak etiketlerden gelir.

**Etkinleştirince ne olur.** Pasif ya da taslak bağlantı etkinleşince bekleyen zamanlanmış işler iptal edilir ve **ilk
çekim planı** kuyruğa girer (`MarketplaceConnectionService.cs` › `SetActiveAsync`, `QueueActivationBootstrapAsync`). Menüdeki **Verileri Çek** aynı planı elle
başlatır (`IntegrationPages.tsx` › `ReferenceConnectionCard`). Plan (`MarketplaceConnectionService.cs` › `CreateInitialDataSyncPlan`):

1. Referans listeleri: kategori ağacı (her platform; Shopify'da mağazanın ürün tipleri), Trendyol ve Pazarama'da marka
   listesi; eşlenmiş kategorilerin özellik/değer listeleri ardından. Hepsiburada'da katalog listeleri siparişten sonra.
2. Sipariş geçmişi tam okuma (`*_ORDER_RECOVERY_SYNC`).
3. İade tam okuma (`RETURN_SYNC`).
4. **Ürün çekimi bu planda asla yok** (`MarketplaceConnectionService.cs` › `CreateInitialDataSyncPlan`): ürünler Ürünler › **Platformdan Ürün
   Aktar** ile, kendi seçenekleriyle gelir (3.11).

Plana ek olarak etkinleştirmede yalnız okuma yapan iki iş daha kuyruğa girer: müşteri soruları ve finans okuması (ikisi de
Trendyol, Hepsiburada, N11 ve Pazarama'da; finans yalnız canlı mağazada) (`MarketplaceConnectionService.cs` › `ActivationReads`).

İlk okuma derinliği: Hepsiburada **1 ay**, diğerleri **3 ay** (`ScheduleCadencePolicies.cs` › `PlatformHistoryLimits`); Hepsiburada iadeleri
30 gün (`SynchronizationPolicies.cs` › `HepsiburadaReturnHistoryPolicy`); Shopify iadeleri 180 gün (`.claude/skills/marketplace-docs/shopify.md` › "Windows and paging").

**Bağlantı testi ne okur** (hiçbir şey yazmaz):

- Hepsiburada: en çok bir sipariş kaydı. Kullanıcı adı reddedilirse Mağaza ID'yi kullanıcı adı olarak dener ve çalışanı
  saklar (`.claude/skills/marketplace-docs/hepsiburada.md` › "Connection").
- N11: ürün ve sipariş listesinden birer kayıt; anahtarın mağazaya ait olduğunu denetler.
- Pazarama: ürün, sipariş ve marka listesinden birer kayıt.
- PttAVM: mağaza bilgisi, ana kategori listesi, son iki günün siparişleri, stok listesinin ilk sayfası.
- Shopify: mağaza, izinler (`read_products`, `read_inventory`, `read_orders`, `read_locations`; yazma için
  `write_products`, `write_inventory`; 60 günden eskisi için `read_all_orders`), para birimi, depolar
  (`IntegrationPages.tsx` › `connectionTestHelp`).
- Kimlik reddinden sonra otomatik yeniden test: 15 dk → 1 sa → 6 sa aralıklarla (`TrendyolAndConnectionPolicies.cs` › `ConnectionAutoRecoveryPolicy`).

**Bağlantıyı Test Et nasıl çalışır** (9 Aralık 2026, ARC-007): düğme `POST /connections/{id}/test-jobs` çağırır. İstek testi bir iş olarak
(`*_CONNECTION_TEST`, tetikleyici **Kullanıcı**) açar ve işi baştan kendisine kiralı yazar (`JobLeaseService.cs` › `AddLeased`), o anda
çalıştırır ve işi testin sonucuyla kapatır (`ConnectionTestInlineRunner.cs` › `RunAsync`). Cevap eskisi gibi testin kendi sonucudur; fark, testin
artık **İşlem Takibi**'nde görünmesidir (Bağlantı Testi). Kurallar:

- **Tek deneme:** bir istek pazaryerine bir test yapar. Başarısız, reddedilmiş ya da zaman aşımına uğramış test iş listesinde başarısız bir iş olarak
  görünür; arkasından kendiliğinden ikinci bir deneme çalışmaz (kendiliğinden yeniden test yalnız yukarıdaki 15 dk / 1 sa / 6 sa merdiveniyle gelir).
  Worker'ın okuma amaçlı ikinci çağrısı yalnız istek testi bitiremezse olur: sunucu kapanır, süre sınırı dolar ya da işlemci beklenmedik bir istisna atarsa.
- **Aynı bağlantıda iki test:** art arda iki tık iki ayrı testtir (her istek kendi işini açar). Biri sürerken gelen ikinci istek "Bu bağlantıda aynı
  türde başka bir işlem sürüyor" cevabını alır, pazaryerine hiçbir çağrı yapmaz ve açılan iş iptal edilmiş olarak kapanır; sonradan çalışmaz.
- **Worker ile çift çalışma yok:** iş hiçbir an sırada çalıştırılabilir durmaz (satır baştan istek tarafından kiralıdır; sıraya düşen iş Worker'ı hemen
  uyandırır, o yüzden böyle açılmaz). Worker testi kapıp sonucu ekrandan saklayamaz. Kimlik reddinden doğan 5 dakikalık kota beklemesi
  kullanıcının tıkını engellemez ve bu testler böyle bir bekleme bırakmaz.
- **Sunucu testin ortasında kapanırsa:** test yalnız okur ve sonucunu bağlantıya yazar, yani tekrar çalışması zararsızdır. Kiralama 2 dakikada
  dolar, Worker işi geri alıp bir kez daha çalıştırır (en çok 2 deneme). İstek süre sınırına takılırsa (503 `INLINE_BUDGET_EXHAUSTED`) iş sıraya geri alınır, sonucu İşlem Takibi'nde görülür.
- **Sorun kaydı açmaz (sahip kararı, 9 Aralık):** elle başlatılan testin başarısızlığı yalnız ekranda (cevapta) ve bağlantının son test durumunda
  görünür; iş İşlem Takibi'nde durur ama Entegrasyon Durumu'nun Sorun sütununa, Sorun Kayıtları'na ve zile **düşmez** (`OpenJobFailures.cs` › `Open`:
  tetikleyicisi Kullanıcı olan `*_CONNECTION_TEST` dışarıda tutulur). Worker'ın otomatik yeniden testleri bugünkü gibi sayılır.
- **Kimlik bilgisi kaydı da aynı testi bir iş olarak çalıştırır** (`ConnectionCredentialSave.cs` › `SaveAsync`): yeni anahtarlar bir işlemde saklanıp aynı işlemde test edilir (eskisi gibi:
  geçerse kalır; çalışan bağlantıda reddedilirse ya da doğrulanamazsa tümü geri alınır), testin işi ise kimlik işleminin **dışında**, kendi bağlantısıyla yazılır; böylece geri alma işin kaydını silmez ve
  İşlem Takibi'nde görünür. İşin yükü boştur (`{}`), anahtar, parola ya da token hiçbir iş satırına, olaya ya da denetim kaydına girmez. Sunucu kayıt sırasında ölürse işlenmemiş anahtarlar işlemle birlikte
  gider; kira dolunca Worker işi alıp **kayıtlı** (eski) anahtarlarla testi bir kez daha çalıştırır (okuma, zararsız).
  - **Anahtar maskeleme:** pazaryerinin ret cevabı kendisine gönderilen anahtarı alıntılayabilir. İşin ve deneme kaydının hata metninde (kuyruktaki kopya) formda yazılan ve kayıtlı anahtarların değerleri (4 karakterden kısa olanlar hariç)
    `***` ile değişir; kullanıcıya dönen cevap metni eskisi gibi pazaryerinin yazdığıdır (`InlineRunSecrets.cs`, `InlineJobRunner.cs` › `RunAsync`). Aynı maskeleme Bağlantıyı Test Et ve İşleme Al'ın işleri için de geçerlidir (kayıtlı anahtarlarla).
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

### 2.2 Entegrasyonlar sayfası
_Son doğrulama: 9 Aralık 2026._

**Liste kartı** (`IntegrationPages.tsx` › `ReferenceConnectionCard`): mağaza kimliği, Kimlik Bilgileri, Ortam (Canlı / Test Ortamı),
**Dış Yazma** (Açık / Salt-okunur), alt köşede **Bağlantıyı Test Et** ve **Yönet**. Üç nokta menüsü (`IntegrationPages.tsx` › `ReferenceConnectionCard`; öğeler alfabetik sıralıdır):
Bağlantı Ayarlarını Aç · Bağlantıyı Aktifleştir / Bağlantıyı Pasife Al · Bağlantıyı Sil · **Bağlantıyı Test Et** ·
Verileri Çek (pazaryerleri) · Verileri Sıfırla (E-Faturam hariç). Test düğmesi her yerde (menü, kart,
Mağaza ve Kimlik sekmesi) **Bağlantıyı Test Et** adını taşır.

**Yönet** bağlantı ayarları penceresini açar; sekmeler (`IntegrationPages.tsx` › `IntegrationDetailWorkspace`):

- **Genel Bakış**: Kimlik Bilgisi, Son Doğrulama, **Pazaryerine Yazma** özeti ("Otomatik: … · Manuel: …"), **Akış
  Sağlığı** (güncel akış / toplam), **Dikkat İsteyenler** (gecikmiş, hatalı ya da ilerlemeyen akışlar ve sahibin onayını
  ya da kararını bekleyen kontrol). Test bağlantısında üçüncü kutu "Test Ortamı İşlemleri: Hazır / Bloke" (`IntegrationPages.tsx` › `IntegrationDetailWorkspace`).
- **Veri Eşitleme**: zamanlanmış akışlar tablosu (Akış · Durum · Son Başarılı · Açık/Kapalı anahtarı), filtre çipleri
  Tümü / Dikkat / Bekleyen / Kapalı, grup başına "Tümünü Aç/Kapat" (`IntegrationPages.tsx` › `IntegrationDetailWorkspace`). Akışın adına
  tıklayınca sıklık penceresi açılır: **Otomatik Çalışma**, **Kontrol Sıklığı**, **Tekrar Payı**, **Seyrekleşme /
  Seyrek Sıklık**, imleç bilgileri, "Son 24 Saatte Deneme Limiti Dolan" iş sayısı ve **Şimdi Çalıştır** (`IntegrationPages.tsx` › `SyncPolicyEditorModal`).
  Pencere bağlantıya özgü sabit **başlangıç payını** (jitter) da yazar ("Yük dağılsın diye bu bağlantının çalışma anı sabit
  bir payla…"); akış açıklamaları bağlantının kendi pazaryerinin adını söyler (N11'deki, PttAVM'deki, Trendyol'daki…).
  Kapalı akış veri çekmez; açınca kaldığı yerden devam eder. Trendyol, Hepsiburada ve Shopify'da aynı sekmede **Webhook**
  paneli de vardır (`IntegrationPages.tsx` › `InstantNotificationsPanel`).
- **Pazaryerine Yazma**: **Dış Yazma Ana Anahtarı** ve altında **Otomatik Dış Yazmalar** (Fiyat Gönderimleri + Stok
  Gönderimleri) ile **Manuel Dış Yazmalar** (Kargo ve Etiket İşlemleri + İade Kararları; PttAVM'de kendi **Manuel Dış
  Yazmalar** akışı) (`IntegrationPages.tsx` › `IntegrationDetailWorkspace`). E-Faturam'da bu sekme "E-Faturam'a Dış Yazma" anahtarıdır:
  kapalıyken fatura kesilmez. Pazaryeri bağlantılarında sekmenin altında salt okunur **Yazma Durumu** kartı durur: dokuz satırın
  (Fiyat ve Stok · Anlık Gönderim, · Bekleyen Gönderim Taraması, · Saatlik Kontrol, · Gece Kontrolü, · Platformlarda Güncelle;
  Ürün Yayını; Fatura Linki; Kargo İşlemleri; İade Kararları) her biri o yazmanın şu an gidip gitmeyeceğini söyler: **Açık** yalnız
  bütün kapılar şu an geçiyorsa yazılır; gönderim anına bağlı bir kontrol varsa (ör. sipariş okumasının bitmiş olması)
  **Gönderim Anında Kontrol Edilir**; tutan her anahtar **Kapalı** satırında tek tek adıyla sayılır. Kart hiçbir şeyi değiştirmez ve
  hiçbir gönderim yolunun kapısına bağlı değildir: kapıları var olan kodlar karar verir, kart onları bir arada okur (`WritePermission.cs` › `WritePermission`;
  `WritePermissionService.cs` › `Lines`; `WritePermissionCard.tsx` › `WritePermissionCard`; uç `GET /connections/{id}/write-permission`).
  Ürün, sipariş ve fatura bazındaki koşullar kartın dışındadır.
  **Gölge karşılaştırma** (yazma kapılarını tek kontrole bağlama işinin ilk adımı): gönderim yolları kararı yine kendi kapılarıyla
  verir; verdikten sonra kararı ve kendilerine karşılık gelen `WritePermission` aşamasını (`WritePermission.cs` › `EvaluateStage`) bir
  gölgeye (`WriteGateShadow.cs` › `WriteGateShadow`) bildirir, gölge aynı soruyu bağlantının kayıtlı durumundan yanıtlar ve ikisinin
  aynı olup olmadığını sayar. Gölgenin sonucunu hiçbir yol okumaz; pazaryerine hiçbir çağrı gitmez; gölge hata verirse yol etkilenmez
  (hata yutulur ve sayılır). Kapsanan yollar: değişiklik kuyruğu (`StockProjectionOutbox.cs`), anlık gönderim ve bekleyen gönderim
  taramasının kapısı (`PriceStockService.cs` › `StockProjectionGateAsync`), gönderim işinin SUBMIT kapısı (`PriceStockService.SyncPriceInventory.cs`
  › `CheckSubmitGates`), bekleyen gönderim akışı (`ScheduledJobProducer.cs` › `EnqueueDueAsync`), gece ve saatlik kontrolün başlangıç
  kapısı (`FullStockReconcileRuns.cs` › `StartScheduleAsync`), ürüne özel Platformlarda Güncelle (`InventoryService.cs` ›
  `EnqueueProductPriceInventorySyncAsync`), ürün yayını işinin SUBMIT kapısı (`ProductJobService.ProductCreate.cs` › `CreateProductCore`),
  fatura linki kuyruğu (`InvoiceFollowUpJobs.cs` › `QueueMarketplaceDeliveryAfterDocument`) ve kargo/iade iş kapıları
  (`ActionJobService.cs`). Her karar bir kez değil, yol + bağlantı + karar başına en çok dakikada bir karşılaştırılır (böylece sıcak
  yolda ek yük dakikada yedi okumadır). Gölge okumalarını yolun bağlantısında değil, her karşılaştırmada açılıp kapanan kendi
  servis kapsamının bağlantısında yapar (worker işi o bağlantıda oturum düzeyi advisory kilit tutar; gölge ona hiç dokunmaz); aynı anda
  en çok iki gölge okuması çalışır, fazlası beklemeden atlanır; okuma 3 sn'yi aşarsa kesilir ve `TimedOut` sayılır (`Failures`'tan ayrı).
  Yolun açık bir işlemi (`CurrentTransaction`) varsa karşılaştırma işlem commit edilene dek bekletilir (`Deferred`; `WriteGateShadowCommits.cs` ›
  `WriteGateShadowCommits`, 14 Ara 2026'dan beri: API'nin stok düzenlemeleri böyle ölçülür) ve commit'ten sonra arka planda gölgenin kendi
  bağlantısında yapılır; işlem geri alınırsa karşılaştırma düşer (`Skipped`). Ayrı bağlantı commit edilmemiş değişiklikleri göremeyeceği için
  işlemin içinde okunmaz. Fark `write-gate mismatch {Path} {Stage} {Own} {Evaluated}` uyarısıdır (yol ve yön başına dakikada en çok bir satır);
  işlemler ve worker, beş dakikada bir (değişmişse) "Write gate shadow" özet satırını yazar: kaç karar karşılaştırıldı, kaç fark çıktı, kaçı atlandı, hata verdi ya da zaman aşımına uğradı.
  Anahtar `MarketplaceSync:WriteGateShadow:Enabled` (varsayılan açık, on saniyede bir okunur; kapalıyken hiçbir sorgu çalışmaz), örnek
  aralığı `MarketplaceSync:WriteGateShadow:SampleSeconds` (varsayılan 60). Gözlem: `/prod-logs logs worker --since 24h --grep "write-gate mismatch"`
  ve aynısı api için; 3 gün ve en az bir gece ile saatlik turda sıfır fark çıkmadan hiçbir kapı `WritePermission`'a bağlanmaz.
  **Çıkış koşulu:** gölge ölçüm kodudur, kalıcı değildir. 3 gün (en az bir gece ve bir saatlik turu içeren) fark 0 görülürse sıradaki faz, gönderim yollarının kapılarını `WritePermission.cs` › `Evaluate`'e bağlamaktır
  (her yol kendi kapısı yerine tek kontrolü çağırır); o faz canlıda doğrulanınca gölge (`WriteGateShadow`, `WriteGateShadowHooks` ve yolların bildirim çağrıları) silinir. Kapıları bağlamak yazma davranışını değiştirir,
  bu yüzden sahibin onayıyla başlar; eşiğin kendisini (3 gün fark 0) bir test ölçmez, ama gözden geçirme tarihini ve satır tavanını `ShadowCodeRegistryArchitectureTests` tutar (tarih geçince 7 gün boyunca CI uyarı verir, sonra test düşer). **Bilinen sınırlama:** `WriteGateShadow` süreç başına statik bir tekildir
  (`Configure` ile açılışta kurulur, `Current`; testte `Use` ile bir akış için değiştirilir), kodun geri kalanındaki bağımlılık enjeksiyonu düzeninden ayrıdır.
  **F2 (sahip onayı 13 Ara 2026): yolun kendi kapısı VE `WritePermission`.** Ölçülen beş kapı ailesinde yazma ancak yolun kendi kapısı da
  `WritePermission.cs` › `EvaluateStage` da izin verirse gider (`WriteGateDecision.cs` › `WriteGateDecision`; bugün reddedilen hiçbir yazma sonra geçmez): değişiklik kuyruğu (`ChangeEnqueue`), anlık gönderim kapısı (`AutomaticDispatch`), otomatik
  işin SUBMIT'i (`AutomaticSubmit`), bekleyen gönderim taraması (`CatchUpSchedule`) ve gece/saatlik kontrolün başlangıç kapısı
  (`FullReconcileStart`). İki karar aynı satırlar üzerinden yerinde karşılaştırılır; her fark iki yönde de Error satırıdır (`write-gate mismatch … [bound]`;
  beş dakikalık "Write gate decisions by WritePermission" satırı). Yolun kendi reddi bugünkü kod ve metinle gider; yalnız `WritePermission`'ın
  reddi yolun kodlarına eşlenir; değerlendirme hata verirse Error yazılır ve o çağrıda yolun kendi kararı geçerlidir.
  Ölçülmemiş altı aile (`PriceChangeEnqueue`, `PanelSend`, `PanelSubmit`, `Publication`, `InvoiceLink`, `OrderAction`) hazırdır ama kapalıdır.
  Her ailenin anahtarı `MarketplaceSync:WriteGates:<Aile>:UseWritePermission`; canlıda `production.env`'deki `MARKETPLACEHUB_WRITE_GATE_<AİLE>`
  satırıyla gelir (compose yalnız adı geçen değişkenleri geçirir; boş = kodun varsayılanı, `true`/`false` onu ezer, başka bir değer yazım
  hatası sayılır ve kapalıdır, yani yolun kendi kapısı karar verir; açılışta etkin değerler bir Information satırında, yazım hatası adıyla bir Warning satırında yazılır).
  **Anahtarı canlıda değiştirmek sahibin onayladığı bir sunucu adımıdır:** `production.env` satırı yazılır, sonra konteynerler yeniden
  OLUŞTURULUR (yeniden yayın ya da `docker compose up -d`); `docker restart` ortam değişkenini değiştirmez.

- **Faturalama**: **Bu Bağlantıda Fatura Oluşturma**. Kapalıyken fatura düğmeleri pasif olur ve bekleyen gönderimler
  durur; mevcut faturalar etkilenmez (`IntegrationPages.tsx` › `IntegrationDetailWorkspace`). Her pazaryeri bağlantısında açılabilir
  (`MarketplaceInvoiceCreationPolicy.cs` › `UpdateRefusal`).
- **Mağaza ve Kimlik**: mağaza bilgileri (yalnız Kayıt Adı / Hepsiburada'da Mağaza Adı değişir) ve kimlik yenileme formu
  ("API Bilgileri" / "Hepsiburada Servis Kimlik Bilgileri" / "Shopify Uygulama Yetkisi") + **Bağlantıyı Test Et**. Kimlik
  yenilenince bağlantı taslağa döner (pasif ya da verisi gizli bağlantı öyle kalır); test ve etkinleştirme yeniden gerekir (`MarketplaceConnectionService.cs` › `RotateCredentialAsync`).
  E-Faturam'da belge türü bilgisi: kurumsal ve e-Fatura mükellefi TEMELFATURA, diğerleri EARSIVFATURA.
- **Araçlar** (yalnız N11, Pazarama, PttAVM ve test bağlantıları): N11 yayın ayarları (gönderim şablonu, hazırlık günü),
  N11/Pazarama/PttAVM fiyat-stok gönderim paneli, Pazarama satış durumu paneli, Hepsiburada SIT fiyat-stok, **Test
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
Pazaryerine Yazma sekmesindedir.

### 2.3 Akışların sıklığı
_Son doğrulama: 9 Aralık 2026._

**Nasıl çalışır.** Worker 10 sn'de bir zamanı gelen akışlara bakar (`SchedulerLeaderLoops.cs` › `RunSchedulerAsync`; aralık `Worker:SchedulerScanSeconds`, varsayılan 10). Bir akış "zamanı geldi"
sayılır: son kuyruğa koyma + Kontrol Sıklığı + o akışın sabit kayması (jitter, 0..n sn) ≤ şimdi
(`ScheduledJobProducer.cs` › `IsDue`). Yalnız `ACTIVE` ya da `VERIFIED` bağlantılar ve **Otomatik Çalışma** açık akışlar
kuyruğa girer; ilk veri çekimi sürerken o bağlantıya zamanlanmış iş üretilmez (`ScheduledJobProducer.cs` › `EnqueueDueAsync`).
Aynı bağlantı ve kilit grubunda bekleyen/çalışan iş varsa yenisi eklenmez (yoğun sipariş akışının arkasına en çok birer
yeni sipariş, açık sipariş ve arka plan işi girebilir, `ScheduledJobProducer.cs` › `EnqueueDueAsync`).

- **Kontrol Sıklığı** 30 sn – 3 gün arasına sıkıştırılır (`ScheduledJobProducer.cs` › `EnqueueDueAsync`). Kullanıcının seçebileceği alt/üst sınırlar pazaryeri ve akışa
  göre değişir (ör. Trendyol Siparişler 60 sn–1 sa; açık kayıt taramaları en geç 6 saat; günlük uzlaştırma 6 sa–3 gün)
  (`ScheduleCadencePolicies.cs` › `SyncCadencePolicy`).
- **Tekrar Payı**: okuma penceresinin geriye taşması; kaçan kayıt güvenliğidir.
- **Jitter** panelde görünmez; kaydederken panel değeri olduğu gibi geri yollar (`IntegrationPages.tsx` › `saveSyncPolicy`;
  değer her bağlantı ve akış için sabit hesaplanır, `ScheduledJobProducer.PolicyCatalog.cs` › `StableJitterSeconds`).
- Kullanıcı Kontrol Sıklığını değiştirip kaydederse akış "kullanıcı tanımlı" olur ve uygulama varsayılanları ona bir daha
  dokunmaz; yalnız aç/kapa yapmak bunu değiştirmez (`ScheduledJobProducer.PolicyCatalog.cs` › `MarksUserDefined`, `ShouldUpgradeToDefault`).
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
| Kategori ve Marka Listeleri (6 sa – 3 gün arası seçilebilir; `ScheduleCadencePolicies.cs` › `SyncCadencePolicy`; Trendyol ve Pazarama marka listesi haftada bir, elle yenileme her an; listeyi belirgin küçülten okuma kabul edilmez, 4 Ara 2026) | 1 gün | 1 gün | 1 gün | 1 gün | 1 gün | — |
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
bir günden uzun engelli kalırsa zile bildirim düşer (`JobFailureAlertContracts.cs` › `JobFailureAlertPolicy`; 7.4).

### 2.4 Pazaryerleri tek tek: neler çekilir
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
  düşük 30'dan öğrenir), %40'ı ön plana ayrılır (`.claude/skills/marketplace-docs/trendyol.md` › "Limits").
- Sipariş: stream `order/sellers/{id}/orders/stream`, istek başı en çok 14 gün, 3 ay geriye, sayfa ≤200; ilk okuma 3 ay,
  sıcak okuma 10 dk örtüşür (`.claude/skills/marketplace-docs/trendyol.md` › "Windows and paging"). Paket durumu: stream her değişikliği getirir; açık paket taraması 30
  dk'lık güvenlik ağı.
- İade: `claims`, `claimItemStatus` başına ayrı imleç; yalnız TR vitrini (`.claude/skills/marketplace-docs/trendyol.md` › "Windows and paging"). **Webhook iade
  taşımaz** (`.claude/skills/marketplace-docs/trendyol.md` › "Job types").
- Soru: varsayılan son 7 gün, istek ≤14 gün, sayfa ≤50.
- Finans: `settlements`, `otherfinancials`, kargo faturası kalemleri; pencere ≤15 gün; ilk okuma 90 gün, 3 gün örtüşme
  (`.claude/skills/marketplace-docs/trendyol.md` › "Windows and paging", "Job types"). Canlı aralık 6 saat.
- Ürün/referans: onaylı ve onaysız ürünler (v2), kategori/marka/özellik/değer listeleri. **Marka için pazaryerine ad
  sorgusu yapılmaz**: içe aktarmada ilanın `brand.id` değeri bağlantıdaki marka eşlemesinden bulunur; yoksa aynı katalog
  anahtarlı panel markası ya da yeni bir panel markası açılıp eşlenir (sahip, 12 Kas 2026;
  `.claude/skills/marketplace-docs/trendyol.md` › "Quirks").
- Kargo/etiket: ortak etiket `common-label` (ZPL); paket işlemleri: tedarik edilemedi, takip bilgisi, kargo firması
  değiştir (paket başına 5 dk'da bir), böl (`.claude/skills/marketplace-docs/trendyol.md` › "Endpoints", "Quirks").

**Hepsiburada** (REST, birden çok sunucu, Basic; `.claude/skills/marketplace-docs/hepsiburada.md`)
- Kota: katalog dakikada 180 **IP başına** (tüm hesaplar paylaşır), sipariş 600, listing 100, soru 60 (`.claude/skills/marketplace-docs/hepsiburada.md` › "Limits").
- Saat: İstanbul yerel saatini ofsetsiz yazar; sorgular da İstanbul saatiyle (`.claude/skills/marketplace-docs/hepsiburada.md` › "Time").
- Sipariş: pencere ≤24 sa, limit ≤100; yalnız açık/paketlenmemiş ve 1 ay içi. Paketler limit ≤10; gönderilen/teslim/
  teslim edilemeyen listeleri en çok 5 dk'da bir. İptal listesi: son gün 15 dk'da bir, 30 gün günde bir
  (`.claude/skills/marketplace-docs/hepsiburada.md` › "Windows and paging"; `ScheduleCadencePolicies.cs` › `HepsiburadaCancellationPolicy`, `HepsiburadaPackagePolicy`).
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

**Trendyol E-Faturam** (fatura sağlayıcı; `.claude/skills/marketplace-docs/efaturam.md`): pazaryeri değildir; okuma akışı, Veri Eşitleme ve Tam
Sıfırlama yok. Kalan kontör okunamaz; yetersiz bakiye yalnız fatura oluştururken hata olarak görünür (`.claude/skills/marketplace-docs/efaturam.md` › "Remaining credit").

### 2.5 Pazaryerine yazma: kapılar
_Son doğrulama: 10 Aralık 2026._

Bir yazma işinin gitmesi için **hepsi** açık olmalı:

1. **Sunucu genel yazma bayrağı** (`FeatureFlags:ExternalWrites`; ekranda yok, kapalıysa kart "Salt-okunur" der,
   `MarketplaceConnectionService.cs` › `WritesEnabled`).
2. **Dış Yazma Ana Anahtarı** (bağlantı başına). Kapatılınca bağlı otomatik akışlar da kapanır ve bekleyen fiyat-stok
   işleri iptal edilir (`MarketplaceConnectionService.cs` › `DisableExternalWriteAutomationAsync`).
3. İşin türüne göre izin: otomatik fiyat/stok için **Fiyat Gönderimleri ve Stok Gönderimleri** birlikte
   (`PriceStockSendPolicies.cs` › `AutomaticPriceStockWriteGate`); kargo/etiket için **Kargo ve Etiket İşlemleri**, iade kararı için **İade
   Kararları** (PttAVM'de **Manuel Dış Yazmalar**).
4. Canlı bağlantı **Bağlı ve Aktif** olmalı; **Bağlı, Aktifleştirilmedi** bağlantı pazaryerine yazmaz
   (`ExternalWriteGate.cs` › `AllowsProductionWrite`).

**Fiyat/stok — otomatik gönderim bütün bağlantılarda açık** (sahip, 30 Kas 2026; öncesinde 30 Eki'den beri kapalıydı).

- (canlı, 2 Ara 2026) 6 pazaryeri bağlantısının hepsinde Fiyat ve Stok Gönderimleri açık; ana anahtar açık.
- Açılırken (yeniden açılırsa da): açıldığı an tüm teklifler "gönderilmiş" sayılır; kapalıyken yapılan değişiklikler geriye dönük **gönderilmez**.
  Açmadan önce pazaryerindeki stok/fiyatı elle düzeltmek gerekir (onay penceresi uyarısı, `integration-helpers.ts` › `automaticWritesBaselineWarning`;
  `PriceStockSendPolicies.cs` › `AutomaticPriceStockWriteGate`).
- **Teklifsiz bağlı beden — panel fiyatı** (sahip kuralı, 18 Kas 2026: "teklif kaydı yoksa panel fiyatı ve stoğuyla
  gönder; Özel Fiyat açıksa kendi fiyatıyla"). Bir bağlantıda otomatik fiyat/stok yazması açılırken, pazaryeri ilanına bağlı
  ama orada teklifi olmayan aktif bedenlere **panel fiyatıyla teklif açılır** (`FollowsPanelPrice = true`, KDV modelden,
  güvenlik stoğu bağlantı varsayılanı) ve açılan teklif de "gönderilmiş" sayılır: **açılışta pazaryerine hiçbir şey
  gitmez**; bedenin bir sonraki stok ya da fiyat gönderiminde stokla birlikte geçerli fiyat da gider. Yazması zaten açık bağlantıda aynı işi Entegrasyonlar ›
  Otomatik Dış Yazmalar altındaki **Eksik Teklifleri Aç** yapar (yalnız sahip/yönetici; denetim kaydı
  `CHANNEL_OFFERS_OPENED_AT_PANEL_PRICE`). Panel satış fiyatı yoksa ya da 0'sa, liste fiyatı satıştan küçükse ya da
  KDV boşsa teklif **açılmaz** ve sayı gösterilir. Altı pazaryerinin hepsinde açılır. Deploy, worker, tarama ve
  migration teklif açmaz (`PanelPriceOffers.cs` › `OpenAsync`, `PanelPriceOfferPolicy.cs` › `OpensOffers`, `AutomaticPriceStockWrites.cs` › `MarkCurrentValuesSentAsync`).
- **Stokla birlikte geçerli fiyat** (sahip kararı, 18 Kas 2026: "stokla beraber fiyatı da gönderelim"): her stok
  gönderiminde (sipariş, elle stok, Excel, iade, uzlaştırma; otomatik ve elle) bütün pazaryerlerinde stokla birlikte o
  pazaryerinin **geçerli fiyatı** da gider. İstisna: **Bekleyen Stok ve Fiyat Gönderimi** ve gece **Stok ve Fiyat
  Kontrolü** (gece turu) ilk kez gidecek fiyatı (pazaryerinin o kod için hiç onaylamadığı fiyat) kendiliğinden göndermez (aşağıda; Bekleyen gönderimde PttAVM hariç). Geçerli fiyat: Özel Fiyat açıksa teklifin kendi fiyatı; değilse kayıtlı panel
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
  yeniden denenir. Shopify gönderimi yarıda kesilirse (iş yine de Başarılı biter) kesilen her kod için bir **gönderilmedi** sorun kaydı
  (`PRICE_INVENTORY_NOT_SENT`) açılır ve kesilen kısım otomatik gönderimde bir saat sonra yeniden gider (sahibin kendi gönderimi hemen);
  kayıt, sonraki bir yanıt o kodun stoğunu geçirince kapanır: fiyat reddedilip yalnız stok yazıldığında (`SHOPIFY_STOCK_ONLY_APPLIED`)
  ve teklif barkodu değiştikten sonra yeni kodla gönderildiğinde de (eski koddaki kayıt teklifine bağlı olduğu için) kapanır
  (`PriceStockService.cs` › `ResolveNotSentIssuesAsync`; `PriceStockSendPolicies.cs` › `AutomaticResendAfter`).
  Gönderilmiş işaretleri kayıtlı teklif fiyatından hesaplanır: yalnız panel fiyatı değişince
  kendiliğinden gönderim olmaz, fiyat bir sonraki stok ya da fiyat gönderimiyle gider. Gönderim günlüğünde önceki
  değerler: aynı kod için onaylanan → yoksa günlükteki son kabul edilen → bilinmiyorsa boş (yanlış göstermek boş
  göstermekten kötü). Yazma açılırken onay penceresi, kapalıyken fiyatı değişmiş ve ilk stok hareketinde fiyatı gidecek
  teklif sayısını gösterir. Risk: pazaryerinde kampanya için elle değiştirilmiş fiyat, o bedenin ilk stok hareketinde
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
  sipariş önce stoktan düşer (`PriceStockSendPolicies.cs` › `OrderFreshnessGatePolicy`). Gönderilemeyenleri Bekleyen Stok ve Fiyat Gönderimi
  yeniden dener.
- **Bekleyen Stok ve Fiyat Gönderimi** (3 Ara 2026; eski Kısa / Orta / Günlük Stok Uzlaştırması tek akışta): 15 dakikada bir,
  imi geride kalan (gönderilemeyen ya da sonucu belirsiz kalan) stok ve fiyatları bir parti olarak yeniden gönderir.
  Pazaryerinden okuma yapmaz, yalnız panelin gönderim imlerine bakar. **İlk kez gidecek fiyatı göndermez**: pazaryerinin o
  kod için hiç onaylamadığı fiyat tutulur, stok tek başına gider (gece çalışmasıyla aynı kural ve aynı fonksiyon:
  `FullStockReconcileRuns.cs` › `FirstEverPrice`; yalnız fiyat taşıyacak satıra uygulanır, Pazarama'da elindeki fiyattan farklıysa).
  **İstisna PttAVM** (sahip, 3 Ara 2026): PttAVM fiyatsız stok almadığı ve stok güvenliği önce geldiği için Bekleyenler gönderimi
  PttAVM'de fiyat tutmaz; ürün bütünüyle, fiyatıyla gider (gece çalışmasının PttAVM kuralı değişmedi). Tutulan fiyatlar
  zilde bağlantı başına tek bildirimle görünür ("N teklifin fiyatı ilk gönderim için onayınızı bekliyor"; aynı küme bir
  daha bildirilmez). Fiyatı tutulan ve stoğu zaten gitmiş satır her turda yeniden gönderilmez (döngü kalkanı). Tutulan fiyat,
  bedenin bir sonraki panel olayında (stok ya da fiyat değişikliği) ya da sahibin elle gönderiminde gider
  (`PriceStockService.cs` › `ReconcileStock`; `TrendyolWriteComposers.cs` › `PriceInventoryComposer`).
- **Stok ve Fiyat Kontrolü (gece turu)** (sahip, 30 Kas – 2 Ara 2026): bağlantının ACTIVE ve taslak olmayan **bütün**
  tekliflerinin stoğunu, imlerine bakmadan, geçerli fiyatla birlikte gönderir; turlar hâlinde (her tur bir
  `STOCK_RECONCILIATION` işi, İşlem Takibi'nde "Stok ve Fiyat Kontrolü Turu") normal fiyat-stok gönderim hattından
  geçer. Veri Eşitleme › Stok ve Fiyat Kontrolü (gece turu) satırından elle başlatılır ya da her gece zamanlanır (İstanbul
  saatiyle 01:10 Trendyol, 01:25 Hepsiburada, 01:40 N11, 01:55 Pazarama, 02:10 PttAVM, 02:25 Shopify). Zamanlanmış
  çalışma ilk kez gidecek fiyatı tutar (stok yalnız gider; PttAVM'de ürün dışarıda kalır) ve fiyat koruması (50 değişiklik
  ya da %30) aşılırsa bütün fiyatları tutup sahibe sorar. Durdur, Devam Et, Çalışmayı Bitir; gönderilemeyen kalırsa
  **Eksik Bitti** ve **Eksikleri Gönder** (`FullStockReconcileRuns.cs` › `FirstEverPrice`; `PriceStockService.FullStockReconcile.cs` › `FullStockChainAsync`; saatler `FullStockReconcileContracts.cs` › `DefaultTime`, koruma `DefaultScheduledPriceChangeLimit`).
- **Saatlik tur** (sahip planı 5 Ara 2026; isteğe bağlı): Stok ve Fiyat Kontrolü satırının Zamanlama'sı Saatte Bir, 2 Saatte Bir ya
  da 4 Saatte Bir seçilirse seçilen saatteki tur günün derin kontrolü olarak kalır, aradakiler **Saatlik Tur**'dur; PttAVM'de stoğu
  okunamadığı için sunucu bunu reddeder. Saatlik tur pazaryerini okur ve panelle karşılaştırır. **Gölge (Yalnız Ölç)** (varsayılan)
  hiçbir şey göndermez, yalnız ne göndereceğini kaydeder; **Yalnız Farkı Gönder** güvenle gidebilecek farkları normal gönderim
  hattından gönderir, ayrı kanıt okuması yapmaz. Okuma bir öncekinden belirgin biçimde az ilan görürse ya da fark sayısı sınırı
  aşarsa (varsayılan: en çok 100 teklif ya da %2, en az 10) hiçbir şey gönderilmez; art arda üç başarısız tur "art arda başarısız"
  sorun kaydı açar. Okuma süresi 10 dk (Hepsiburada 20 dk). **"Aynı" çıkan ilanlar satır olarak yazılmaz**: okuma bunları sayfa başına tek
  kompakt kayıtta tutar (defter, `catalog.marketplace_comparison_same_pages`); ikinci ilan, Pazaryerinde Yok, sayımlar, farkların
  planı ve önceki turun yargısı iki kaynağı birlikte okur. Plan kaydedilip evre okumadan çıkınca defter silinir, yalnız sayısı okumada
  ve çalışmada kalır; Pazaryeri Karşılaştırması'nda o okumanın **Aynı** çipi "yalnız sayısı saklanır" der, satır listelemez. Derin
  (gece) okuma bütün satırları tutar. `MarketplaceSync:FullStockReconcile:Hourly:KeepSameRows=true` eski davranışı (satır olarak
  tutma) geri getirir (`FullStockReconcileHourly.cs` › `DropSameRowsAsync`; `MarketplaceComparisonSameLedger.cs` › `MarketplaceComparisonSameLedger`;
  `HourlyReconcilePolicy.cs` › `HourlyReconcilePolicy`; `marketplace-comparison.ts` › `outcomeChips`).
- **Liste kayması ve "Okunamadı"** (9 Ara 2026): Hepsiburada ilanları sıra numarasıyla sayfalanır (sıralama ya da imleç yok); 8 Aralık'ta
  bir ilan iki kez okunup komşusu hiç okunmadığı için bağlı bir varyant "Pazaryerinde Yok" göründü. Bir okumada aynı
  `hepsiburadaSku` ikinci kez gelirse düşürülür; sıra numarasıyla okunan her pazaryerinde (Hepsiburada, n11, Trendyol, PttAVM) tekrar
  gelen ilan ya da sayfalar arasında değişen toplam, okumanın `ListShifts` sayacına (karşılaştırma okuması kaydında; ekranda sayaç yok) yazılır. Sayı 0'ın üstündeyse
  okumanın görmediği bağlı varyant "Pazaryerinde Yok" değil **Okunamadı** olur ("Okunamadı: pazaryeri listesi okuma sırasında
  kaydı…" notuyla). Planlar onu eskiden Yok'a verdikleri kararla ele alır: derin (gece) tur gönderir (`UNREADABLE_SENT`), saatlik tur
  tutar (`HOURLY_UNREADABLE_HELD`), kanıt okuması kanıtlanmamış sayar. Okumanın hatası boş kalır, ek pazaryeri isteği yapılmaz
  (`MarketplaceComparisonPolicy.cs` › `ListShifted`; `MarketplaceComparisonJob.cs` › `ListShifts`).
- **Trendyol'da ilan barkoddur** (9 Ara 2026): Trendyol tek `variantId` altında 2-53 barkod listeler (canlıda 18 variantId, 198 fazla satır;
  bağlı olan dışındakilerin hepsi panelce bilinmez). Bağlantının barkodundan farklı bir barkodlu ilan artık o varyantın ikinci ilanı
  değil, ayrı ilandır: Karşılaştırma'da **Panelde Eşleşme Yok** görünür (stoğu varsa işaretlenir). Bağlı varyantın satış durumu da kendi
  barkodundan okunur. Gönderimler değişmedi (bağlantının barkoduna gider) (`MarketplaceComparisonJob.cs` › `Match`;
  `ListingSaleStateReads.cs` › `ListingSaleStateReads`).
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

### 2.6 Webhook (anlık bildirim)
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
  webhook'ları yeniden etkinleştirir (`WorkerUpkeepLoops.cs` › `RunWebhookUpkeepAsync`).
- **Webhook'u Kapat**: siparişler zamanlanmış okumayla gelmeye devam eder.
- **Bağlantıyı Pasife Al** (sahip kararı, 13 Kas 2026): **Trendyol ve Shopify**'da açık webhook'u pazaryerinde de kapatır
  (**Webhook'u Kapat**'ın çağrısıyla) ve kapatılan tanımı `PAUSED` olarak saklar; **Bağlantıyı Aktifleştir** webhook'u
  (**Webhook'u Aç**'ın çağrısıyla; Shopify'da aynı imza anahtarıyla) yeniden açar ve etkinleştirme açılışı aradaki siparişleri
  okur. **Hepsiburada**'da kayıt elle yapıldığı için panelden kapatılmaz: pasifken gelen bildirimler işlenmez, bağlantı
  aktifleşince yeniden alınır; pencere bunu söyler (`InstantNotificationService.cs` › `PauseForInactiveConnectionAsync`, `ResumeAfterActivationAsync`;
  `MarketplaceConnectionService.cs` › `ConnectionWebhookAsync`; pencere metni `integration-helpers.ts` › `disconnectDialogDescription`). Kapatma ya da açma pazaryerinde
  başarısız olursa bağlantı değişikliği yine yapılır, ekran notla uyarır ("Webhook'u Kapat/Aç'a basın") ve Worker kaydı
  saatte bir yeniden dener; bağlantı durumu değişirse kayıt kapanır (`InstantNotificationService.cs` › `RetryConnectionWebhooksAsync`; `WorkerUpkeepLoops.cs` › `RunWebhookUpkeepAsync`;
  `MarketplaceConnectionContracts.cs` › `WebhookNotice`).
- **Bağlantıyı Sil** ise silmeden önce Trendyol ve Shopify aboneliğini aynı **Webhook'u Kapat** çağrısıyla kapatır;
  çağrı olmazsa silme yine yapılır ve "webhook kaydını pazaryeri tarafında silin" notu gösterilir; Hepsiburada'da kayıt
  elle yapıldığı için panelden kaldırılamaz, notu aynı şekilde söyler (`OperationalDataMaintenanceService.cs` ›
  `CloseMarketplaceWebhookAsync`; `MarketplaceConnectionContracts.cs` › `WebhookNotice`).

### 2.7 Verileri Sıfırla, Tam Sıfırlama ve Bağlantıyı Sil
_Son doğrulama: 9 Aralık 2026._

Entegrasyonlar'da kart menüsünde iki silme yolu vardır. Bağlantının **ayarları** (stok kuralları, kargo eşleşmeleri,
eşitleme kuralları, depo, fatura kuralları) bir sıfırlamada asla silinmez (10).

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
| Ürünler | Yalnız bu bağlantıdan içe aktarılıp başka bağlantıda kullanılmayanlar; ortak ya da panelde oluşturulan ürün kalır, yalnız bağı gider | Bağlantının ürünleri; başka bağlantıda da bağı olan ürün kalır (`OperationalDataMaintenanceService.cs` › `DeleteProductsAsync`) |
| Kimlik bilgileri, akış ayarları, fatura/konum/stok ayarları, kargo eşleşmeleri, webhook aboneliği | **Korunur** | Silinir; bağlantı listeden kalkar |
| Stok | Siparişlerin düşürdüğü stok geri eklenmez; yeniden çekilen sipariş ikinci kez düşürmez | Silinen siparişlerin stoğu geri eklenmez |
| Pazaryerine/E-Faturam'a yazma | Yok | Yalnız webhook: Trendyol ve Shopify aboneliği kapatılır, olmazsa not gösterilir (2.6); başka yazma yok |
| Açık sorunlar | Bağlantıya/siparişe/faturaya ait açık sorunlar "Çözüldü" yapılır; bekleyen webhook kapatma/açma kayıtları (saatlik bakımın iş listesi) kalır (`OperationalDataMaintenanceService.FullReset.cs` › `DeleteFullResetRecordsAsync`) | — |

- Tam Sıfırlama sonrası: "Otomatik eşitleme açıksa kayıtlar yeniden çekilir" (`ConnectionFullResetPanel.tsx` › `fullResetFinishedFeedback`). Eski
  finans/kargo kayıtları pazaryerinin süre sınırı nedeniyle geri gelmeyebilir; yeniden çekilen siparişler faturasız
  görünür — **aynı siparişe ikinci fatura kesilmemeli** (`ConnectionFullResetPanel.tsx` › `ConnectionFullResetPanel`).
- **Bağlantıyı Sil onay metni** artık bunu söyler: sipariş, iade, fatura, ürün sorusu, eşleştirme ve ayarlar silinir; yalnız
  bu mağazada olan ürünler gider, başka pazaryerinde de olan kalır; finans ve hakediş hareketleri silinmez; kesilmiş mali
  fatura varsa bağlantı silinmez (`IntegrationPages.tsx` › `ReferenceConnectionCard`).
- Bağlantıyı Sil'de ayarların hemen silinmesi bir hata yüzünden yarım kalırsa saatlik temizlik tamamlar
  (`LeftoverSweep.cs` › `ConnectionLeftovers.SweepDeletedConnectionsAsync`).
- Verileri Sıfırla penceresindeki kapsam satırları (Siparişler, Faturalar, Eşleştirmeler, İş Takibi Kayıtları …) yalnız
  silinecek kayıt sayısını gösterir: hepsi seçili ve kilitlidir, alt küme seçilemez (`connection-data-reset.ts` › `connectionFullResetItems`;
  `ConnectionFullResetPanel.tsx` › `ConnectionFullResetPanel`).
- Sistem Ayarları › Veri'de birden çok bağlantı birlikte Tam Sıfırlanabilir (7.2 b).

### 2.8 Trendyol yurt dışı vitrinleri (cross-border)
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

### 2.9 Platform farkları tablosu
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

### 2.10 Platform profili ve pazaryeri kodları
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

### 2.11 Teklif yazma modeli (gölge ve ayna)
_Son doğrulama: 11 Aralık 2026._

**Amaç.** Bir teklifin (kanal teklifi) fiyatının ve stokunun pazaryerine "gönderildi" bilgisi bugün birden çok kayıtta tutulur: teklif satırındaki `LastSent*` alanları, gönderim günlüğü satırları ve sonuçları.
Hangi değerin gönderileceği, neyin yolda olduğu ve neyin onaylandığı sorusu bu kayıtların birlikte okunmasıyla cevaplanır. Teklif yazma modeli bu bilgiyi her teklif için tek satıra
(`inventory.offer_write_states`; `OfferWriteModels.cs` › `OfferWriteState`) indirmeyi hedefler: stok ve fiyat için ayrı birer şerit, her şeritte istenen değer (D), en çok bir gönderimde-olan değer (F) ve onaylanmış değer (C).
Şeridin durum kuralları saf işlevlerdir, veritabanına dokunmaz (`OfferWriteStateMachine.cs`).

**Fazlar.**
- **F0, gölge (kodda, açık):** fiyat/stok hattı kendi kaydını yazdıktan SONRA olanları modele katlar ve hattın "gönderilsin mi" kararını modelin cevabıyla karşılaştırır; farklar `integration.offer_write_shadow_diffs` tablosuna düşer.
  Değişmez: pazaryerine giden yazmalar bayt bayt aynı kalır, hiçbir karar bu satırlardan okunmaz. Gölge çağıranın işlemine dokunmaz (kendi bağlantısı ve işlemi, kısa kilit ve ifade zaman aşımı), arka planda koşar, her hatayı yakalayıp sayar
  (`OfferWriteShadow.cs` › `OfferWriteShadow`; sayaçlar beş dakikada bir bir satır: "Offer write shadow, …"). Anahtar `MarketplaceSync:OfferWriteModel:Shadow` (varsayılan açık, on saniyede bir okunur; kapalıyken hiçbir sorgu çalışmaz).
  Modeli olmayan etkin tekliflerin satırlarını worker her açılışta tamamlar (`OfferWriteStateSeeder.cs`; yarıda kalırsa bir sonraki açılış sürdürür). Ölçüm satırları 14 gün tutulur (`JobRetentionService.cs` › `OfferWriteShadowDiffRetention`).
- **F1, ayna (kodda varsayılan KAPALI; canlıda 10 Aralık 2026 21:06 UTC'den beri AÇIK):** yoklanan cevabın kaydı sırasında modelin "onaylandı" değeri, `LastSent*` ile AYNI işlemde yazılır (`OfferWriteShadow.Mirror.cs`, `OfferWriteMirrorSave.cs` › `OfferWriteMirrorSave`);
  yalnızca arka plan katlamasının sonradan yazması yerine. Hâlâ hiçbir karar modelden okunmaz. Ayna kendi SAVEPOINT'inde, kısa kilit ve toplam 2 sn bütçeyle çalışır; hata, alınamayan kilit ya da başka yazarın oynattığı satır durumunda
  geri alınır, satırlar işaretsiz kalır ve arka plan katlaması eskisi gibi alır, hattın kendi kaydı etkilenmez. Aynanın kendi kaydıyla ayrıştığı şerit `MIRROR_DIVERGED` ölçüm satırıdır.
  Her saat bir tarama, modelin onaylı değeriyle `LastSent*` arasında ayrışan şeritleri etkin tekliflerin tamamında sayar (`OfferWriteMirrorAudit.cs` › `OfferWriteMirrorAuditor`, worker'da, ilk koşu açılıştan 10 dk sonra; günlükte
  "Offer write shadow mirror scan"; ayna açıkken ayrışan şerit varsa WARNING, yoksa bilgi satırı "(the mirror is on)"; ayna kapalıyken her zaman bilgi satırı ve "(the mirror is off: measured only)" notu).
  Taramanın ÜÇÜNCÜ sayısı (11 Aralık 2026, `OfferWriteMirrorAudit.Row` › `StuckUncertain`): durumu `AMBIGUOUS` ya da `UNKNOWN` olan ve 2 saattir yolda işi olmayan şeritler. Model bir duruma giriş
  zamanını tutmadığından yaş; onay, satırın kendisi ve şeridin gönderim günlüğündeki son gönderme ya da cevabından en yenisiyle ölçülür (belirsiz bir cevap günlükte bir satırdır; penceresi dolup bırakılan
  gönderim gönderilişinden, saatler önceden sayılır). Bunların değeri çoğu zaman `LastSent*` ile aynıdır, ilk iki sayı onları görmez; ama model onları "gönderilmeli" sayar, yani F2'de bir kez daha
  gönderilirlerdi. Bu sayı F1 → F2 geçidinin iki sayısından ayrıdır, satırı WARNING'e çıkarmaz ve iki sayının mantığını (dolayısıyla 3 günlük sayacı) değiştirmez. Günlük satırı 10 Aralık'taki satırın
  aynısıdır ("… in N ms" ve varsa ayna notu dahil, bayt bayt; `OfferWriteMirrorAuditor` › `Report`); üçüncü sayı yalnız EN SONA eklenir: `, M lanes stuck uncertain (PLATFORM n, …)`.
  A (aşağıda) yalnız `AMBIGUOUS` şeritleri temizler; `UNKNOWN` şeritler bir sonraki gönderimlerine dek bu sayıda kalabilir, yani sayının sıfıra inmesi beklenmez, kalanlar F2 öncesi tek tek açıklanır.
- **Belirsiz şeritler (`AMBIGUOUS`), 11 Aralık 2026 planı, E ve A seçenekleri; yalnız model satırları, pazaryerine giden yazmalar, `LastSent*` ve gönderim işleri değişmez:**
  - **Aynı değerli çift gönderim belirsizlik değildir (E):** şeritte tek bir başka gönderim yoldayken aynı değeri (stokta aynı sayı; fiyatta aynı satış VE liste fiyatı; ondalık yazımı fark etmez) taşıyan yeni gönderim
    `DUPLICATE` evresiyle yazılır (`OfferWriteStateMachine` › `Submit`): hangisi son inerse pazaryeri aynı değeri tutar, bu yüzden sonucu `CONFIRMED` olur (`Applied`). Eski gönderim unutulmaz (`OverlapPending`):
    ondan sonra farklı bir değer giderse o yine örtüşmedir. Farklı değerli örtüşme, zaten bekleyen bir örtüşmenin üstüne gelen üçüncü gönderim ve karşılaştırılamayan değer (son bir günde birden çok para
    birimiyle giden fiyat; bilinmeyen bilinmeyen kalır) eskisi gibi `AMBIGUOUS` bırakır. `SHADOW_INFLIGHT_OVERLAP` satırı yazılmaya devam eder, ayrıntısında `sameValue` vardır. Gerekçe: 11 Aralık ölçümünde
    son 7 günün 51 örtüşmesinin 51'i aynı değerliydi (zamanlanmış uzlaştırma sürerken elle stok değişikliği).
  - **Derin gece okuması belirsizliği kaldırır (A; K4'ün dar hali):** yalnız derin gece koşusunun okuması (`FullStockReconcileNightly` › `PlanFromReadAsync`; saatlik döngü DEĞİL) okumanın başlangıç zamanını
    geçirir; `AMBIGUOUS` bir şeridi okuma, onaylı değerin aynısını onaylandığı adreste gördüyse, okuma şeridin son gönderiminin (gönderim günlüğündeki son gönderme ya da cevap; cevabı gelmemiş ya da modele
    katlanmamış gönderim varsa hiç) bitmesinden en az 15 dakika SONRA başladıysa (`ReadAfterSendMargin`: pazaryerinin okuma API'si gecikmeli ya da önbellekten cevap verebilir, payın içinde kalan
    şerit `AMBIGUOUS` kalır ve sonraki gece yeniden denenir) ve yolda iş yoksa şerit `OBSERVED` olur (`OfferWriteStateMachine` › `VerifiedByRead`, `OfferWriteShadow.ReadVerify.cs`). Değer, sürüm, kod
    ve zaman yazılmaz; `UNKNOWN` ve `NONE` şeritlere dokunulmaz; tek varyantlı olmayan (ikinci ilan) ya da okunamayan hücreler bir şey kanıtlamaz. Her karar bir ölçüm satırıdır
    (`AMBIGUOUS_VS_OBSERVED`, koşu ve şerit başına bir satır: `VERIFIED` ya da `DIFFERENT`); `DIFFERENT` şerit `AMBIGUOUS` kalır ve F2 öncesi tek tek açıklanacak gerçek farktır.
    Gerekçe: canlıdaki belirsiz şeritlerin hepsinde panel = onaylı = `LastSent*` ve okumalar fark görmemişti; bu geçişle o şeritler bir sonraki derin gece okumasında kendiliğinden kalkar, tek seferlik veri
    değişikliği ya da migration gerekmez.
- **F2 ve sonrası (plan, kodda YOK):** F2'de okuyucular (gönderim kararı) modele taşınır; ondan sonra eski kayıtların sadeleşmesi ayrı bir iştir. Bunlar gönderim davranışını değiştirir; ayrı işler olarak planlanır ve her biri sahibin onayıyla başlar.

**Anahtar `MarketplaceSync:OfferWriteModel:Mirror`:** kodda varsayılan KAPALI (`appsettings.json` dosyalarında satırı yoktur); canlıda sahibin yapılandırma adımıyla 10 Aralık 2026 21:06 UTC'den beri AÇIKTIR. Aşağıdaki "kapalıyken" cümleleri varsayılan ve test içindir, canlıdaki durum için "açıkken" cümleleri geçerlidir. Kapalıyken yoklanan cevabın kaydı düz `SaveChangesAsync`'tir, tek bir ek ifade çalışmaz ve modeli yalnız
F0'ın arka plan katlaması yazar; yani yol, ayna koduna hiç girilmemiş gibi, eski haliyle çalışır. Açıkken kayıt, açık bir işlem içinde yapılır (çağıranın işlemi yoksa burada açılır): ayna katlar, sonra tek commit olur.
Anahtarı açmak ya da kapatmak bir yapılandırma adımıdır ve sahibe aittir: canlıda `production.env` içindeki `MARKETPLACEHUB_OFFER_WRITE_MIRROR` satırı (compose bunu `deploy/compose/compose.production.yaml` ile kapsayıcıya geçirir) ve ardından worker kapsayıcısının yeniden OLUŞTURULMASI: Deploy iş akışının `redeploy` girdisiyle yeniden yayın ya da sunucuda `docker compose up -d`. Kod anahtarı on saniyede bir yeniden okur, ama ortam değişkenleri yalnız kapsayıcı oluşturulurken alınır ve süreç başlarken okunur; düz bir `docker restart` eski ortamla açılır, değişikliğin etkisi görülmez. Ayna anahtarı yalnız gölge açıkken işler (gölge kapalıysa ayna da çalışmaz).
Kapalıyken saatlik tarama sıfırdan büyük ayrışma bildirebilir: bu beklenendir (modeli yalnız arka plan katlaması yazıyor ve `LastSent*`'ın öteki yazarları, ör. içe aktarma, panel fiyatı, B kararının başlangıç değeri ve adresi değişen teklifin sıfırlanması, modele sonraki katlamada ulaşır), yalnız ölçülür.

**Çıkış koşulu (gölge ve ayna ne zaman silinir ya da mezun olur).** Bunlar ölçüm kodudur ve sonsuza dek kalmaz; ancak her geçiş sahibin kararıdır, çünkü ayna açılması ve F2 yazma davranışını değiştirir:
1. **Aynayı açma (F0 → F1):** gölgenin `offer_write_shadow_diffs` tablosunda 3 gün boyunca açıklanamayan fark çıkmamış olması (ölçüm satırlarının 14 günlük tutulması bu yargı içindir). Karar: sahip.
2. **F1 → F2 geçidi:** ayna açıkken saatlik taramanın iki sayısının (stok ve fiyat ayrışması) ardışık en az 3 gün 0 kalması ya da kalan her teklifin tek tek açıklanması, ve aynı aralıkta `MIRROR_DIVERGED` satırı çıkmaması.
   Ölçüm canlıda salt okunur SQL'le yapılır (`/prod-sql`; tarama sorgusu `OfferWriteMirrorAudit.cs` › `Sql`). Karar: sahip; F2'yi başlatmak da onun onayıyla olur.
3. **Silinme:** F2 canlıda doğrulanıp okuyucular modele geçtikten sonra gölge (`OfferWriteShadow`), ayna, `OfferWriteMirrorAuditor` ve ölçüm tablosu silinir; o zamana dek gölge açık kalır; ayna kodda kapalı varsayılır, canlıda açıktır.
   Eşiklerin kendisini (3 gün sıfır fark) bir test ölçmez, geçiş kararı sahibindedir; ama ölçüm kodunun unutulmasını bir test engeller: `ShadowCodeRegistryArchitectureTests` bu ailenin (gölge ve ayna) gözden geçirme tarihini ve satır tavanını tek tabloda tutar; tarih geçince 7 gün uyarı verir, sonra test düşer (ya sonraki faza geçilir ya tarih gerekçesiyle ileri alınır), satır sayısı tavanı aşamaz ve `Shadow`/`Mirror` adlı kayıtsız yeni bir kaynak dosyası kabul edilmez.
- **Bilinen eksik (11 Aralık 2026 ölçümü; 13 Aralık itibarıyla kapandı):** bir şeritte çakışan gönderimler (zamanlanmış bir uzlaştırma sürerken aynı şeride gelen elle stok değişiklikleri) şeridi `AMBIGUOUS` bırakır ve şerit kendiliğinden
  "güvenilir"e dönmez; değer eşit ve `LastSent*` ile uyumlu olduğundan saatlik tarama bunu ayrışma saymaz (0 görür), ama model bu şeridi "güvenilmez, gönderilmeli" sayar (`OfferWriteStateMachine.cs` › `NeedsSend`).
  11 Aralık ölçümünde 39 teklifte (Trendyol, Shopify, Pazarama) böyle şerit vardı; F2'de bunlar gereksiz yeniden gönderilirdi.
  Giderilişi yukarıdaki "Belirsiz şeritler" maddesidir: yenileri aynı değerli çift gönderimden doğmaz, mevcutlar ilk derin gece okumasında kalkar; kalanlar taramanın üçüncü sayısında görünür.
  **Bugünkü durum (13 Aralık 2026 ölçümü):** canlıda 12 Aralık 21:42 UTC'den beri `AMBIGUOUS` şerit 0'dır (derin okuma 56 şeridin 56'sını doğruladı; 13 Aralık 21:13 UTC'de 19.021 teklifte stok ve fiyat şeridi
  `AMBIGUOUS` 0). Çıkış koşulundaki "kalan her teklifin tek tek açıklanması" kalemi bugün boştur; yeni belirsiz şerit çıkarsa taramanın üçüncü sayısında görünür.
- **F2, ilk dilim (sahip onayı 13 Aralık 2026, önce Trendyol):** anahtar `MarketplaceSync:OfferWriteModel:DecideFrom:<PLATFORM>` (`MODEL` ya da `LEGACY`; satırı yoksa `LEGACY`, kodda varsayılan KAPALI). Yalnız gölge ve ayna açıkken işler; bu dilimde yalnız Trendyol'un otomatik yapımları (anlık gönderim ve 15 dakikalık tarama; panelden gönderim ve SUBMIT yeniden yapımı değil) okur.
  Açıkken her teklifin "stok/fiyat gönderilsin mi" kararı modelden (`OfferWriteDecision.cs`, `OfferWriteModelDecider.cs`) gelir, ama yalnız eski kararla aynıysa; ayrışırsa ya da model satırı okunamazsa o teklif için eski karar kullanılır ve neden `MODEL_DECISION` satırına yazılır. Tek istisna: pazaryeri kodu olmayan teklif hiç gönderilmez (`NeedsSend`).
  Yani bu dilimde giden değerler ve alanlar eski yolla bayt bayt aynıdır; sayaçlar worker günlüğünde "Offer write model decisions" satırındadır. Açmak ve kapatmak (geri dönüş dahil) canlıda sahibin onayladığı bir sunucu adımıdır: `production.env` içinde `MARKETPLACEHUB_OFFER_WRITE_DECIDE_FROM_<PLATFORM>=MODEL` (boş ya da yok: `LEGACY`; compose altı platformun değişkenini `deploy/compose/compose.production.yaml` ile geçirir) ve worker kapsayıcısının yeniden OLUŞTURULMASI (Deploy iş akışının `redeploy` girdisiyle yeniden yayın ya da `docker compose up -d`); ortam değişkenleri yalnız kapsayıcı oluşturulurken alınır, düz bir `docker restart` eski ortamı korur.
  F3 notu: anahtar ve karar okuması bugün gölge ailesindeki `OfferWriteShadow.Decision.cs` içindedir; F3 gölge ailesini silmeden önce bunlar kalıcı bir yere taşınmalıdır.
- **F2, 2. dilim (kabul anahtarı):** `MarketplaceSync:OfferWriteModel:Accept:<PLATFORM>` (canlıda `MARKETPLACEHUB_OFFER_WRITE_ACCEPT_<PLATFORM>`; boş ya da yok: hiçbir neden kabul edilmez, bugünkü davranış). Modelden karar veren bir platformda, eski yolun göndereceği ama modelin "gerek yok" dediği şerit, nedeni bu listedeyse gönderilmez ve settle edilmez (işaretleri bekler kalır).
  Kabul edilebilen yalnız iki neden vardır (`OfferWriteDecision.AcceptableReasons`): `IN_FLIGHT_CARRIES_VALUE` (aynı değer hâlâ sürmekte olan bir işte yolda; işi biten gönderim yolda sayılmaz) ve `VALUE_ALREADY_CONFIRMED` (yalnız FİYAT şeridinde; stok şeridi her durumda gönderilir, çünkü onaylı değer bizim son uygulanan gönderimimizdir, pazaryerinin bugünkü değeri değil: pazaryerinin kendi stok değişikliği onaylı değere hiç yansımaz; değeri pazaryeri modele kendisi onayladı; `LastSent*`'tan tohumlanmış `LEGACY` değer `VALUE_EQUALS_LEGACY` sayılır ve kabul edilmez). Listedeki başka her ad yok sayılır ve worker başlarken uyarıyla adı verilir.
  Hiçbir neden şu tekliflerde kabul edilmez: yeniden gönderim (gece/saatlik uzlaştırmanın düzeltmesi, panelden yeniden gönder; bütün yapımlarda), model satırı okunamayan ya da olmayan, kodsuz, ilk fiyatı (`FirstEverPrice`), sahibin ya da yapımın tuttuğu fiyatı, Trendyol'un reddettiği fiyatı olan. Sayaç: "Offer write model decisions" satırının sonundaki "left out by an accepted reason"; her biri bir `MODEL_DECISION` satırı (`ACCEPTED:` önekli, `skippedStock`/`skippedPrice`). Değiştirmek, `production.env` satırı ve kapsayıcının yeniden oluşturulmasıdır (sahip adımı).
  Aynı dilimde yalnız ölçüm (karar değişmez): iş düzeyi tekrar kurallarının (`HoldsDedupKey`, `AutomaticSendMayRetire`, `DecideFollowUp`, `FollowUpStandsForTheValues`) ve gece/saatlik uzlaştırmanın fark kararının model karşılığı `OfferWriteShadow.Repeats.cs` içinde hesaplanır; ayrışmalar `MODEL_REPEAT_RULE` ve `MODEL_RECONCILE` satırlarıdır.
- **F2, 3. dilim (öteki beş platform):** n11, Pazarama, PTT AVM, Hepsiburada ve Shopify yapımları da aynı kuralla modelden karar verir (`DecideFrom:<PLATFORM>`, varsayılan kapalı): bunlarda satır bütün olarak gider, bu yüzden karar satır düzeyindedir (`OfferWriteModelDecider.LineDue`); yalnız işaretleri güncel olmayan teklif sorulur. Saatlik tarama satırının sonunda "N offers without a code (PLATFORM n, …)" sayısı, pazaryeri kodu olmayan ("Kod Yok") etkin teklifleri gösterir; model bunları hiç göndermez.
- **Bilinen sınırlama:** `OfferWriteShadow` süreç başına statik bir tekildir (`Current`; testte `Use` ile bir akış için değiştirilir), kodun geri kalanındaki bağımlılık enjeksiyonu düzeninden ayrıdır.

### 2.12 Kiracı filtresi gölgesi
_Son doğrulama: 11 Aralık 2026._

**Amaç.** Kiracı yalıtımı bugün her sorgunun elle yazılmış `TenantId ==` koşuluna dayanır (kaynakta binlerce yer; EF'te global sorgu filtresi yok). Gölge (ARC-011 F1; `TenantFilterShadow.cs` › `TenantFilterShadow`) bu koşulu unutulmuş sorguyu ölçer: hiçbir sorguyu değiştirmez ya da reddetmez, hiçbir sonucu etkilemez. EF bir sorguyu derlemeye başlarken ifade ağacını okur (`TenantFilterAnalyzer.cs` › `TenantFilterAnalyzer`) ve zincirinde `TenantId` koşulu olmayan kiracılı kökü sayar. Sorgu biçimi başına bir kez çalışır (EF biçimi önbelleğe alır): çalıştırma başına maliyet sıfır, biçim başına yaklaşık 16 µs.

**Ne loglanır.** Yalnız varlık adı ve sorguyu yazan yöntem (yığından); sorgu metni, parametre ya da satır asla. Her (varlık, yöntem) çifti `TenantFilterShadowKnownPaths` listesine göre SINIFLANIR (karar değişmez: hiçbir sorgu değişmez ya da reddedilmez): listedeki **bilinen** çift yalnız sayılır (ilk görüldüğünde Debug düzeyinde bir satır, uyarı yok); listede olmayan **bilinmeyen** çift için ilk görüldüğünde bir uyarı ("Tenant filter shadow: a query on …"), dakikada en çok 30. Beş dakikada bir (değişmişse; değişmese bile en az saatte bir, böylece saatlerce satır yoksa "gölge çalışmıyor" demektir, "hiçbir şey görmedi" değil) ve kapanışta **"Tenant filter shadow"** özet satırı (Information; günlük yapılandırması bu kategoride Information'ı kesmez, `ProductionLogLevelsShadowArchitectureTests` bunu pinler; yeni başlamış bir kapsayıcının günlüğünde ilk satır başlangıçtan en geç 5 dakika sonra gelir, öncekilerin satırları `journal` içindedir, kapanış satırı eski kapsayıcıdadır); alanları: kaç sorgu biçimi derlendi, kaçı `TenantId` koşulsuz (parantez içinde `N known, M unknown`), adlandırılmış tüm-kiracı okuması sayısı, `failed` (hata), açılıştan beri aynı üç sayı ve çift sayısı (`pairs, K of them unknown`), toplam analiz süresi ve **`unknown pairs:`** sonrası bilinmeyen çiftlerin adları (en çok 40; yoksa `none`). Örnek: `Tenant filter shadow, last 5 minutes: 3 query shapes compiled, 3 without a TenantId condition (3 known, 0 unknown), 0 named all-tenants reads, 0 failed; since start 95 unfiltered shapes (95 known, 0 unknown) in 77 (entity, caller) pairs, 0 of them unknown, analysis 66689 microseconds in total; unknown pairs: none`. Sayaçlar ve loglar sabit alanlıdır (etiketli metrik yok; çift adları yalnız listelenen en çok 40 ad ve ilk uyarıda geçer). Gözlem: `/prod-logs logs api --since 24h --grep "Tenant filter shadow"` (worker için aynısı). Anahtar `Database:TenantFilterShadow:Enabled` (varsayılan açık; kapatma ve dağıtım adımı `docs/CI-CD-DEPLOY.md`; kapalıyken araya hiçbir dinleyici eklenmez).

**Meşru kiracısız yollar.** Bütün kiracıları gezen döngüler, süpürmeler, bakım geçişleri, kiracıyı bulan aramalar (oturum, webhook adresi) ve kiracı süzgeçli ebeveyne id ile bağlı okumalar üretim kodunda, tek kaynak olan `TenantFilterShadowKnownPaths.cs` içinde (kategori + gerekçe; donmuş, değişmez, O(1) arama) listelidir; canlı kayıt ve testler aynı listeyle hüküm verir. Listeye giriş eklemek gerekçe ister (mimari test boş ya da kısa gerekçeyi, aynı anahtarın iki kez yazılmasını, modelde olmayan varlığı ve artık var olmayan çağıran yöntemi reddeder); önce sorgu bakılır, kayıp kiracı koşulu hatadır, kasıtlı yol gerekçesiyle eklenir. `TenantScope.AllTenants("neden")` tüm-kiracı okumasını kodda adlandırmak içindir. Varlık envanteri `TenantEntityInventory.txt` dosyasında sabittir (`TenantEntityInventoryTests`): yeni ya da `TenantId`'si değişen varlık envantere girmeden test geçmez.

**Çıkış koşulu.** Gölge ölçüm kodudur. Canlıda 3 gün boyunca "bilinmeyen süzgeçsiz çift" (listede olmayan varlık + yöntem) 0 görülürse sıradaki faz F2'dir: varlık varlık `HasQueryFilter` (önce ortam kiracı kapsamı ve uyuşmazlık teşhisi, sonra en az riskli varlıklar), ardından F3: elle koşulların dosya dosya kaldırılması. F2 ve F3 sahibin onayıyla başlar; bu iş yalnız F0-F1'dir. Gözden geçirme tarihi ve satır tavanı `ShadowCodeRegistryArchitectureTests` tablosundadır (tarih geçince 7 gün uyarı verir, sonra test düşer; sıradaki faza geçilir ya da tarih gerekçesiyle ileri alınır). Sayı özet satırından okunur: api ve worker için ayrı ayrı `unknown` sayısı (satırın `since start` kısmındaki ikinci sayı, `unknown pairs:` listesi) 3 gün boyunca 0 olmalı; her yeniden başlatma sayacı sıfırlar, bu yüzden bakılacak satır her süreçte kapanıştaki (`at shutdown`) ve son beş dakikalık satırdır; uyarı satırı ("a query on …") gelirse tek tek incelenir ve saat 3 güne yeniden başlar.

**Kör noktalar ("0 fark" bunlar için kanıt DEĞİLDİR).**
- `TenantId` geçen her koşul süzgeç sayılır, koşulun türüne bakılmaz: `x.TenantId != t` ya da `a || x.TenantId == t` gibi bir koşul gerçekte süzmediği hâlde "süzülmüş" sayılır.
- Gezinti özellikleri, `Include`, `SelectMany` ve projeksiyon alt sorgularındaki kiracılı varlıklar kök sayılmaz; yalnız `DbSet` kökleri ve onların zincirleri görülür.
- `FromSql` metninde yalnız "TenantId" sözcüğü aranır: sözcük geçiyorsa (yalnız seçilen sütun olsa bile) süzülmüş sayılır.
- `Database.ExecuteSql*` ve `SqlQuery` ile giden ham SQL (kaynakta yüzü aşkın yer) hiç görülmez.
- Liste anahtarı `Varlık@Tür.Yöntem` olduğundan, bilinen bir yöntemde aynı varlığa SONRADAN eklenen süzgeçsiz bir sorgu da "bilinen" sayılır ve görünmez olur: bilinen bir yönteme sorgu ekleyen değişiklik incelemede ayrıca bakılır. Çağıran adı yığındaki EN İÇ uygulama çerçevesidir; bu yüzden yardımcı yöntemler (ör. `ProductModelLinks.DeleteModelsWithoutCardsAsync`, `FailedJobSweep.PagesAsync`) gerçek çağıranın yerine geçer, yerel fonksiyon ve lambda adları (asenkron lambda dahil; 13 Aralık 2026 düzeltmesine dek bunların adı başında açılı ayraçla kalıyor ve listeye yazılamıyordu) içeren yönteme indirgenir, aşırı yüklemeler tek anahtardır. Bu yüzden listedeki bir yöntemin lambdası ya da yerel fonksiyonu içine eklenen sorgu o yöntemin girdisiyle örtülür ve incelemede yönteme eklenmiş yeni bir sorgu gibi bakılmalıdır (ör. `OfferWriteStateSeeder.RunAsync` içindeki yerel fonksiyon, `ProductMediaRenditionBackfill.RunAsync` lambdası, `ScheduledJobProducer` içinde `ScheduledPolicyIsolation.TryAsync`'e verilen lambdalar).
- Mimari test ölü girişi yalnız "yöntem hâlâ var mı" düzeyinde yakalar: yöntem duruyor ama o varlığı artık sorgulamıyorsa giriş listede kalır.
- Bilinen çift yalnız Debug düzeyinde bir kez yazılır (üretimde görünmez); beş dakikalık özet yalnız bilinmeyen çiftleri adlarıyla listeler.
- Gölge sorgu biçimini derlenirken ölçer: aynı biçimin ikinci çalışması sayılmaz ve yalnız canlıda ya da testte gerçekten çalışan yollar görülür; hiç çalışmayan bir yol hakkında bir şey söylemez.

### 2.13 Ortak referans deposu (ARC-010, faz 1)
_Son doğrulama: 14 Aralık 2026._

**Amaç.** Marka listesi, kategori ağacı, kategori alanları ve alan değerleri pazaryerinin herkese açık kataloğudur; bugün her bağlantı için ayrı tutulur (`integration.reference_items`, canlıda ~1 milyon satır, 1 GB). Ortak depo (`SharedReferenceModels.cs` › `SharedReferenceList`, `SharedReferenceItem`; tablolar `integration.shared_reference_lists` ve `integration.shared_reference_items`) aynı listeyi pazaryeri başına bir kez tutar. Anahtar: platform + ortam (Canlı / Test) + bölge (bugün hep boş: listeler vitrinsiz okunur) + tür + kapsam (alan listesinde kategori, değer listesinde "kategori/alan"). Kiracı ve bağlantı sütunu yoktur: kiracısız ortak veridir (`TenantEntityInventory.txt`: `global`). Shopify'ın "kategorileri" mağazanın kendi ürün tipleridir (kullanıcının Eşleştirmeler'de yazdıkları dahil), ortak depoya **alınmaz** (`SharedReferenceStore.cs` › `SharedReferenceScopes`).

**Faz 1 uykuda gelir (14 Aralık 2026).** Tablolar migration'la açılır ama boş kalır: kopya da karşılaştırma da kodda varsayılan **kapalıdır**. Kapalıyken referans işleri ortak depo yokmuş gibi çalışır: tek ek sorgu, kayıt noktası, kilit ya da yeni tablolara okuma yoktur (`SharedReferenceStorePostgreSqlTests` üç yazma yolunda sorgu izleyerek kanıtlar). Açmak: sunucuda `deploy/secrets/production.env` içine `MARKETPLACEHUB_SHARED_REFERENCE_WRITES=true` (karşılaştırma için `MARKETPLACEHUB_SHARED_REFERENCE_VERIFY=true`) ve yeniden deploy; compose boş geçirir, boş ya da okunamayan değer kapalıdır, yalnız `true` açar (`SharedReferenceStore.cs` › `IsOn`). **Bugün açmanın bedeli** (canlı, 14 Ara): her pazaryerinde tek bağlantı, tek kiracı olduğundan hiçbir şey kazandırmaz; ortak tablolar ~400 MB yığın + ~60–80 MB anahtar (~480 MB) ekler, her yedek bu kadar uzar (bugün `reference_items`'ın dökümü zaten yedeğin en uzun adımı, ortalama 5,7 s) ve haftalık Trendyol marka işine ilk seferde ~824 bin satırlık tek bir ekleme (tahmini 10–30 s, aynı işlem içinde) girer; sonraki okumalarda yalnız fark yazılır. **Ne zaman öder:** aynı pazaryerinin ikinci bağlantısı ya da ikinci kiracı geldiğinde (aynı ~1 GB'lık liste bir daha yazılmaz) ve faz 3–5 eski kopyaları kaldırdığında; o zamana kadar kapalı kalır.

**Açıkken ne olur.** Bir referans okuması listeyi bağlantıya bugünkü gibi yazdıktan sonra, aynı işlemde, bağlantının güncel listesi ortak listeye fark olarak kopyalanır (`SharedReferenceStore.cs` › `CopyAsync`): içerik karması ve kayıt sayısı aynıysa hiçbir şey yazılmaz; değilse ortak liste satırı kilitlenir, kaybolan kayıt silinir, değişen güncellenir, yeni eklenir ve kayıt sayısı denetlenir. Kopya bir kayıt noktası (savepoint) içinde çalışır: hata verirse yalnız kopya geri alınır, uyarı yazılır ("Shared reference store: the copy failed …"), okuma, bağlantının listesi ve eşlemeler hiç değişmez. Ortak depo **hiçbir karar için okunmaz**; eşleme satırlarına dokunulmaz; marka/kategori eşlemesi yine yalnız kullanıcınındır. Sıfırlamalar ve bağlantı silme ortak depoyu silmez (`PanelFactoryResetInventory.cs`: Keep). Anahtar `References:SharedStore:Writes` (kodda varsayılan kapalı; `docs/RUNBOOK-GERI-ALMA.md` §14).

**Karşılaştırma.** `SharedReferenceVerifier.cs` › `SharedReferenceVerifier` her bağlantının güncel listesini ortak listeyle kayıt kayıt (SortOrder dışındaki bütün içerik sütunları) karşılaştırır: eşit, depoda henüz yok (o liste depo kurulduktan beri yeniden okunmadı; alan ve değer listeleri isteğe bağlı okunur) ya da farklı (yalnız bağlantıda / yalnız depoda kaç kayıt). Worker'da günde bir kez çalışır, yalnız `References:SharedStore:Verify` açıkken (varsayılan ve üretimde **kapalı**). Satır: `Shared reference verifier: N connection lists compared, E equal, M not in the store yet, D different`; fark varsa uyarı ve liste başına bir satır (en çok 20). Gözlem: `/prod-logs logs worker --since 24h --grep "Shared reference"`.

**Çıkış koşulu ve sonraki fazlar.** Karşılaştırma ölçüm kodudur (`ShadowCodeRegistryArchitectureTests`, aile `shared-reference-store`). Verify açıkken 7 gün boyunca 0 farklı liste ve depo kurulduktan sonra okunan her liste eşit olunca: faz 2 (yeniden okunmamış listelerin tek seferlik doldurulması), faz 3 (okuyucular tür tür ortak depoya; önce markalar, arama için EXPLAIN; yayın besteleyicilerinin golden'ları bayt bayt aynı; sahip onayı), faz 4 (bağlantı başına yazımın durması; saklama ve sıfırlama yeni kurala), faz 5 (eski tabloların kaldırılması; geri alınamaz, sahip "tamam"ı). Bugün her pazaryerinde tek bağlantı olduğundan depo bugün yer kazandırmaz (aksine kopya kadar yer tutar); değeri ikinci bağlantı ya da kiracıda aynı listenin bir daha yazılmamasıdır.

---

## 3. Katalog ve Ürünler

> (canlı, 12 Kas 2026) `catalog.products`, `catalog.product_variants`, etkin marka ve etkin yaprak kategori sayısı **0**:
> panel kataloğu boş. Aşağıdaki kurallar koddan okundu, canlı veriyle sınanamadı.

Sık geçen dosyalar: `ProductEditorPages.tsx` (ürün düzenleyici), `ProductsPage.tsx` (liste), `MappingPages.tsx`
(Eşleştirmeler), `CatalogService.cs`, `CatalogImportService.ProductImport.cs` (içe aktarma işleri), `MarketplaceSalesService.cs`.

### 3.1 Model, renk kartı, varyant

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

- **Okuma** (D5 B2a, 27 Kas 2026): ekranlar, raporlar, faturalar, Excel ve pazaryeri gönderimleri kartı ve varyantı
  `EffectiveCatalog` üzerinden okur. **Yedi alan yalnız modelden** gelir: açıklama, KDV oranı, KDV dahil mi, desi (bütün renk
  ve bedenler için tek değer; bedene özel desi yok), teslimat süresi, garanti, marka, kategori (`EffectiveCatalog.Products`,
  `EffectiveCatalog.Variants`). **Ad kartta kalır**: her renk kartı kendi adını taşır (pazaryerlerindeki adlar bunlardır);
  hiçbir okuyucu adı modelden türetmez, modelin adı bir kartın adının üstüne yazılmaz. Modelinde desi yoksa varyant kendi
  desisini gösterir; modele bağlı olmayan kart (B1 ile canlıda yok) kendi sütunlarını okur. Fatura modelin KDV'siyle kesilir; modelin KDV'si
  bilinmiyorsa fatura durur.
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
  yazılır). Yalnız modelde henüz olmayan (bilinmeyen) bir değeri doldurabilir. Fark yalnız **KDV** içinse
  `PRODUCT_MODEL_VALUES_DIFFER` uyarısı açılır (model, renk, iki değer; fatura modelin KDV'siyle kesilir); ad, açıklama, desi,
  kategori, garanti, teslimat ve marka farkı uyarı açmaz. Boş ya da bilinmeyen gelen değer fark sayılmaz.
- **Yeni model** değerlerini **ilk getirilen karttan** alır; o kartın bilmediği alan, onu bilen sonraki karttan gelir; oylama
  yapılmaz. Sıra belirlidir: daha önce çekilmiş kartlar önce (oluşturma zamanı), sonra bu çekimde pazaryerinin gönderdiği
  sayfa/satır sırası, sonra renk anahtarı, dış kimlik ve kart kimliği; aynı katalog sıfırdan iki kez çekilirse aynı model
  oluşur (`ProductModelLinks.cs` › `FirstBroughtIn`; `ProductModelValues.cs` › `ModelDesi`).
- **Otomatik yollar** (deploy yenilemesi, Worker açılış geçişi, gece model taraması) bu sekiz alanın hiçbirini yazmaz ve
  pazaryeri bağlarını işaretlemez. Kart kopyaları yazılmadığı ve okunmadığı için kopya-model farkı aranmaz ve uyarı açılmaz
  (eski `ReportGapsAsync` 29 Kas 2026'da kaldırıldı; daha önce açılmış `product-model-gap:` uyarısını gece taraması kapatır);
  renklerin kategori özellikleri farklıysa uyarı açılmaz, yalnız loglarda sayılır.
- **Eşzamanlı kayıt**: model alanı veren kayıt, kart yazmadan önce ilgili model satırlarını kimlik sırasıyla kilitler; iki
  kardeş renk kaydı sırayla çalışır. Yine de kilitlenme (deadlock) olursa Toplu Değer Ata ve Excel modeli "İşlem sırasında başka
  bir kayıtla değişti" diye atlar, pazaryeri çekimi modeli yeniden dener (`ProductModelLinkCapture.cs` › `LockPendingModelsAsync`; `CatalogImportService.ProductImport.cs` › `retryModel`). Model satırını bekleyen kayıt en çok 30 sn bekler
  (55P03); editör (Yeni Ürün dahil) ve diğer API yolları bunu `SAVE_CONFLICT_RETRY` 409 "Tekrar deneyin" diye yanıtlar, 500 değil
  (`ProductEditorRules.SaveConflict`, `ApiExceptionHandler`).
- **Model alanları yalnız modelde** (D5 C birinci sürüm, sahip kararı 29 Kas 2026 "Yeniden yaz, sil"): kartın açıklama,
  kategori, KDV oranı/dahil, garanti ve teslimat sütunları EF'de eşlenmez (veritabanında durur, ikinci sürümde düşer); varyantın
  desi sütunu da eşlenmez (2a): desi yalnız modelindir, desisi olmayan model "bilinmiyor" (null, asla 0) okunur. Ad ve marka kartta yazılmaya devam eder (ad rengin kendi adı, marka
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

**Model kaydı aşamaları (KATALOG-14)**: D1–D4, D5 A, D5 B1, B2a (okuyucular modelde), B2b (kopyalar yazılmaz) ve C'nin
birinci sürümü (yazma kanalı modele, kart sütunları eşlenmez) tamam. Kalan: C'nin ikinci sürümü, sütunları düşüren migration
(korumalı: veri kaybedecekse çalışmaz). Düşürmeden sonra geri dönüş veritabanı yedeği + önceki sürümdür (`RUNBOOK-GERI-ALMA.md`
bölüm 12).
**B1 (her kartın bir modeli var)**: kart kodlu ise markasının o koddaki modeline, kodsuzsa (taslak dahil) kendi modeline
(`#<kart kimliği>`) bağlıdır. Yeni kart kaydedilirken modeli aynı kayıtta, karttan önce yazılır; kodu silinen kart doğrudan
kendi modeline geçer (`ProductModelLinkCapture.GiveNewCardsModels`, `GiveOwnModelsAsync`). Veritabanında
`catalog.products.FamilyId` NOT NULL (`20261127111010_ProductFamilyRequired`); model bağı `ON DELETE RESTRICT`
(`20261127170948_ProductFamilyRestrict`), yani kartı olan bir model silinemez. "Kartı kalmayan modeli sil" adımı kartı
okuma anında göremediği eşzamanlı yeni bir kartla karşılaşırsa veritabanı silmeyi reddeder (restrict_violation); adım
kayıt noktasına dönüp yeniden dener ve modeli korur, üç denemede de reddedilirse kayıt "Model silinemedi … tekrar deneyin"
(`PRODUCT_MODEL_GAINED_CARD`, 409) diye durur (`ProductModelLinks.DeleteModelsWithoutCardsAsync`). Ürün silme, Bağlantıyı Sil, Tam Sıfırlama ve Ürünler sıfırlaması önce
kartları siler; Marka Listesi sıfırlaması kartları önce modelden ayırır (`PanelFactoryResetInventory.Detaches`). Migration
modelsiz kart bulursa sayısını yazıp hiçbir şeyi değiştirmeden durur (`RUNBOOK-GERI-ALMA.md`).
**B2 sırası**: B2a (okuyucular modele, yukarıda) önce tek başına canlıya çıkar; B2b (yazmayı bırakmak) ancak B2a canlıda
oturduktan sonra gelir, çünkü B2b geri alınırsa dönülen sürüm kopyalardan okumamalıdır (ikisi de canlıda). B2b'ye kadar kart
sütunu modele giden yazma kanalıydı (EF değişiklik izi); C'nin birinci sürümünden beri yazıcılar değeri doğrudan modele verir
(yukarıda "Yazma kanalı"). **Marka** kopya değildir: kartın `BrandId` alanı modele bağlanma anahtarıdır (uzlaştırma, `ProductFamilyScope`),
yazılmaya devam eder. **Açıklama ve desi** B2a ile modelden okunur (yukarıda). **Ad** kartındır (sahip kararı, 27 Kas
2026): her renk kartının adı kendi sütunudur, okuyucular ve SQL arama/sıralama onu okur; B2 adı türetmez, yeniden yazmaz.

**Yeni renk eklenirse** aynı kayıtta o renge yeni renk kartı açılır; açılan kartın alanları kopyalanır, başlıktaki renk
kelimesi yeni renkle değişir (yoksa sona eklenir), Trendyol Web Color kopyalanmaz (`ProductFamilyNewColorCard.cs` › `ProductFamilyNewColorCard`).
Yeni satır rengini taşıyan karta gider; hiçbir satır başka rengin kartına düşmez (`ProductFamilyVariantPlacement.cs` › `ProductFamilyVariantPlacement`).

**Sınırlar**: bir ürün en çok **2 seçenek grubu** kullanır (`OPTION_LIMIT_EXCEEDED`, `ProductEditorSaveService.cs` › `ValidateVariantOptionsAsync`). Kategoride
seçenek rolünde başlık tanımlıysa yalnız onlardan seçilebilir (`OPTION_MAPPING_REQUIRED`, `ProductEditorSaveService.cs` › `ValidateVariantOptionsAsync`).
Tek kayıtta en çok 1000 varyant (`ProductEditorSaveService.cs` › `CreateProductAsync`).

### 3.2 Zorunlu alanlar, Taslak ve kaydetme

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
| 7 | Desi | 0'dan büyük, en çok 9.999, en çok iki ondalık; her yolda aynı sınır (`ProductDesi.cs`; Toplu Değer Ata ve Excel eskiden 9.999 / 10.000 diye ayrışırdı) |
| 8 | Garanti Süresi | 0 = garanti yok; boş = eksik |
| 9 | Teslimat Süresi | 1–30 gün |
| 10 | Liste Fiyatı | 0'dan büyük olmalı |
| 11 | Satış Fiyatı | 0'dan büyük olmalı |

Ayrıca **KDV Oranı** her kartta zorunludur (taslak hariç); düzenleyici "Zorunlu Alan Eksik" uyarısıyla durur, sunucu da
yeni kartta KDV'siz kaydı reddeder (`ProductEditorSaveService.cs` › `CreateProductAsync`). KDV oranları: 0, 1, 8, 10, 20 (`BulkProductFields.cs` › `VatRates`).
Mesajlar: "Zorunlu alanları doldurun: …", alan altında "{Etiket} zorunludur." ya da "{Etiket} 0'dan büyük olmalı."
Eksik alanla açılan kart yine açılır, alan kırmızı çerçeveli kalır.

**Kaydetme düğmeleri** (`EditorSubmitBar.tsx` › `EditorSubmitBar`):

| Düğme | Nerede | Davranış |
|---|---|---|
| **Taslak Olarak Kaydet** | yeni kart ya da taslak | Zorunlu alanlar eksik olsa da kaydeder; hiçbir şey göndermez. |
| **Ürünü Oluştur** | yeni kart | Zorunlu alan eksikse kart **kendiliğinden taslak** olur ve eksikler bildirilir; tamsa satışa açık oluşturulur. |
| **Kaydet** | mevcut kart | Taslakta: eksik varsa taslak kalır, tamsa kartı **satışa açar** (alt şerit "Taslak ürün · Kaydet ile satışa açılır"). Satışa açık/kapalı kartta: eksik alan varsa kayıt **durur**, kart taslağa düşmez. |
| **Yayınlamaya Devam Et** | 3. adım (Ürün Varyantları) | Kaydetmez, göndermez; kod ve zorunlu alan kontrolünden sonra 4. adıma (Yayınlama) geçer. Önceki adımlarda aynı düğme sonraki adımın adını taşır (Kategori Özelliklerine / Varyantlara Devam Et) ve kontrolsüz geçer. |
| **Hızlı Güncelle** | mevcut, taslak olmayan kart | 3.13 |

**Taslak kuralları** (`ProductDraftPolicy.cs` › `ProductDraftPolicy`):

- Taslak **hiçbir pazaryerine gönderilmez** ("Taslak ürün pazaryerine gönderilemez. Önce zorunlu alanları tamamlayıp ürünü
  Kaydet ile kaydedin.").
- Taslak **stok sayımlarına girmez** (Stokta Yok, Düşük Stok, Toplam Stok, Stok raporu).
- Yalnız yeni kart ya da zaten taslak olan kart taslak kaydedilebilir; satışa açık/kapalı kart taslağa alınamaz
  (`PRODUCT_DRAFT_NOT_ALLOWED`, `ProductEditorSaveService.cs` › `UpdateProductAsync`).
- Taslak kategori zorunlu özelliklerini ve KDV'yi eksik taşıyabilir; kod biçimi ve benzersizliği yine denetlenir.

**11 zorunlu alan sunucuda da tutulur** (12 Kas 2026; `ProductRequiredFields.cs`, mesajlar düzenleyicininkiyle aynı):

- **Yeni kart** satışa açık ya da kapalı kaydedilirken alanlardan biri eksikse reddedilir (`PRODUCT_REQUIRED_FIELDS_MISSING`,
  422, alan altı mesajlarıyla); eksikli kart yalnız taslak olarak kalır — düzenleyicinin **Ürünü Oluştur**'u bu yüzden
  kartı taslağa çevirir (`ProductEditorSaveService.cs` › `CreateProductAsync`).
- **Mevcut kart** satışa açık/kapalı kalıyorsa, kaydı bir alanı boş bırakacaksa reddedilir; taslağa düşmez
  (`ProductEditorSaveService.cs` › `UpdateProductAsync`). Garanti Süresi'nde sunucu "0" ile "boş"u ayıramaz (kart ikisini de "garanti yok" tutar);
  saklı kartta verilmiş sayılır.
- **Excel içe aktarma** taslak olmayan kartın **Desi**'sini ya da **Model Kodu**'nu silemez ("{Alan} zorunlu alandır; taslak
  olmayan üründe silinemez."; `ProductTransferService.cs` › `PRODUCT_TRANSFER_REQUIRED_FIELD`).
- **Toplu Satışa Aç** (sahip kararı, 13 Kas: "eksik olanı atlasın, bildirsin"): zorunlu alanı tam olan kartlar satışa açılır,
  eksikli kapalı kart **atlanır** ve adı, model koduyla ve eksik alanlarıyla bildirimde listelenir ("N ürün eksik alan
  nedeniyle satışa açılmadı: … Ürün düzenleme ekranından tamamlayıp tekrar deneyin."; bildirimdeki **Eksik Ürünleri Göster**
  bağlantısı kapalı kartları açar); atlanan kart seçili kalır, tekrar denenebilir (`CatalogBulkEditService.cs` › `BulkSetStatusAsync`;
  `required-fields-skip.ts` › `requiredFieldsSkipNotice`). **Toplu Değer Ata › Satış Durumu** aynı kuralı uygular (`CatalogBulkEditService.cs` › `ApplyBulkFieldAsync`).
  Toplu Satışa Kapat zorunlu alana bakmaz.
- **Klasik içe aktarma** (`/imports`): zorunlu alanı eksik yeni ürün **taslak** açılır (`ImportJobProcessor.cs` › `CreatesDraft`).
  Dosyada **Garanti Süresi (Ay)** ve **Teslimat Süresi (Gün)** sütunları verilebilir (sahip kararı, 13 Kas): garanti 0–240 ay
  (0 = garanti yok), teslimat 1–30 gün tam sayı; geçersiz değer satırı hatalı yapar, boş hücre ya da sütunsuz dosya garanti 0 ve
  varsayılan teslimat günüyle açılır (`ImportFileReader.cs` › `TryWarrantyMonths`; `ImportJobProcessor.cs` › `ImportFileReader.TryDeliveryDays`; şablon
  `imports/import-template.ts`).
- **Platformdan Ürün Çek** yeni ürünü zorunlu alan denetimi olmadan **normal (satışa açık) kaydeder, taslak açmaz** (sahip
  kararı, 13 Kas); eksik alan sonradan düzenleyicide tamamlanır, kayıt satışta olduğu için düzenleyicide Kaydet eksik alan varken
  durur (`CatalogImportService.ProductImportUpsert.cs` › `UpsertCatalogProduct`).

### 3.3 Stok kodu, barkod, model kodu

_Son doğrulama: 9 Aralık 2026._

- **Model kodu benzersiz**: yeni kart (taslak ve kopya dahil) katalogda başka kartın model kodunu alamaz: "Bu model kodu
  '{ürün}' ürününde kullanılıyor. Yeni renk veya beden eklemek için o ürünü düzenleyin." (`MODEL_CODE_IN_USE`,
  `ModelCodeUniquenessPolicy.cs` › `ConflictCode`). Bu denetim markaya bakmaz. Düzenleyici kaydı ya da Excel yüklemesi model kodunu başka
  ürünün koduna çevirirse de reddedilir (`MODEL_CODE_CHANGE_IN_USE`); düzenleyicinin kendi kodu altında satır eklemesi ve
  pazaryeri çekimleri denetlenmez. Değişen model kodu modelin bütün renklerine geçer. En çok 160 karakter.
- **Stok kodu** her varyantta olmalı ve hesap içinde benzersiz (`SKU_CONFLICT_REVIEW_REQUIRED`, `ProductEditorSaveService.cs` › `CreateProductAsync`, `ProductEditorSaveService.cs` › `UpdateProductAsync`).
- **Barkod** ürün içinde ve katalogda benzersiz (`BARCODE_CONFLICT_REVIEW_REQUIRED`, `ProductEditorSaveService.cs` › `CreateProductAsync`, `ProductEditorSaveService.cs` › `UpdateProductAsync`).
- Karşılaştırmada aksanlar düşer, ı→I, büyük harf, diğer karakter dizileri tek tire (`platform-code-rules.ts` › `variantCodeMatchKey`).
  Tabloda aynı kod iki satırda ise alan kırmızı yanar.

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
MZ070-02…). Kullanılmış numara atlanır; en çok 40 karakter. **Stok kodu = barkod.** Kapalıyken yeni satır boş kodla gelir.
Kolon menüleri: **Boş Barkodlara Yapıştır**, **Tüm Barkodları Panodan Değiştir**, **Eksik Stok Kodlarını Doldur**,
**Barkodları Stok Koduna Uygula**. Varyantlı kartta üstteki Stok Kodu/Barkod alanları salt okunurdur.

### 3.4 Ürünler listesi

_Son doğrulama: 9 Aralık 2026._

Başlık "Ürünler"; üst düğmeler **İçe / Dışa Aktar** (dar ekranda "Excel"), **Platformdan Ürün Çek** ("Ürün Çek"),
**Yeni Ürün Ekle**. Özet kartları: Toplam Ürün, Stok Adeti, Aktif Ürün, Taslak Ürün, Stoksuz Ürün, Düşük Stok.
Filtreler: **Ürün Ara** (ad, stok kodu, barkod), **Stok Durumu**, **Sıralama**, **Platform Durumu** (her platform için
Aktif = tüm varyantlar eşleşti / Kısmi / eşleşme yok), **Temizle**, **Filtrele** (`ProductsPage.tsx` › `ProductsPage`).

- **Satır = model**: liste satırları modele göre gruplanır. Satırın küçük resmi aile galerisinin ilk görselidir (asla beden
  tablosu değil) (`product-group-image.ts` › `productGroupImage`).
- **Liste veritabanında sayfalanır** (9 Ara 2026): katalog bellekte hiç gruplanmaz. Satır, kayıtlı model bağıyla (`FamilyId`, yoksa kartın
  kendisi) bulunur, satırın kartı en yeni karttır ve yalnız o sayfanın kartları, varyantları ve stokları okunur; fiyat ve stoğa göre
  sıralanmış sayfalar da SQL'de sıralanır, kesilir ve sayılır. Bir kiracının bağları model kodu kuralıyla aynı gruplamayı vermiyorsa
  (geç ya da belirsiz bağ, aynı kodun iki markası, bağı yazılamamış kart) kartlar kuralın modeliyle veritabanında yeniden eşlenir ve
  aynı SQL listesi çalışır; bellek içi gruplama yalnız testlerde referanstır. Bağ denetiminin sonucu kiracı başına 15 sn tutulur,
  kart ya da varyant kaydedilince hemen düşer (`CatalogProductQueryService.cs` › `FamilyIdMatchesModelCodeRuleAsync`, `WithRuleModelsAsync`).
- **Toplu İşlemler** (seçim yoksa pasif): Platformlara Yayınla · Platformlara Güncelle · Pazaryeriyle Karşılaştır ·
  Toplu Fiyat Düzenle · Toplu Stok Düzenle · **Toplu Değer Ata** · Toplu Satışa Aç · Toplu Satışa Kapat · Seçili Ürünleri
  Sil ("Yerel katalogdan kalıcı olarak kaldır"). Silinen ürünlerin görselleri ve beden tabloları silme işleminden sonra
  dosya temizliğine verilir.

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

### 3.5 Ürün düzenleyici

_Son doğrulama: 9 Aralık 2026._

Dört adım: **1 Ürün Bilgileri** (Temel Ürün Bilgileri, Fiyat, Stok ve Vergi, Görseller), **2 Kategori Özellikleri**, **3 Ürün Varyantları** (Ürün Seçenekleri ve Ürün Seçenek Grupları), **4 Yayınlama** (`editor-steps.ts` › `EDITOR_STEPS`).

| Bölüm | İçerik |
|---|---|
| **Temel Ürün Bilgileri** | Ürün Adı, Satış Durumu (Satışa Açık / Satışa Kapalı), Marka, Panel Kategorisi, Model Kodu, Stok Kodu, Barkod, Desi (+ **Hesapla**: En × Boy × Yükseklik / 3000), Garanti Süresi (Ay), Teslimat Süresi (Gün), Açıklama |
| **Fiyat, Stok ve Vergi** | Liste Fiyatı, Satış Fiyatı, Maliyet (yalnız varyantsız/tek varyantlı kartta), Para Birimi (TRY/USD/EUR), KDV Oranı, KDV Dahil mi, Stok (varyantlıysa salt okunur **Toplam Stok**), Güvenlik Stoğu, **Beden Tablosu**, **Pazaryerlerine Özel Fiyat** |
| **Kategori Özellikleri** | Seçilen kategorinin özellikleri; Trendyol için **Web Color** ve **Varyant Renklerini Otomatik Aktar** |
| **Görseller** | Tek aile galerisi (3.6) |
| **Ürün Seçenekleri** | Seçenek grupları ve değerleri; **Varyantları Oluştur**, **Barkodları Otomatik Oluştur**, **Ürünleri Ekle** / "Seçenekler Güncel" |
| **Ürün Seçenek Grupları** | Varyant tablosu: Seçenek, Barkod, Stok Kodu, Stok, Satış Fiyatı, Maliyet, Liste Fiyatı; araç çubuğu: Oluşan Varyantları Temizle, Pazaryeri Kodları, Toplu Düzenle |

- Kategori değişince seçilen özellikler ve (yeni kartta) varyant satırları sıfırlanır.
- Varyantlı kartta 2. bölümün Liste/Satış Fiyatı **sonra eklenecek** satırların ilk fiyatıdır; var olan satırlar değişmez.
  Yeni satırın stoğu 0 başlar.
- Kolon başlığındaki kalem: "Toplu {Stok/Satış Fiyatı/Maliyet/Liste Fiyatı} Değiştir" — **Renk ve beden seçin** filtresi,
  eşitle/artır/azalt, **Uygula**; sonuç 0'ın altına inmez; kalıcı olması için Kaydet gerekir.
- Ürün Seçenekleri'nde yazılan değer grupta yoksa ekleme düğmesi çıkar; bu yalnız panel değeri ekler, pazaryeri eşlemesi
  yapmaz (`OptionValueAddButton.tsx` › `OptionValueAddButton`).
- Bir rengin bedenleri farklı görsellerle gidiyorsa "Trendyol uyarısı: … Aynı görselleri o rengin tüm bedenlerine atayın."

### 3.6 Görseller

_Son doğrulama: 9 Aralık 2026._

**Tek galeri** (`family-gallery-save.ts` › `familyGalleryPlan`): modelin tüm renklerinin görselleri tek şeritte. Kaydet galeriyi renk renk
yazar:

- varyantlara atanmış görsel → o varyantların renklerine;
- beden tablosu → her renge;
- bu oturumda eklenen, atanmamış yeni görsel → her renge;
- diğerleri bugün hangi renklerdeyse orada kalır; atama olmadan hiçbir şey taşınmaz.
- Kutucuk altındaki ad görselin gideceği renktir ("Siyah", "Tüm Renkler"). Kutucuktaki × kayıtlı görseli **modelin tüm
  renklerinden hemen** kaldırır; aile görselinin ×'i Kaydet'te kaldırır ve **Geri Al** çıkar.
- Başlık düğmeleri: **Beden Tablosu Seç**, **İşareti Kaldır**, **Tümünü Temizle**. Yükleme: JPEG ya da PNG, sürükleyerek
  sıralama.

**Varyant görselleri**: satırdaki görsel simgesi **Varyant Görsellerini Seç** penceresini açar; sayı, varyantın
pazaryerine gideceği listedir. Atamasız varyant kartın galerisiyle gider (yalnız başka renklere atanmış görseller hariç).
**Seçeneklere Görsel Ata** penceresi bir seçenek değerini (ör. Renk: Bordo) taşıyan tüm satırlara aynı görselleri atar;
alt düğme **Bu Değerin Görsellerini Kaldır**.

**Yeni varyantın ön seçimi** (sahip, 12 Kas 2026; `family-gallery-save.ts` › `inheritAssignments`): sonradan eklenen satır, kendi
**renginin** mevcut satırlarının **hepsinde** ortak olan görsellerle ve **bedeninin** başka renklerdeki satırlarının hepsinde
ortak olanlarla (en az iki renk varsa) seçili gelir. Bu bir kez, satır eklenirken olur; ad ya da görünüme göre eşleme
yapılmaz. Yeni renge hiç görsel atanmadıysa kaydette uyarı: "Yeni renge görsel atanmadı: …".

**Beden tablosu her zaman sondadır** (`size-chart-order.ts` › `pinSizeChartLast`; `SizeChartPlacement.cs` › `SizeChartPlacement`; `SizeChartPlacement.cs` › `TakeKeepingChart`; `SizeChartPlacement.cs` › `FamilyAssetIdAsync`):

- Şeritte, her varyantın listesinde ve pazaryerine gidende son görseldir; öne alınamaz.
- Seçim pencerelerinde kutucuğu işaretli ve kilitlidir: "Otomatik eklenir (sonda)".
- Pazaryerinin görsel sınırı aşılırsa beden tablosu yine gider, ondan önceki görselin yerine.
- Kendi beden tablosu olmayan renk kartı modelin beden tablosunu alır (arşivlenmemiş, beden tablosu olan **en eski** kart).

### 3.7 Beden Tablosu Oluştur (yapay zekâ)

_Son doğrulama: 9 Aralık 2026._

Düğme **Beden Tablosu** (Güvenlik Stoğu yanında), pencere **Beden Tablosu Oluştur** (`SizeChartDialog.tsx` › `SizeChartButton`).

Ön koşullar: kart kaydedilmiş ("Önce ürünü kaydedin.") ve **Beden** seçeneği var; Claude API anahtarı kayıtlı ("… Ayarlar ›
Yapay Zekâ bölümünden hesap sahibi ya da yönetici girmeli."); beceri yüklü (`SizeChartService.cs` › `SkillIssue`); ürün görseli var
(ikon ondan seçilir, `SIZE_CHART_NO_IMAGE`).

Akış:

1. Ölçü tablosu: 1–8 kolon (cm), kolon adı ≤24 karakter, en çok 30 beden, her hücre 0 < değer ≤ 500, en çok bir ondalık;
   değer yuvarlanmaz, fazla ondalık reddedilir (`SizeChartRules.cs` › `SizeChartRules`). **Kolon Ekle**.
2. **Oluştur**: ölçüler çağrıdan önce saklanır. Beceri dosyası yüklenmişse Claude bir **SVG** çizer ve panel bunu **1200×1800
   PNG**'ye çevirir (`SizeChartRasterizer.cs` › `SizeChartRasterizer`); yüklenmiş dosya yoksa panelle gelen kopya tabloyu aynen çizer ve
   **1200×1800 JPEG** üretir (`SizeChartService.cs` › `UsesSkillFile`). Çağrı zaman aşımı 4 dakikadır (`SizeChartService.cs` › `CallTimeout`).
3. Önizleme; **Yeniden Oluştur** ya da **Kullan**. Kullan görseli son görsel olarak ekler; karta yalnız **Kaydet** ile bağlanır.
   **Kaydet pazaryerine bir şey göndermez**; pencere metni de böyle der. Pazaryerine ayrı bir gönderim gerekir (Hızlı Güncelle /
   Platformlarda Güncelle › Görseller ya da Yayınla).
4. Token ve maliyet pencerede gösterilir; başarısız ya da vazgeçilen çağrı da ücret yazar (7.3).

Hata kodları: `SIZE_CHART_NO_SIZES` (Beden seçeneği yok), `SIZE_CHART_INVALID` (ölçü kuralı), `AI_SKILL_MISSING` (beceri
yüklenmemiş), `AI_IMAGE_INVALID` (çizim SVG değil), `SIZE_CHART_WRONG_SIZE` (1200×1800 değil), `SIZE_CHART_NOT_ON_PRODUCT`
(`SizeChartService.cs` › `GenerateAsync`). **Beden Tablosu Seç** ile elle yüklenmiş bir görsel de beden tablosu olarak işaretlenebilir.
Canlıda katalog boş olduğu için üretim canlıda doğrulanmadı (12 Kas'ta 3 başarısız çağrı, 7.3).

### 3.8 Toplu Değer Ata

_Son doğrulama: 9 Aralık 2026._

Ürünler › Toplu İşlemler › **Toplu Değer Ata** (`BulkFieldDialog.tsx`). Alanlar: KDV Oranı, KDV Dahil mi, Desi, Garanti
Süresi (Ay), Teslimat Süresi (Gün), Satış Durumu, Marka, Kategori, Güvenlik Stoğu, Açıklama (`BulkProductFields.cs` › `BulkProductFields`).
Yalnız Sahip ve Yönetici kullanabilir.

Kurallar (`CatalogBulkEditService.cs` › `BulkSetFieldAsync`):

- Model alanları (3.1) modele ve seçilen modellerin **tüm renk kartlarına** yazılır; sonuç "Model İçindeki N Renge Uygulandı"
  der. Aynı model kodunun başka markadaki kartı ayrı modeldir; yalnız kendisi seçildiyse yazılır. **Marka** atamak modeli o
  markaya taşır; o markada aynı kodlu model varsa o model atlanır ve nedeni yazılır.
- **Desi** modelin her varyantına; **Güvenlik Stoğu** her varyantın her pazaryeri teklifine yazılır.
- Yalnız seçilen alan yazılır; kartın diğer alanları denetlenmez.
- **Pazaryerine hiçbir şey gönderilmez.** Değişen kartların bağlantıları "yerel değişiklik var" işaretlenir; gönderim için
  **Platformlara Güncelle** gerekir.
- Arada başka kayıtla değişen (ya da aynı anda kaydedilip kilitlenen) model adıyla bildirilir ve atlanır; diğerleri yazılır.
- Sınırlar: istekte 1–500 kayıt; istemci modelleri bölmeden 500'lük parçalarla gönderir. Garanti ≤240, desi ≤9999 (Excel ve
  ürün düzenleyiciyle aynı tek sınır, `ProductDesi.cs`),
  güvenlik stoğu ≤100.000, açıklama ≤60.000 karakter (`BulkProductFields.cs` › `MaxSafetyStock`).
- Taslak buradan satışa açılamaz. Garanti "0 = garanti yok" boş olarak saklanır. Satış Durumu'nu Satışa Açık yapmak,
  zorunlu alanı eksik kapalı kartı açmaz: kart adıyla bildirilir ve bırakılır (`CatalogBulkEditService.cs` › `ApplyBulkFieldAsync`).

### 3.9 Kategoriler, özellikler, markalar, seçenekler (panel tarafı)

_Son doğrulama: 9 Aralık 2026._

Hepsi **Eşleştirmeler** sayfasında yönetilir.

| Varlık | Oluşturma | Kaldırma | Kurallar |
|---|---|---|---|
| **Kategori** | Kategori Eşleme › "1. Yeni Kategori Ekle" › **Kategori Ekle**; ekran yalnız **kök** kategori ekler | **Silme yok**; "Kategoriyi kaldır" pasif yapar | ad 1–160; aynı üstte aynı ad `CATEGORY_DUPLICATE`; pasif aynı ad yeniden etkinleşir (`CatalogTaxonomyService.cs` › `CreateCategoryAsync`). Ürüne yalnız etkin yaprak kategori. Kategori başına ≤2 seçenek grubu (`CatalogTaxonomyService.cs` › `ReplaceRequirementsAsync`) |
| **Marka** | Marka Eşleme › "1. Yeni Marka Ekle" › **Marka Ekle**; ayrıca Platformdan Ürün Çek, klasik içe aktarma ve Excel'in **Marka** sütunu ada göre bulur ya da açar (tek kural, `PanelBrandByName.cs`) | pasif | ad 1–160; "Bu marka zaten var." (`CatalogTaxonomyService.cs` › `CreateBrandAsync`). Üç yolda da aynı ad aynı markaya iner ("Gümüş Moda", "GUMUS-MODA" tek marka); kapalı marka yeniden açılmaz, yanına ikincisi de açılmaz |
| **Seçenek** (Renk, Beden) | "3. Ürün Seçenekleri" › Yeni Seçenek Başlığı | pasif | ad Renk/Beden/Size/Web Color ise seçenek sayılır |
| **Özellik** | "4. Kategori Özellikleri ve Değerleri" › Yeni Özellik Başlığı | pasif; değerleri de pasifleşir | değer varsa liste, yoksa metin; yeniden adlandırma yalnız özellikte (`CatalogTaxonomyService.cs` › `CreateAttributeAsync`) |
| **Değer** | virgülle çoklu ekleme | pasif | `ATTRIBUTE_VALUE_DUPLICATE`; A–Z/Z–A sıralama |

Pasif kategoriye bağlı ürün ya da eşleme için engel yok. **Kategoriyi kaldır** kategoriyi yerinde pasife alır ve kendi
üstünü korur (istek `parentId`'yi olduğu gibi yollar; alt kategori köke taşınmaz) (`category-deactivation.ts`).

### 3.10 Eşleştirmeler sayfası

_Son doğrulama: 9 Aralık 2026._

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

**Dışa Aktar / İçe Aktar**: kategori, seçenek, özellik ve eşlemeleri JSON yedeği olarak `ravencia-eslestirme-yedegi.json`
dosyasına yazar ve geri yükler. İçe aktarma penceresinin seçenekleri: Kategoriler, Ürün Seçenekleri, Ürün Özellikleri,
Eşleşmeler; mevcut kayıtlar silinmez (`MappingPages.tsx`).

**Kategori Özellikleri penceresi** (başlık "Kategori Eşleştirmeleri", ilerleme "Zorunlu Alanlar x / y"):

| Düğme | Ne yapar |
|---|---|
| **Başlıkları Eşle** | Başlıkları ad, eş anlamlı ya da diğer pazaryeri köprüsüyle eşler; birden çok aday varsa atlar. |
| **Tüm Değerleri Eşle** | Eşlenmiş başlıklarda aynı adlı değerleri eşler. |
| **Platform Varsayılanları [n]** | Alan boş kaldığında gidecek sabit değer (aşağıda). Trendyol, Hepsiburada, N11 ve Pazarama'da görünür (N11'de kilitli "Marka" alanı listelenmez; `CategoryAttributeWorkspace.tsx` › `attributeDefaultsPlatforms`). |
| **Gözden Geçirilecek [n]** | Çakışmalar (aşağıda). |
| **Seçenekleri Eşitle** | Yalnız Trendyol; ürün çekim işini kuyruğa alır. |
| **Pazaryerinden Güncelle** | Kategori alan listesini yeniler. |

Alan grupları "Zorunlu" / "İsteğe Bağlı"; durum Tamam / Değerleri Eksik / Eşlenmedi; altta **Sonraki Eksik**, **Kaydet**.
**Panel Özelliği** seçicisinin grupları: "Ürün Bilgileri" (Model Kodu, Stok Kodu, Barkod, Ürün Adı), "Panel Seçenekleri",
"Panel Özellikleri". Değer editöründe: **Yalnızca Eksikler**, **Birebir Eşle**, **Önerileri Getir**, **Hızlı Değer**, **Boş
Değerleri Oluştur**, **Listeyi Yenile**, **Diğer Kategorilerde de Kullan**, **Onay Bekleyen Öneriler › Tümünü Onayla**.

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
durur (`ProductPublicationComposer.cs` › `ResolveAttributeDefaultsAsync`). N11 ve Pazarama yayını da varsayılan kullanır; artık ekrandan
ayarlanır.

**Gözden Geçirilecek Eşlemeler** (çakışmalar; Hepsiburada'nın bilinçli çoklu değer eşlemesi çakışma sayılmaz, kural
`MappingConflictRules.cs`): "Aynı Kategoride Birden Fazla Değer" — **Bunu Tut** diğerlerini siler;
"Kategoriler Arasında Farklı Değer" — **Hepsinde Bunu Kullan** (seçilen değer o kategorinin listesinde yoksa o kategori
atlanır; seçilen değer şablon olur) (`mapping-conflict-unify.ts` › `planUnify`).

**Referans listeleri indirme**: `{PLATFORM}_REFERENCE_SYNC` işiyle salt okunur: kategoriler, markalar, kategori alanları,
alan değerleri. Zamanlayıcı günde bir çalışır; son 24 saatte alınmış liste yeniden okunmaz. **Marka listesi yalnız
Trendyol ve Pazarama'da** çekilir ve **tam liste** alınır, ada göre arama yapılmaz (`ConnectionReferencePlan.cs` › `SupportsBrands`). Alan ve
değer listeleri yalnız eşlenmiş kategoriler için okunur.

### 3.11 Platformdan Ürün Çek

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
| **Ürün Eşleme** | Yalnız pazaryeri **bağlarını** kurar; tam okur. N11/Pazarama/PttAVM'de teklifi olmayan varyantlara uzak fiyattan teklif açar. Arşiv ürünleri, her kipte olduğu gibi, **Arşiv Ürünlerini Dahil Et** işaretliyse okunur (sahip kararı, 12 Kas). | ürün, marka, kategori, içerik, görsel, fiyat, stok |

**Ürün Eşleme nasıl eşler** (`CatalogImportService.ProductImportMapping.cs` › `MapExistingCatalogProduct`): önce barkod, sonra stok kodu, ikisi bulamazsa model
kodu + renk + beden. Tek varyanta inmeyen model kodu asla seçilmez. N11/Pazarama'da çapraz bakılır (uzak stok kodu ↔ panel
barkodu); Shopify barkod önceliklidir; PttAVM'nin kendi eşleyicisi vardır. Sonuç: Eşlenen · Zaten eşli · Panelde karşılığı
yok · Çakışma.

**Gelişmiş Seçenekler** (`product-import-options.ts` › `ProductImportOptionVisibility`):

| Etiket | Varsayılan | Etki |
|---|---|---|
| **Mevcut Ürün Bilgilerini Güncelle** | kapalı | Açık: özellikler, seçenekler, varyant kodları ve görseller pazaryerindekiyle yazılır. **Gönderilmemiş panel değişiklikleri de ezilir.** Modelin sekiz alanı (ad, açıklama, KDV, desi, teslimat, garanti, marka, kategori) bu kutuyla da değişmez: aktarım var olan modeli değiştirmez, farklı gelen renk modelin değerini alır, yalnız modelde boş olan alan doldurulur (3.1). Yeni beden/renkler doğru renk kartına eklenir; kullanıcının görsel atamaları ve sıralaması korunur. Satış durumu hiç yazılmaz. |
| **Fiyatları Güncelle** | kapalı | panel satış ve liste fiyatı, fiyat geçmişi |
| **Stokları Güncelle** | kapalı | panel stoğu (`MARKETPLACE_STOCK_IMPORT`). Onay metni: "Değişen stoklar, otomatik gönderimi açık olan diğer pazaryerlerine de gönderilir." |
| **Arşiv Ürünlerini Dahil Et** (Shopify'da "Arşiv ve Taslak …") | **açık** | kapalıyken arşiv varyantları atılır |
| **Onay Bekleyen Ürünleri Dahil Et** | kapalı | Trendyol onay sürecindeki ürünler; N11/Pazarama/PttAVM'de her zaman dahil |

- Yalnız Fiyat ve/veya Stok işaretli, içerik kutusu kapalıysa **yalnız fiyat/stok** yazılır; kategori, özellik, görsel,
  içerik, desi, marka, bağ yazılmaz (`CatalogImportService.ProductImportUpsert.cs` › `ApplyFocusedPriceStock`).
- Fiyat ve stok gerçekte yalnız **Trendyol ve Shopify** için uygulanır; sunucu HB, N11, Pazarama, PttAVM'de bu seçenekleri
  siler (`SalesJobService.Jobs.cs` › `EnqueueProductSyncAsync`). Pencere bunu artık baştan söyler: yalnız bu platformlar seçiliyse ilgili
  kutuları hiç göstermez, karışık seçimde "Yalnız Trendyol ve Shopify'da uygulanır." notunu yazar; gözlem kipindeki platform
  için "panelde var olan ürünün bilgisi, fiyatı ve stoğu yazılmaz" notu çıkar (`product-import-options.ts` › `productImportOptionVisibility`).
- Trendyol'da Mevcut Ürünleri Güncelle modunda hiçbir kutu işaretli değilse **Çekimi Başlat** pasif olur.
- Bir bağlantıda aynı anda tek ürün çekimi çalışır (`PRODUCT_SYNC_ALREADY_RUNNING`).
- **Yerel düzenleme koruması**: panelde gönderilmemiş değişiklik varsa içerik korunur ve bağ `LOCAL_CHANGES_PENDING` olur;
  bu korumayı yalnız Mevcut Ürün Bilgilerini Güncelle aşar (`InventoryImportPolicies.cs` › `ProductImportMergePolicy`).

**Çekimde kategori, özellik, seçenek, marka** (sahip kararı 13 Kas 2026: çekim kategori ve markayı kendisi kurar ve
eşler; Shopify dışındaki her pazaryerinde):

- **Kategori**: önce kullanıcının kategori eşlemesi; yoksa ada/yola göre kök panel kategorisi; yoksa yeni kök yaprak
  kategori ve doğrulanmış eşleme açılır (`CatalogAttributeService.Attributes.cs` › `EnsureMappedCategory`). Bu, gözlem kipindeki
  Hepsiburada, N11, Pazarama ve PttAVM'de de yapılır; çekimin **açtığı** ürün eşlenen kategoriyi alır, var olan ürünün
  kategorisine dokunulmaz (`ObservedProductCategory`). Kök kategori adları tekildir (aynı adla ikinci kök açılmaz;
  `RootCategoryNamesUnique`, 13 Kas 2026).
- **Özellik**: aynı adlı etkin panel özelliği kullanılır, yoksa açılır; değerler Trendyol listesinden yazılır. "Web Color"
  değerleri panel değeri olarak eklenmez.
- **Seçenek**: Renk/Beden panel seçeneği ve değerleri açılır ya da yeniden kullanılır.
- **Marka** (sahip kararı 12 Kas 2026; 28 Ekim'deki "yalnız kullanıcı eşlemesini oku" kuralının yerine; canlı 12 Kas
  19:10Z): çekim ilanın markasını **kategori gibi kendisi kurar**, pazaryerine ayrıca soru sormadan, yalnız
  ilanın taşıdığından (`ImportedBrandRule.cs` › `ImportedBrandRule`; `CatalogImportService.ProductImportUpsert.cs` › `ImportBrandId`):
  1. bu bağlantıda ilanın marka numarasına bir eşleme varsa o panel markası (doğrulanmamışsa doğrulanır);
  2. yoksa **aynı adlı panel markası** alınır ve eşlenir;
  3. o da yoksa ilanın adıyla **yeni panel markası açılır** ve eşlenir (doğrulanmış, kaynağı "çekim").
  - Eşleme yalnız marka numarası taşıyan ilanda yazılır (Trendyol). Hepsiburada, N11, Pazarama, PttAVM ve Shopify ilanları
    yalnız marka adı taşır (PttAVM hiç taşımaz): çekimin açtığı üründe marka panelde ada göre bulunur ya da açılır,
    **eşleme yazılmaz**.
  - Kapatılmış panel markası yeniden açılmaz; bir pazaryeri markası iki panel markasına eşliyse ya da aynı adlı panel
    markası başka bir markaya eşliyse ürün markasız kalır ve marka **Eşlenmemiş {Platform} Markaları** listesine düşer
    ("…çekimde eşlenemedi: … Eşleştirmeler › Marka Eşleme'de kontrol edin.", `ImportedBrandRule.cs` › `UnusableSummary`).
  - Marka bir model alanıdır (3.1): çekim **var olan** modelin markasını değiştirmez; farklı markayla gelen renk modelin
    markasını alır. Marka kuralı yalnız yeni açılan modelde (ilk getirilen kart) ya da markası boş modelde işler. Yalnız
    fiyat/stok ve **Ürün Eşleme** markaya hiç dokunmaz.
- Shopify, HB, N11, Pazarama, PttAVM **yalnız gözlem** modundadır: mevcut ürünün içeriğine, markasına ve kategorisine
  dokunmaz, yalnız eşleşen panel ürününe bağlanır; panelde olmayan ürünü açarken marka ve eşlenen kategoriyi verir.
  Varyantlarının hepsi başka panel ürünlerine çıktığı için açılmayan ürünün yeni markası da açılmaz.
- İş türleri: `PRODUCT_SYNC`, `SHOPIFY_PRODUCT_SYNC`, `HEPSIBURADA_PRODUCT_SYNC`; her seçili bağlantıya ayrı iş. İlerleme
  kartı **Devam Eden Çekimler** (Alınan / İşlenen / Atlanan / Hatalı; **Durdur**). Bir ürün grubu hata verirse
  `PRODUCT_IMPORT_FAILED` yazılır ve devam edilir; hepsi başarısızsa iş incelemeye düşer.

**Klasik içe aktarma** (`/imports`, CSV/XLSX; `ImportPages.tsx`) bu akış değildir ama marka kuralı aynıdır: dosyadaki marka
adı panel markasına `PanelBrandByName` ile (Platformdan Ürün Çek'in ada göre adımıyla ve Excel'in Marka sütunuyla aynı kod)
çözülür ve gerekirse açılır; kapalı marka açılmaz, uyarı "markasız ve taslak olarak oluşturulur" der
(`ImportJobProcessor.cs`; `PanelBrandByName.cs` › `PanelBrandByName`). Zorunlu alanı eksik ürünün durumu için 3.2.

### 3.12 Excel ile içe / dışa aktarma

_Son doğrulama: 9 Aralık 2026._

**İçe / Dışa Aktar** → "Ürünleri İçe / Dışa Aktar" (`ProductTransferDialog.tsx` › `ProductTransferDialog`).

**Dışa aktarma** (**Excel'e Aktar**): kapsam **Tüm Varyantlar**, **Maliyeti Eksik Olanlar**, **Desisi Eksik Olanlar**.
1 satır = 1 varyant; arşivlenmemiş ürün ve varyantlar. Kolonlar: Ürün Adı, Varyant, Stok Kodu, Barkod, Model Kodu, Marka,
Kategori, Durum, Panel Satış Fiyatı, Panel Liste Fiyatı, KDV Oranı, Stok (ana depo), Maliyet (₺), Desi, **Açıklama**; her
mağaza için "<Mağaza> Satış Fiyatı" ve "<Mağaza> Liste Fiyatı" (`ProductTransferService.cs` › `ExportAsync`). Açıklama sütunu modelin
açıklamasını her satıra yazar; Excel hücresinin sınırını (32.767 karakter) aşan açıklama boş bırakılır ve notlarda modeliyle
adı geçer. İkinci sayfa ("Açıklama" adlı) dosyanın nasıl düzenleneceğini anlatan notlardır.

**İçe aktarma** (.xlsx ya da .csv, en çok 10 MiB, 20.000 satır):

- **Panele Aktarılacak Alanlar** (kolon profilleri); varsayılan yalnız **Maliyet + Desi**. Gruplar: Ürün Bilgileri (Ürün Adı,
  **Açıklama**, **Marka**, Barkod, Model Kodu), Fiyat ve Vergi (Panel Fiyatı, KDV Oranı), Stok ve Lojistik (Stok — ana depoya
  `MANUAL_ADJUSTMENT` "Excel"; Desi), Maliyet, Mağaza Fiyatları.
- **Rol** (SEC-003, 6 Ara 2026): Stok, Mağaza Fiyatları, Panel Fiyatı ve Marka pazaryerine ulaşan alanlardır; bunları içeren
  bir dosyayı yalnız hesap sahibi ve yöneticiler uygulayabilir (Toplu Değer Ata gibi; diğer rollere 403
  `PRODUCT_TRANSFER_ELEVATED_REQUIRED`, pencerede bu kutular kilitli). Maliyet, Desi, Ürün Adı, Açıklama, Barkod, Model Kodu
  ve KDV Operasyon rolüne açık kalır. **Dışa aktarma** maliyet taşıdığı için Salt Okunur role kapalıdır (SEC-009).
- **Fiyat koruması** (gece kontrolünün sınırı): dosya 50'den fazla mağaza/panel fiyatını değiştiriyorsa ya da tek bir fiyatı
  %30'dan fazla değiştiriyorsa (ilk kez verilen fiyat yalnız sayıya girer: anlık gönderim ilk fiyatı gönderir, K1)
  önizleme "Fiyat değişikliği beklenenden fazla" der ve **Büyük Fiyat Değişikliğini Onaylıyorum** işaretlenmeden kaydetmez; sunucu da kayıtlı fiyatlarla yeniden ölçer ve onaysız isteği 409
  `PRODUCT_TRANSFER_PRICE_GUARD` ile hiçbir şey yazmadan reddeder. Onaylanan dosya önceki gibi yazılır ve gönderilir.
  Koruma tek istek başına ve yalnız fiyatlara bakar: dosyayı parçalara bölmek onu aşar, stok değişikliği hiç ölçülmez;
  bu yüzden pazaryerine ulaşan bu alanlar ayrıca yalnız sahip ve yöneticilere açıktır. Panel fiyatı değişince Özel Fiyat
  seçili olmayan mağaza fiyatları da güncellenip gönderilir; fiyat kaydı olmayan bağlı varyant panel fiyatıyla gider.
- **Model genelindeki alanlar**: Ürün Adı, Açıklama, KDV Oranı, Desi ve Marka modelindir (3.1). Değişen değer modele ve bütün
  renklerine yazılır; sonuç "Model İçindeki N Renge Uygulandı" der. Karşılaştırma yalnız o alanı **değiştiren** satırlar
  arasında yapılır: tek satırı değiştirmek yeter, eski değeri taşıyan diğer satırlar değişmemiş sayılır; bir modelin satırları
  iki farklı yeni değer isterse o modelin satırları reddedilir ve model adıyla bildirilir
  (`ProductTransferFileParser.cs` › `Disagreements`, model = marka + model kodu).
- **Açıklama**: HTML yazılabilir; düzenleyicinin kurallarıyla temizlenir, en çok 60.000 karakter, boş olamaz. Boş hücre
  açıklamayı değiştirmez ve silmez. Önizleme değişen açıklamayı tek satırda "Açıklama Değişti (N Karakter)" diye gösterir.
- Formül gibi başlayan metin (`=`, `+`, `-`, `@` …) Ürün Adı ve Açıklama'da yalnız **değişen** değerde reddedilir; panelin
  zaten tuttuğu böyle bir metin dosyada olduğu gibi geri yüklenirse değişiklik sayılmaz.
- **Eşleştirme anahtarı**: önce Stok Kodu, yoksa Barkod. Barkod alanı seçiliyse satır **yalnız** stok koduyla eşleşir. Stok
  kodu asla yazılmaz. Kolon sırası önemsizdir.
- **Boş hücre = değişiklik yok.** "-", "–", "—" ya da "sil" yalnız Maliyet, Desi ve Model Kodu'nu siler (taslak olmayan kartta Desi ve Model Kodu silinemez, 3.2). **Maliyet 0 =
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
- **Panel Fiyatı** değişen bedenin panel fiyatını izleyen teklifleri (Özel Fiyat kapalı; seçimi kaydedilmemişse bedenin
  önceden kayıtlı panel fiyatı olmalı) yeni panel fiyatına çekilir; aynı dosyada o teklife Mağaza Fiyatı da yazıldıysa o
  kazanır (`PanelPriceOffers.RepriceFollowersAsync`).
- **Mağaza Fiyatları** değişen etkin teklifler için fiyat gönderim işi açar — ama yalnız bağlantının otomatik fiyat **ve**
  stok yazması açıksa (`ProductTransferService.cs` › `EnqueuePriceChangesAsync`).
- Kolon profilleri bir **işleyiş ayarıdır**, hiçbir sıfırlamada silinmez (10).

### 3.13 Yayınlama ve güncelleme

_Son doğrulama: 9 Aralık 2026._

**Yayınla** (4. adım): mağaza kartları seçilir; düğme **Yayınla** (yeni kartta **Ürünü Oluştur**). Sıra: ürünü kaydeder →
seçili mağazalara kanal fiyatı yazar → her renk kartı için yayın işi açar; zaten yayında ya da yayını sürmekte olan kart
atlanır (pazaryerinin kabul edip onayını beklediği "Onay Bekliyor" kartı da sürüyor sayılır, yeniden gönderilmez;
  `publication-status.ts` › `isPublicationStatusPending`) (`product-publication-submit.ts` › `marketplacePublishLines`; `ProductEditorSaveService.cs` › `UpdateProductAsync`).

- Hazırlık kontrolleri: Temel Ürün Verileri, Görsel Kalitesi, Varyant Bilgileri, Kategori ve Seçenekler, Varyant Görselleri,
  Web Color (Trendyol). Zorunlu eksiği olan kart seçilemez (**Zorunlu Eksik**); "Kategori Eşle" ve "Şimdi eşle" (**Eksik
  Değer Eşlemeleri**) buradan açılır. Başlık uzunluğu, barkod biçimi, KDV gibi kurallar yalnız sunucuda denetlenir ve
  gönderimden sonra hata olarak döner.
- Yayın kartı adımları: **Hazırlık → Gönderim → Onay → Yayında**. Pazaryeri onayı 7 gün yoklanır: ilk 1 saat 15 dk, ilk 6 saat
  30 dk, ilk 48 saat 2 saat, sonra 6 saatte bir. Süre dolarsa `PRODUCT_APPROVAL_DEADLINE_EXPIRED` ile elle kontrole düşer
  ve zile bildirim gelir (`ProductApprovalReconciliationPolicy.cs` › `PendingRecheckDelay`).
- Toplu: Ürünler › **Platformlara Yayınla**; tek seferde en çok 1000 kart; eksik pazaryeri fiyatı genel fiyattan doldurulur.

**Hızlı Güncelle ve Platformlarda Güncelle:**

- **Hızlı Güncelle**: pencere açmadan, ayar okundaki **Platformlarda Güncelle** penceresinde en son **Kaydet**lenen alan ve
  mağaza seçimini gönderir. Ayar yoksa yalnız **Fiyat + Stok** gider. **Seçim hesap başına sunucuda saklanır**
  (`GET/PUT /settings/platform-update`; doğrulanır, İşletme de kaydedebilir); her cihaz aynı seçimi gönderir. Tarayıcıda
  kalmış eski yerel seçim bir kez sunucuya taşınır (`use-platform-update-choice.ts` › `usePlatformUpdateChoice`; `PlatformUpdateChoiceSchema.cs` › `PlatformUpdateChoiceSchema`).
- Pencere alanları: Ürün Bilgileri (Ürün Adı, Açıklama, Görseller, Kategori Özellikleri, Garanti Süresi), Kargo ve Teslimat
  (Desi, Teslimat Süresi), Satış Bilgileri (Fiyat, Stok, KDV Oranı). **Kaydet** seçimi saklar, **Gönder** saklar ve gönderir.
  Gönder'e basmadan önce pencere kapalı **Dış Yazma Ana Anahtarı**'nı ya da PttAVM'nin kapalı **Manuel Dış Yazmalar**
  iznini uyarı olarak gösterir (Kaydet yine seçimi saklar); elle başlatılan fiyat/stok gönderiminin otomatik yazma kapalıyken
  de gittiğini pencere, Hızlı Güncelle ipucu ve yayın adımı söyler. Shopify'da seçilen alanlar gönderimi daraltmaz, kartın
  tamamı gider ve pencere bunu yazar.
- İkisi de önce formu kaydeder, sonra her renk kartı için ürün bilgisi işi ve fiyat/stok işi açar. Pazaryerinde olmayan renk
  gönderilmez: "…renk bu mağazada yok…; önce Yayınla ile gönderilmeleri gerekir."
- Toplu: Ürünler › **Platformlara Güncelle**: kaydetmez, teklif yazmaz; yalnız mağazada yayında/eşleşmiş ürünleri gönderir;
  taslak ve zorunlu eksikli ürünler tutulur.
- **Otomatik fiyat/stok kapalıyken de** bu düğmeler fiyat ve stoğu gönderir; yalnız Dış Yazma Ana Anahtarı'na bakarlar
  (`PriceStockSendPolicies.cs` › `PanelPriceStockSendPolicy`; `InventoryService.cs` › `PanelPriceStockSendPolicy`).
  Hepsiburada test (SIT) bağlantısındaki fiyat-stok yüklemesi de bu kapıdan geçer: iki anahtar kapalıyken reddedilir
  (`InventoryService.cs` › `EnqueueHepsiburadaStagePriceInventoryAsync`; `PriceStockService.SyncPriceInventory.cs` › `CheckSubmitGates`).

| Platform | Gönderilebilen | Not |
|---|---|---|
| Trendyol | Ad, Açıklama, Görseller, Kategori Özellikleri, Desi, KDV, Teslimat; Fiyat, Stok | Garanti gitmez; onaysız üründe tüm kart gider |
| Hepsiburada | tek paket: Ad, Açıklama, Görseller, Özellikler, Garanti, Desi, KDV; Teslimat ayrı; fiyat yalnız satış | hbSku bağı olmayan varyant (Hepsiburada'da henüz yok) gönderilmez, adıyla bildirilir (`HEPSIBURADA_VARIANT_NOT_LISTED`); rengin hiçbir varyantı bağlı değilse `HEPSIBURADA_HB_SKU_REQUIRED` |
| Shopify | seçim ne olursa olsun tüm model kartı tek istekte | ayrı fiyat/stok işi yok |
| Pazarama | yalnız KDV + Fiyat/Stok | içerik güncellenmez |
| N11 | Açıklama, Kategori Özellikleri, KDV, Teslimat; Fiyat + Stok | ad, görsel, marka, kategori, barkod, desi API ile değişmez |
| PttAVM | Ad, Açıklama, Görseller, Garanti, Desi, Teslimat, KDV; Fiyat + Stok | özellik gitmez; **Manuel Dış Yazmalar** izni gerekir |

(`platform-update-fields.ts` › `profiles`; `MarketplaceProductContracts.cs` › `SupportedBy`)

### 3.14 Ürün Hareketleri (ürün etkinlik logu)

_Son doğrulama: 9 Aralık 2026._

Yer: İşlem Takibi › Loglar › **Ürün Hareketleri** (diğer sekme **Pazaryeri Gönderimleri**) (`OperationLogs.tsx` › `OperationLogs`).

- Kolonlar: Zaman, Ürün, Değişiklik, Kaynak, Platform, Kullanıcı. İlk sayfa 30 sn'de bir yenilenir.
- Tür: **Stok, Fiyat, Durum, İade, Ürün Bilgisi**. Hareket Türü: Satış, Sipariş İptali / Değişikliği, Stok Yetersiz, Stok Düzenleme,
  Açılış Stoğu, Pazaryeri Stoğu, İade Stoğa Eklendi, İade Stoğa Eklenmedi, Mağaza Fiyatı, Panel Fiyatı, Satış Durumu.
  "İlk Fiyatları Göster" varsayılan kapalı (`product-activity.ts` › `emptyActivityFilters`).
- Kaynak: Sipariş, İade, Elle, Ürün Düzenleme, Toplu Düzenleme, Fiyat Düzenleme, Excel, Pazaryerinden Çekim, Toplu Yayın,
  İçe Aktarım, Hızlı Güncelle, Platformlarda Güncelle (iki son kaynak mağaza fiyatını artık "Fiyat Düzenleme" değil kendi
  adıyla yazar; 12 Kas'tan önceki satırlar ikisini ayıramaz ve Platformlarda Güncelle sayılır).
- Arama (stok kodu, barkod, model kodu, ürün adı) artık 1000 varyantta kesilmez; eşleşen bütün varyantlar taranır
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

---

## 4. Siparişler, İadeler, Faturalar, Stok ve Ürün Soruları

> (canlı, 12 Kas 2026) Bugün 17:27Z'de `CONNECTION_FULL_RESET` başarıyla çalıştı; bütün bağlantılar `DISABLED` ya da
> `DELETED`. Sipariş, iade, fatura, stok kalemi, stok defteri ve soru tabloları **boş**. Davranışlar koddan anlatılıyor.

Sık geçen dosyalar: `MarketplaceSalesService.cs` (sipariş/iade servislerinin cephesi; işi `OrderQueryService.*`,
`ReturnDecisionService.*` ve `ShipmentService.*` yapar), `OrderModels.cs`, `ReturnModels.cs`,
`InvoicingBillingService.cs`, `status-labels.ts` (ekran etiketleri), `OrdersPage.tsx`, `ReturnPages.tsx`,
`invoicing/pages.tsx`.

### 4.1 Sipariş ve paket
_Son doğrulama: 9 Aralık 2026._

- Panelde bir **sipariş** bir ya da birden çok **paket** taşır. Sipariş durumu paketlerin durumlarından türetilir; sekme
  sayaçları da paket bazında sayılır (`OrderModels.cs` › `ShipmentPackageStatusPolicy.Aggregate`; `OrderQueryService.OrderList.cs` › `PackageStatusesForOrderTab`).
- **Paket durumları**: New, Processing, OnHold, ReadyToShip, Shipped, Delivered, PartiallyCancelled, Cancelled,
  Undelivered, ReturnInTransit, Returned, ManualReview, PaymentPending (`OrderModels.cs` › `ShipmentPackageStatus`).
- **Birleştirme kuralı**: bir paket ManualReview ise sipariş ManualReview olur. Yoksa iş bekleyen paketlerden **en erken
  aşamadaki** kazanır (bölünmüş siparişte biri teslim edilmiş, öteki yeniyse sipariş "Yeni" görünür). Ardından
  PaymentPending, ardından hâlâ hareket eden paketlerden en ileri olanı. Hepsi iade edilmişse Returned, değilse Cancelled.
- **Geçişler**: pazaryeri ara adım atlayabilir (NEW → SHIPPED); ileri doğru geçiş her zaman kabul edilir. Cancelled ve
  Returned son durumlardır (`OrderModels.cs` › `ShipmentPackageStateMachine`).
- **Yerini başkasına bırakmış paketler** artık sayılmaz: bölünen ana paket, yeniden gönderimin asıl paketi, panelin bozduğu
  Hepsiburada paketi, Trendyol'un ödeme beklerken verdiği "0" numaralı yer tutucu paket (`OrderModels.cs` › `ShipmentPackageSupersession`).

**Platform durum eşlemeleri:**

| Platform | Eşleme | Kaynak |
|---|---|---|
| Trendyol | `Awaiting`/`Verified` → PaymentPending (ödeme, askı değil). `UnPacked` → Cancelled (bölünen ana paket). `AtCollectionPoint` → Shipped. `UnDeliveredAndReturned` → Returned; ekranda müşteri iadesinden ayrılır: halka **Teslim Edilemedi**, sipariş durumu satırı **İade Döndü** yazar (müşteri iadesi **İade Edildi** kalır; `order-delivery.ts` › `undeliveredReturn`). | `OrderModels.cs` › `TrendyolShipmentPackageStatusPolicy` |
| Genel tablo (Trendyol, N11, Pazarama, PttAVM) | `Created` → New; `Picking` → Processing; `Invoiced`/`Packaged`/`ReadyToShip` → ReadyToShip; `Shipped`/`InTransit` → Shipped; `Cancelled`/`UnSupplied` → Cancelled; `CancelRequested` → OnHold. **Tanınmayan her değer → ManualReview.** | `OrderModels.cs` › `ShipmentPackageStatusPolicy` |
| Pazarama | Ürün durum kodu önce ara isme çevrilir: 3 Created, 12 Picking, 18 CancelRequested (askıya düşer), 6/13 Cancelled, 5/16/19 Shipped, 11/7/9 Delivered, 14 Undelivered, 8/10 Returned. Başka kod → ManualReview. | `PazaramaOrderMapper.cs` › `ItemStatus` |
| PttAVM | `kargo_yapilmasi_bekleniyor` Created; `havale_onayi_bekleniyor`/`onay_surecinde` Awaiting; `gonderilmis` Shipped; `gondericisine_teslim_edildi` Returned; `tamamlandi` Delivered; `iptal`/`odeme_gecersiz` Cancelled; `iade` Returned. | `PttAvmOrderMapper.cs` › `LineStatus` |
| Hepsiburada | `Open`/`Unpacked` New; `Packaged`/`Invoiced` ReadyToShip; `Undelivered` "Teslim Edilemedi" (5 Kas'tan beri; önceden "Askıda"). Paketsiz siparişte durum okunamazsa **ManualReview**, asla "Yeni" değil. Paket düzeyinde `Unpacked` = bozulan paket = Cancelled. | `OrderModels.cs` › `HepsiburadaOrderLifecycleStatusPolicy`; `OrderModels.cs` › `HepsiburadaShipmentPackageStatusPolicy` |
| Shopify | `UNFULFILLED` New; `FULFILLMENT_FAILED`/`UNKNOWN` ManualReview. Shopify'da sipariş durumu panelden elle de değiştirilebilir: elle verilen durum, pazaryeri durumu o andaki hâlinde kaldığı sürece (not ya da etiket değişikliği geri almaz) ya da pazaryeri siparişi o günden beri değiştirmediği sürece geçerli kalır; pazaryeri durumu değişirse sipariş yeniden pazaryerini izler. Pazaryeri siparişe dokunup durumu değiştirmediğinde geçmişe, elle durumu o zamanın tarihiyle yineleyen yeni bir satır eklenir (geçmiş yalnız eklemelidir, elle satır değiştirilmez). | `OrderModels.cs` › `ShopifyShipmentPackageStatusPolicy` |

**Hepsiburada'ya özel:** bir aydan eski, paketi olmayan ve durumu doğrulanmamış Hepsiburada siparişleri listede ve
sayaçlarda gizlenir; ekranda "Paket bilgisi doğrulanmadı" yazar (`OrderModels.cs` › `OpenOrderLifecyclePolicy.IsHepsiburadaOrderUnverifiedWithoutPackage`; `OrderReferenceRow.tsx` › `isHepsiburadaUnverifiedWithoutPackage`).

### 4.2 Siparişler sayfası
_Son doğrulama: 9 Aralık 2026._

**Sekmeler** (`order-status-tabs.ts` › `orderStatusTabs`):

| Sekme | Neyi listeler |
|---|---|
| Tümü | Her sipariş |
| Yeni | New paketi olan siparişler ve paketsiz yeni Hepsiburada siparişleri |
| İşleme Alınanlar | Processing ve ReadyToShip paketler |
| Kargoda | Shipped paketler (teslim edilemeyen paket yalnız **Teslim Edilemedi**'de; `OrderQueryService.OrderList.cs` › `PackageStatusesForOrderTab`) |
| Teslim Edildi | Delivered |
| İptal | Tamamen iptal edilenler, iptal edilmiş bölünmüş paketler (Shopify hariç) ve iptal adedi olan satırlar |
| Yeniden Gönderimler | Trendyol'un "yeniden gönderim" işaretli paketleri ve sahibin elle eklediği yeniden gönderimler; filtre "Kargoya Verilmeyenler" |
| Askıda | OnHold paketler ve askıdaki paketsiz Hepsiburada siparişleri |
| Kısmi İptal | Tamamen iptal edilmemiş ama satırında iptal adedi olan her sipariş; teslim edilmişler dahil (1 Kas kararı) |
| Teslim Edilemedi | Undelivered |
| İnceleme Gerekli | ManualReview paketler ve durumu okunamayan paketsiz siparişler |
| **Bekleyen İşler** (sekme satırında Yeni'nin solunda her zaman durur) | Depo kuyruğu: NEW, PROCESSING, READY_TO_SHIP, PARTIALLY_CANCELLED, MANUAL_REVIEW; yalnız etkin (`ACTIVE`/`VERIFIED`/`CONNECTED`) bağlantılarınkiler. Menü rozeti ve Genel Bakış kartı açar (`DashboardModels.cs` › `DashboardMetricPolicy`; `DashboardReadService.cs` › `PendingOrderMetricsQuery`). |
| **Geciken** | Bekleyen İşler içinden kargoya verme süresi (`ShipmentDueAt`) **geçmiş** olanlar (`DashboardReadService.cs` › `LateOrderMetricsQuery`) |

**İade Edildi, İadede, Ödeme Bekleniyor ve Doğrulanmadı sekmeleri gelmeyecek** (sahip kararı, 13 Kas 2026): ödeme bekleyen
(Trendyol) ve iadedeki siparişler ve sayıları **Tümü**'nde kalır; sunucu `RETURNED`, `RETURN_IN_TRANSIT`, `PAYMENT_PENDING`,
`UNVERIFIED` sayaçlarını yine sayar ama sekme satırı bunları listelemez (`order-status-tabs.ts` › `orderStatusTabs`;
`OrderQueryService.OrderSummary.cs` › `OrderSummaryTabs`). Satırdaki kırmızı süre uyarısı süreye **24 saatten az kalmış** (ya da geçmiş) siparişi gösterir;
üzerine gelince "Süre Doluyor" yazar. "Geciken" yalnız süresi **geçmiş** siparişe denir (`order-delivery.ts` › `dueLineTitle`).
İade edilmiş ya da iade yolundaki siparişte kargo süresi sayılmaz, "gün gecikti" yazmaz: satır **İade Edildi** (teslim
edilemeyip dönen Trendyol paketinde **İade Döndü**) ya da **İade Yolda** der (Askıda ve Ödeme Bekleniyor da süreden muaftır; `order-delivery.ts` › `deliveryText`).
Bir sipariş durumu sekmede, satırdaki halkada, dışa aktarmada ve Shopify durum penceresinde **aynı adla** yazılır: Askıda,
İnceleme Gerekli, Ödeme Bekleniyor, Doğrulanmadı (`order-status-tabs.ts` › `orderStateNames`).

**Özet kartları** (hepsi "N Paket" sayar; `OrderMetricCards.tsx` › `OrderMetricCards`):

- **Yeni Sipariş** "N Paket | M Adet Ürün" (adet = sipariş − iptal); üzerine gelince mağazalar ve kargo firmaları.
- **İşleme Alınan**; **Geciken** (sayı varsa kırmızı ve yanıp söner; bu sayfada tıklanmaz).
- **Mikro İhracat Sipariş**: İstanbul günüyle bugün gelen ve kargoya verilmemiş mikro ihracat siparişleri.
- **İptal**: bugün tamamen ya da kısmen iptal edilenler; kısmi varsa ek rozet "N Kısmi İptal | M Adet Ürün".
- **Yeniden Gönderim**: kargoya verilmemiş yeniden gönderimler; panelin bulduğu paketler ile sahibin elle eklediği
  yeniden gönderimlerin toplamı. Elle ekleme köşedeki dişliden yapılır ("Yeniden Gönderim Ekle": pazaryeri ve sipariş
  numarasıyla). Eskiden elle yazılan sayı varsa rakamın yanında "Eski Hatırlatma: N" yazar; sayıya eklenmez, sahip
  temizleyene kadar durur. Gerekçe: Trendyol yeniden gönderim paketini her zaman döndürmüyor (`resend-reminder.ts` › `useResendReminder`).

**Filtreler** (`OrdersPage.tsx`): Kargo; Fatura durumu (Fatura Bekliyor, Fatura İletiliyor, Fatura İletilemedi,
İnceleme Gerekli, Faturası Mevcut, Fatura Oluşturulamadı ya da Alıcı Reddetti, Fatura Sonucu Belirsiz, Fatura İptal); Fatura Türü (Bireysel,
Kurumsal, Kurumsal · Vergi No Yok); Bölge (Türkiye, Mikro İhracat, Belirsiz); Kısmi İptali Olanlar; Etiketi Yazdırılanlar /
Yazdırılmayanlar. Arama: sipariş numarası, ürün adı, stok kodu, barkod. **Rakamlardan oluşan arama müşteri kaydında
aranmaz** (kimlik ve telefon numarası güvenliği; `OrderQueryService.OrderList.cs` › `SearchesCustomerSnapshot`).

**Alıcı tipi** ("Bireysel", "Kurumsal", "Kurumsal · Vergi No Yok"): faturanın kendi kuralıyla hesaplanır ve siparişe
kaydedilir; filtre ve etiket aynı değeri okur (`OrderBuyerTypes.cs` › `OrderBuyerTypes`). Pazaryerinin açıkça bildirdiği tür önce gelir
(Trendyol `commercial`; N11/Pazarama `invoiceType`; PttAVM `FaturaTip`). Vergi numarası olmayan ya da sağlama hanesi
tutmayan kurumsal alıcı "Kurumsal · Vergi No Yok" olur.

**Hepsiburada** alıcı türü bildirmez; `11111111111` kimliği tek başına "bireysel" demek değildir (16 Kas 2026). Fatura
nesnesine göre: yer tutucu `11111111111` + vergi numarası ve vergi dairesi yok → bireysel; yer tutucu kimlik + geçerli 10 haneli VKN + vergi
dairesi → kurumsal; başka her bileşim (dairesiz VKN, yalnız daire, geçersiz ya da 11 haneli
numara, gerçek TCKN + vergi numarası) → belirsiz, fatura `EFATURAM_RECIPIENT_KIND_UNKNOWN` ile durur ve sahip karar verir
(`TrendyolEFaturamCanonicalPayload.cs` › `HepsiburadaBuyerEvidence`). Her pazaryerinde ek koruma: siparişte geçerli şirket
VKN'si varken fatura `11111111111`'e kesilecekse kesim durur (`EFATURAM_RECIPIENT_PLACEHOLDER_FOR_CORPORATE`;
`InvoiceIssuePolicy.cs` › `RecipientPlaceholderForCorporate`).

**Satır işlemleri** (`OrderReferenceRow.tsx` › `actionItems`):

- **İşleme Al**: yalnız NEW siparişte ve yalnız Trendyol, N11, Pazarama, Hepsiburada'da görünür; PttAVM ve Shopify'da
  düğme yoktur (`order-status-tabs.ts` › `canTakeOrderIntoWork`; `OrderReferenceRow.tsx` › `canTakeIntoWork`). Trendyol, N11 ve Pazarama'da pazaryerine "Picking"
  gönderir (`ShipmentService.ShipmentActions.cs` › `ProcessShipmentInstantAsync`). Ödeme bekleyen paket işleme alınamaz ("Trendyol ödeme onayı vermeden sipariş
  işleme alınamaz.", `MarketplaceEndpoints.InstantProcess.cs` › `InstantProcessOrderAsync`); paket bulunamazsa sipariş önce anında yenilenir
  (`MarketplaceEndpoints.InstantProcess.cs` › `InstantProcessOrderAsync`). Bu yenileme (tek siparişlik `*_ORDER_SYNC`, tetikleyici **Kullanıcı**) bir iş olarak açılır,
  baştan isteğe kiralı yazılır ve sonucuyla kapanır (`InstantOrderReadRunner.cs` › `RunAsync`); **İşlem Takibi**'nde görünür, cevap eskisi gibi okumanın kendi sonucudur.
  Tek deneme: Worker aynı okumayı ikinci kez yalnız sunucu testin ortasında kapanırsa, süre sınırı dolarsa ya da beklenmedik bir istisna olursa çalıştırır; okuma aynı siparişi
  ikinci kez okuyunca satır, stok hareketi, bildirim ya da "oluştu" olayı eklemez (yalnız siparişin ve paketin güncelleme zamanı yenilenir). Mağazada sipariş kilidini tutan bir iş varsa
  (zamanlanmış okuma, webhook) tık "sipariş okuması meşgul" (503) cevabı alır ve iş iptal edilir; tık sürerken o mağazanın zamanlanmış okumaları sırasını bekler. Elle başlatılan bu okumanın
  başarısızlığı yalnız ekranda görünür, Sorun sütununa, Sorun Kayıtları'na ve zile düşmez (`OpenJobFailures.cs` › `Open`). Aynı kuralla (`InlineJobKeys.cs` › `ExcludingInlineRuns`)
  Entegrasyon Durumu'nun hücreleri tıkın işini ne "son başarı" ne "sorun" sayar (tek siparişlik okuma takılmış bir akışı canlı göstermez, başarısızlığı hücreyi bozmaz), eski bir zamanlanmış hatayı da kapatmaz
  ve zamanlayıcı onu "sırada bir okuma var" diye saymaz. Akışın sağlığını imleçten okuyanlar (sipariş tazelik kapısı, okuma takıldı alarmı, API Sağlığı gecikmesi) bu işlere zaten bakmaz. Şart: dış yazma ana anahtarı ve **Kargo İşlemleri** izni açık.
  Hepsiburada'da aynı düğme **Paket Oluştur**'u çalıştırır. Sunucu PttAVM'de yine de reddeder
  (`SHIPMENT_ACTION_UNSUPPORTED`, `ShipmentService.ShipmentActions.cs` › `ProcessShipmentInstantAsync`).
- **Paket Oluştur**: yalnız Hepsiburada, sipariş henüz kargoya verilmemişse.
- **Başka Kargo Firması İle Gönder**: yalnız Trendyol, paket kargoya verilmeden önce; ödeme bekleyen, iptal ya da iade
  sürecindeki siparişte çıkmaz (`order-page-helpers.tsx` › `canChangeOrderCargo`).
- **A4 Etiketi Yazdır / Sticker Etiketi Yazdır**: yalnız NEW, PROCESSING, READY_TO_SHIP ve paket varsa. Mikro ihracat
  siparişinde fatura kesilmeden etiket yazdırılamaz. İlk yazdırma zamanı sunucuya kaydedilir ve her bilgisayarda
  "Yazdırıldı" görünür (`MarketplaceEndpoints.cs` › `label-printed`). Etiket düzeni: Sistem Ayarları › Kargo Ayarları (7.3).
- **Kargo Takip**: SHIPPED ya da UNDELIVERED siparişte, takip numarası varsa.
- **İptal Et** her zaman pasif: "Sipariş iptali pazar yerinin panelinden yapılır."
- **Fatura menüsü**: fatura bekleniyorsa "Fatura Oluştur", "Fatura Bilgileri", "Fatura Yükle" (Shopify'da ayrıca "Fatura
  Durumunu Değiştir"); fatura varsa "Faturayı Gör", "Fatura Bilgileri" ve "Fatura İptal Et". **Fatura İptal Et** panelde kesilmiş faturanın
  detayını (`/invoices/{id}`) açar; e-Arşiv iptali orada istenir (4.4). Panelde kesilmemiş faturada (`invoiceId` yok) pasiftir
  ve ipucu bunu söyler (`OrderReferenceRow.tsx` › `invoiceItems`).
- Boş alan metinleri: Paket No "Bekleniyor" (HB'de "Henüz paketlenmedi"); Takip No "Takip no bekleniyor".

### 4.3 İadeler
_Son doğrulama: 9 Aralık 2026._

**Durumlar** (`ReturnModels.cs` › `MarketplaceReturnStatus`; etiketler `status-labels.ts`):

| İç durum | Gelen ham durumlar | Ekranda |
|---|---|---|
| Requested | NEWREQUEST, takip linki olmayan CREATED | Talep Oluşturuldu |
| InTransit | takip linki olan CREATED | Taşımada |
| ActionRequired | WAITINGINACTION, AWAITINGACTION, AWAITINGPREAPPROVAL, INANALYSIS, WAITINGFRAUDCHECK, Shopify REQUESTED, n11 REQUESTED/PENDING/PENDED/APPROVAL_WAITING | Aksiyon Bekliyor |
| Approved | ACCEPTED/APPROVED, Shopify OPEN | Onaylandı |
| Rejected | REJECTED, Shopify DECLINED | Reddedildi |
| Disputed | UNRESOLVED, INDISPUTE | İhtilaflı |
| Completed | COMPLETED/REFUNDED, Shopify CLOSED | Tamamlandı |
| AwaitingShipment | müşteri iadeyi henüz göndermemiş | Kargo Bekliyor (`status-labels.ts` › `AWAITING_SHIPMENT`) |
| Unknown | tanınmayan her ham durum; Onayla/Reddet çıkmaz, sorun kaydı açılır | Bilinmiyor |
| (görünüm) | Talebin satırlarından bir kısmı onaylanmış, bir kısmı reddedilmiş | **Kısmen Onaylandı** |

**n11 "Talep Geldi"** (9 Ara 2026): n11'in `REQUESTED` ("İade Talebi Geldi") talebi satıcının cevabını bekler (n11 panelinde "Onay Bekleyenler";
Onayla, Ret Talebi Oluştur, Erteleme Talep Et). Daha önce "Talep Oluşturuldu"ya düşüp işlemsiz kalıyordu; artık **Aksiyon Bekleyen**'dedir
ve onay/ret düğmeleri çıkar. n11'in belgelerinde olmayan her durum kelimesi **Bilinmiyor** kalır (başka pazaryerinin tanıdık bir kelimesi
olsa bile n11'e ait işaretlenir, tanınmış sayılmaz) (`N11Returns.cs` › `CanonicalStatus`; `ReturnModels.cs` › `MarketplaceReturnStatus`).

"Kısmen Onaylandı" **iade talebinin** durumudur, faturanın değil. N11 ve Pazarama her ürün için ayrı talep açtığı için
kısmi onay sipariş düzeyinde de hesaplanır (`ReturnDecisionScope.cs` › `OrderReturnPartialApprovalPolicy`).

**İadeler sayfası** (`ReturnPages.tsx`):

- Sekmeler: Tüm İadeler, Talep Oluşturulan, Kargoya Verilen, Aksiyon Bekleyen, Onaylanan, Reddedilen, Analiz, İhtilaflı,
  Askıda İadeler (`ReturnPages.tsx` › `tabs`). Onaylanan = Approved, Completed, Kısmen Onaylandı; Reddedilen = Rejected **ve
  iptal**; tanınmayan her durum "Analiz"e düşer.
- Kartlar: Aksiyon Bekleyen, Kargolanmayı Bekleyen Red, Bugün Onaylanan, Bugün Reddedilen ("bugün" İstanbul 00:00'dan).
- Tabloda ürün resmi Siparişler tablosundakiyle aynı **76 × 114** boyuttadır (`rr-components.css` › `--rr-thumb-w`). **Kargo** sütunu
  Pazarama iade kargo kodunu ön eksiz, çıplak gösterir (açıklaması üzerine gelince çıkar); sipariş hücresi adını korur
  (`ReturnPages.tsx` › `PAZARAMA_RETURN_CODE_HINT`). Pazarama iadelerinde "talep edildi" ile "depoya ulaştı" ayrılamaz (`.claude/skills/marketplace-docs/pazarama.md` › "Return progress").
- Genel Bakış'taki "Bekleyen İadeler" yalnız **Aksiyon Bekliyor** talepleri sayar.
- **Listeye girmeyenler**: pazaryerinin iptal ettiği talepler, etkin olmayan bağlantıların talepleri, Hepsiburada'nın iade
  geçmişi penceresinden eski Hepsiburada talepleri (`OrderQueueQueries.cs` › `OrderQueueQueries.ListedReturns`).
- **İade Senkronizasyonu** düğmesi Trendyol, Hepsiburada, N11, Pazarama, PttAVM ve Shopify bağlantılarını kapsar
  (`return-sync.ts` › `activeReturnSyncConnections`). Zamanlanmış iade okuması canlıda 10 dakikada birdir (`ScheduleCadencePolicies.cs` › `ReturnCadencePolicy`); ayrıca kısa/günlük
  uzlaştırmalar var (2.3).

**Karar: onay ve ret**

- **Kapsam**: Trendyol'da satır bazında; Hepsiburada ve Shopify'da talep bütün olarak (satır seçmek reddedilir)
  (`ReturnDecisionScope.cs` › `ReturnDecisionScope`).
- Düğmeler: **Onayla** ve **Reddet**; Hepsiburada ön onay aşamasında ayrıca **İnceleme İçin Geri Gönder**. Gönder düğmesi
  "İadeyi Onayla", "Ret Kararını Gönder" ya da "İnceleme Talebi Oluştur" yazar; önce özet penceresi açılır. Uyarı:
  "Gönderilen ret geri alınamaz".
- **Ret formu**: ret nedeni pazaryerinin kendi listesinden; açıklama zorunlu, en çok 500 karakter.
- **Kanıt** ("Kanıt (PDF/JPEG/PNG, En Fazla 10 MiB)"): Hepsiburada ve N11'de istenmez; diğerlerinde ret nedeni kanıt
  istiyorsa en az bir dosya şart. Neden listesi okunamazsa yalnız Trendyol'un 1651, 451, 2101 nedenleri kanıtsız geçer.
  Pazarama: en çok 3 fotoğraf; 10 ve 11 dışındaki nedenler fotoğraf ister.
- **N11 reddi**: 41 numaralı neden ("İade Ürün Mağazaya Ulaşmadı") dışında "Geri Gönderim Kargo Firması" ve "Geri Gönderim
  Takip Numarası" zorunlu.
- **Gönderimi engelleyenler**: dış yazma ana anahtarı kapalı (`EXTERNAL_WRITES_DISABLED`); **İade Kararları** izni kapalı;
  Hepsiburada'da iade yazma yeteneği doğrulanmamış; Hepsiburada'nın "MissingInvoice" nedenli talebi; aynı satırlar için
  önceki karar sonuçlanmamış (`RETURN_DECISION_IN_PROGRESS`) (`ReturnDecisionService.Decisions.cs`).
- **Toplu karar** ("Toplu İade Onayı" / "Toplu İade Reddi"): yalnız Aksiyon Bekleyen sekmesinden; **en çok 50 iade** seçilebilir (fazlasında düğmeler kapanır ve kaç iadenin seçimi
  kaldırılacağı yazılır; `return-bulk-approve.ts` › `bulkDecisionLimit`); Hepsiburada ön onay talepleri girmez; toplu retde tek pazaryeri seçilmeli; kanıt isteyen nedenler listelenmez (kalmazsa "Bu iadeleri tek tek
  reddedin"); her talep ayrı istek.

**Stoğa geri alma** — iki ayrı yol:

1. **Onay penceresi**: ürün başına **Stoğa Ekle** anahtarı ve adet seçimi; pencere "Stoğa Eklenecek: +N adet" yazar (üstte tüm ürünler için **Tümünü Stoğa Ekle**). Ekleme **bekletilir**: pazaryeri onayı
   kesinleşince uygulanır, talep reddedilir ya da iptal olursa düşer
   (`ReturnPendingStock.cs` › `ReturnPendingStock.SettleAsync`). Ürün yerel stok kaydıyla eşleşmiyorsa "Yerel stok kaydıyla eşleşmiyor." uyarısı çıkar.
2. **İade detayında stok kabulü** ("İade Paketi Ürünleri ve Stok Kabulü"): **Satılabilir — Stoğa Ekle** eldeki stoğu
   artırır (`RETURN_PASS`); **Karantina — Stoğa Ekleme**, **Hasarlı — Stoğa Ekleme**, **Teslim Alınmadı** yalnız kayıt
   tutar. Detaydaki "Stok otomatik artmaz…" uyarısı bu yol içindir.

Koşullar: stok yalnız onaylanmış satıra eklenir; toplam iade adedini aşamaz; konum her zaman ana depo (`MAIN`), kayıt yoksa
`INVENTORY_MAPPING_REQUIRED` (`ReturnDecisionService.Disposition.cs` › `ApplyDispositionAsync`). Stoğa eklenen adet pazaryerine yalnız otomatik stok
yazması açıksa gider; bugün hepsinde açık.

**Kısmi iade, değişim, Hepsiburada para iadesi**

- **Açık talep onaylanana kadar iade sayılmaz** (`OrderLineReturnPolicy.cs` › `OrderLineReturnPolicy`). **Hepsiburada'da değişim iade sayılmaz**; değişim talebi yalnız para iadesiyle
  (`REFUNDED`) kapanırsa iade sayılır. Trendyol'da kabul edilen değişim talebi para iadesi olabileceği için önceden olduğu gibi iade sayılır
  (`ReturnModels.cs` › `ReturnCustomerRequestPolicy.CountsAsReturn`).
- **Hepsiburada'da "Para İadesi / Değişim" kararı gerekir**: müşteri para iadesi istemişse seçim sunulmaz, "Müşteri İsteği: Para İadesi"
  yazar ve talep para iadesi olarak onaylanır; değişim ya da bilinmeyen istekte seçim kalır, müşterinin isteği talepten okunup ön seçilir; bilinmiyorsa
  "Müşteri isteği bilinmiyor; göndermeden önce seçin." (`ReturnFinalizedWithChoice.tsx` › `ReturnFinalizedWithChoice`).
- **Değişimle kapanan Hepsiburada talebi**: daha önce iletilmiş **aynı fatura linki** Hepsiburada'ya kendiliğinden yeniden
  gönderilir; yeni fatura kesilmez, E-Faturam'a gidilmez. Paket kesin bilinmiyorsa ya da fatura iletim anahtarı kapalıysa
  hiçbir şey gönderilmez, sahibe not bırakılır (`HepsiburadaExchangeInvoiceResend.cs` › `HepsiburadaExchangeInvoiceResend`).
- **Pazaryeri talebi iptal ederse**: karar, kanıt ya da stok hareketi yoksa kayıt silinir; varsa "iptal" olarak saklanır ve
  `RETURN_CLAIM_CANCELLED_WITH_HISTORY` sorunu açılır ("…Stoğa eklenen adetleri kontrol edin."); kapatılan sorun yeniden
  açılmaz (`CancelledReturnClaimCleanup.cs` › `RemoveOrRetainAsync`).
- **İade etiketi**: yalnız reddedilmiş talepte ve müşteriye geri gönderim paketi yoksa (`return-label-visibility.ts` › `canPrintReturnLabel`).
- Pazaryerine özel: N11 her talep tek ürün; Pazarama'da "incelemeye gönder" yok; **PttAVM'de
  iade servisi yok**, panelden karar gönderilemez.

### 4.4 Faturalar
_Son doğrulama: 9 Aralık 2026._

**Temel kural: panel kendiliğinden fatura kesmez.**

- Fatura politikası `AutoSubmit = false`, tetikleyici "elle onaylandı" yazılır (`InvoiceLineResolver.cs` › `ManualPackagePolicy`). (canlı:
  `billing.invoice_policies` 2 satır, ikisinde de `AutoSubmit=f`.)
- Kesim yalnız önizlemedeki **Onayla ve Faturayı Kes** (çoklu: "Onayla ve Faturayı Kes (n)") ile yapılır
  (`InvoiceWorkspacePreviewModal.tsx` › `InvoiceWorkspacePreviewModal`); yalnız Sahip ve Yönetici. Canlı sağlayıcıda korumalı işler açık onay ister;
  yoksa "Dış mali işlem için açık onay zorunludur." (`InvoicingEndpoints.cs` › `EnqueueProtected`).
- Yarım saatlik **Fatura Süresi Taraması** (`INVOICE_DUE_SCAN`) fatura **kesmez**: vadesi geçen faturaya uyarı açar,
  düzeltme gerekenleri işaretler, kesilmiş faturaların iletim tekrarlarını kuyruğa alır
  (`InvoiceDueScan.cs` › `ScanDue`).
- **Kendiliğinden olanlar** (yeni mali belge üretmez):
  1. **Kesilmiş faturanın linkinin pazaryerine iletimi** (2 Kas kararı; `InvoiceMarketplaceAutoDeliveryPolicy.cs` › `InvoiceMarketplaceAutoDeliveryPolicy`).
     Şartlar: link hazır, genel ve fatura yazma anahtarları açık, bağlantı aktif ve canlı ortamda, bağlantıda dış yazma açık.
     Hiç kuyruğa alınmamış iletim yalnız kesimden sonraki 14 gün içinde kendiliğinden kurtarılır.
  2. **İletimin otomatik yeniden denenmesi**: 15 dk, 1 sa, 6 sa, 24 sa; en çok 5 deneme; 14 günlük pencere. Pazaryerinin
     **reddettiği** iletim otomatik denenmez (`InvoiceDeliveryAutoRetryPolicy.cs` › `InvoiceDeliveryAutoRetryPolicy`).
  3. Hepsiburada değişiminde aynı linkin yeniden iletimi (4.3).
- Bu yüzden iki kelime ayrı kullanılır: **fatura kesimi** (E-Faturam'da mali belge; hep sahip onayıyla) ve **fatura
  iletimi** (kesilmiş faturanın linkini pazaryerine bildirmek; otomatik).

**Faturalar sayfası** (`invoicing/pages.tsx` › `InvoicesPage`):

- Sekmeler: **Tümü** (iptal edilmiş paketler dışında her şey; onlar yalnız İptaller'de), **Fatura Bekleyen** (fatura
  oluşturulabilir olanlar ve reddedilen, belirsiz, kontrol bekleyen, pazaryerine aktarılamayan ya da inceleme gereken
  faturalar; pazaryerinde fatura görülmüş ya da elle "Faturası Yüklendi" işaretlenmiş olanlar çıkmaz), **Faturalandırılmışlar**,
  **Süresi Yaklaşanlar** (fatura bekleyen ve teslimin üzerinden **4 gün** geçmiş paketler; son kesim tarihi teslim + **7
  gün**), **İncelenecekler** (sahibin gözüne ihtiyaç duyan her satır; sahip işlediği satırı "Çözüldü Olarak İşaretle" ile
  işaretler, bu yalnız bir işarettir), **İptaller** (bütün ürünleri iptal edilmiş siparişler, faturalı ya da faturasız) ve **İadeler** (faturası olup iade
  adedi olan siparişler ve sahibin elle taşıdıkları). Faturasız tamamen iade edilmiş sipariş Fatura Bekleyen'de "Tam İptal" etiketiyle kalır.
  Gizlenenler sekmesi kaldırıldı (1 Ara 2026). (`InvoiceWorkspaceReader.cs` › `MatchesWorkspaceTab`; `DashboardModels.cs` › `DashboardMetricPolicy`;
  `InvoiceNoInvoiceDuePolicy.cs` › `InvoiceNoInvoiceDuePolicy`; `InvoiceReviewContracts.cs` › `InvoiceReviewPolicy`)
- **Sıralama** sunucuda yapılır (varsayılan "En Yeni Faturalar"; son seçim tarayıcıda saklanır). İadeler sekmesinde ayrıca
  "En Yeni İade Onayları" / "En Eski İade Onayları" vardır (sahip, 9 Ara 2026): satır, siparişin onaylanmış ya da tamamlanmış
  iade taleplerinin en son onay tarihiyle (İadeler sayfasının "En Yeni Onay" tarihi) sıralanır; onayı olmayan satırlar iki
  yönde de sona gelir, tarih uydurulmaz. Başka sekmeye geçince o sekme varsayılan sırayla açılır. (`InvoiceWorkspaceReader.cs`
  › `OrderWorkspacePoolAsync`; `InvoiceSortSelect.tsx` › `invoiceSortOptionsFor`)
- Toplu işlemler: "Toplu Fatura Oluştur (n)", "Fatura Durumunu Güncelle (n)" (Shopify siparişleri), İncelenecekler'de "Çözüldü Olarak İşaretle (n)" ve "İşareti Kaldır (n)".
- **Fatura rozetleri** (`status-labels.ts` › `invoiceStatusLabel`): Fatura Bekliyor · Faturası Mevcut · Fatura İletiliyor · Fatura
  İletilemedi · Fatura İşleniyor (Otomatik Yeniden Denenecek) · Fatura Sonucu Belirsiz (kesim sonucu bilinmiyor) · E-Faturam Cevap Bekleniyor · İncelenecek / İnceleme
  Gerekli · Fatura Düzeltme Gerekli · İade Edildi, Fatura Kesilmez · İptal Edildi · Alıcı Reddetti · Fatura Oluşturulamadı · Fatura İptal. Mikro ihracatta
  "Fatura" yerine "İhracat Faturası" yazılır (`status-labels.ts` › `invoiceStatusDisplayLabel`).
- **Fatura durumları** (iç): Draft, Validating, ValidationFailed, Ready, Submitting, UnknownResult, Submitted, Accepted,
  Rejected, MarketplacePending, MarketplaceFailed, Completed, CancellationPending, Cancelled, CancellationRejected,
  AdjustmentRequired, ManualReview, CancelledLocal (`InvoiceModels.cs` › `InvoiceStatus`). ManualReview'dan çıkış yalnız sahibin
  eylemiyle olur: yeniden gönderim ya da kesilmiş e-Arşiv faturanın iptali (`InvoiceModels.cs` › `InvoiceStateMachine`).
- **E-Faturam durum kodları**: 10, 20, 30, 40, 50, 100, 200 → bekliyor; 205 → kabul; 29, 105, 405 → ret; 305 → iptal;
  diğer her kod → inceleme (`TrendyolEFaturamStatusCatalog.cs` › `TrendyolEFaturamStatusCatalog`).

**e-Arşiv mi e-Fatura mı** (`EInvoiceRecipientPolicy.cs` › `EInvoiceRecipientPolicy`; `EInvoiceRecipientResolver.cs` › `ResolveAsync`):

- Bireysel alıcıya sorgusuz **e-Arşiv** kesilir. Kurumsal alıcıda ya da pazaryeri alıcıyı mükellef bildirdiyse **mükellef
  sorgusu** yapılır.
- Mükellef → **e-Fatura** (posta kutusu etiketi seçilir; seçilemezse `EINVOICE_TARGET_ALIAS_UNRESOLVED`). Mükellef değil →
  e-Arşiv (pazaryeri mükellef demişse çelişki: `EINVOICE_TAXPAYER_CONFLICT`). **Bilinmiyor ya da sorgu başarısız → fatura
  durur** ("Türü bilinmeyen fatura kesilmedi…", `EINVOICE_RECIPIENT_REVIEW_REQUIRED`). "Mükellef değil" yalnız sağlayıcının
  belgelenmiş "bulunamadı" yanıtından çıkar.
- Sorgu sonucu 24 saat saklanır ("bilinmiyor" saklanmaz); fatura kesen istek her zaman taze sorgu yapar; kayıtlı tür
  uyuşmazsa `EINVOICE_TAXPAYER_STATUS_CHANGED`.
- Diğer engeller: mikro ihracat ya da TRY dışı para (`INVOICE_EXPORT_FLOW_REQUIRED`), mikro ihracat mı yurt içi mi
  olduğu belli olmayan sipariş (`INVOICE_MICRO_EXPORT_UNKNOWN`, gerekçesiyle), okunamayan ürün satırı
  (`ORDER_LINE_UNREADABLE`), tamamen iade edilmiş ya da tamamen iptal edilmiş sipariş (yalnız sahibin "Bu Sipariş İçin Fatura Gerekmiyor"
  uyarısını onaylamasıyla kesilir; `InvoiceNoInvoiceDuePolicy.cs` › `InvoiceNoInvoiceDuePolicy`).
- **Son kontrol** (sağlayıcıya gitmeden hemen önce; `InvoicePreIssueCheck.cs` › `InvoicePreIssueCheck`): sipariş ya da paket iptal, iade,
  teslim edilmemiş ya da ödeme bekliyor; KDV bilinmiyor; satır, adet, fiyat ya da toplam onaylanandan farklıysa kesim durur
  ve **yeniden sahip onayı** istenir. Panel kalan tutarla kendi başına fatura kesmez.

**KDV oranı** (`InvoiceIssuePolicy.cs` › `InvoiceIssuePolicy.ResolveLineVatRate`): 1) pazaryerinin satıra bildirdiği oran (Trendyol/N11/Hepsiburada `vatRate`, Pazarama
`product.vatRate`, PttAVM `KdvOrani`, Shopify `taxLines.rate`); 2) yoksa ürün kartındaki KDV (yalnız 0, 1, 8, 10, 20); 3) ikisi de yoksa **fatura
durur** ("KDV Oranı Bilinmiyor"). Oran asla 0 varsayılmaz; tahmini, 0 olan ya da eski okumadan kalmış oran da "bilinmiyor".

**Fatura linki iletimi**: dosya değil, **link** iletilir. Hangi linkin gideceğini `MarketplaceInvoiceLinkPolicy` seçer
(sahip kararı, 17 Kas 2026):

- **Trendyol, Hepsiburada, Shopify**: E-Faturam'ın kalıcı belge adresi (panelin PDF'i indirip doğruladığı belgenin
  `PermanentUrl`'i; ayrıntı `.claude/skills/marketplace-docs/efaturam.md` › "Permanent document URL").
- **N11, Pazarama, PttAVM**: panelin kalıcı linki `/api/v1/public/invoice-documents/{token}/invoice.pdf`, çünkü bu
  pazaryerleri belge uzantısıyla biten link ister (PttAVM'de uzantısız link denenmedi).
- Her pazaryeri iletimi gönderdiği linki kendi kaydında saklar (`marketplace_delivery_states.InvoiceLink`); yeniden deneme,
  Hepsiburada değişim iletimi, doğrulama ve link kaldırma o linki kullanır. Politika yalnız henüz linki olmayan iletimin
  linkini seçer.
- E-Faturam linki eksik ya da geçersizse (https değil, 2048 karakterden uzun) iletim durur (`INVOICE_PROVIDER_LINK_MISSING` /
  `INVOICE_PROVIDER_LINK_INVALID`, **Fatura İletilemedi**, **Tekrar Gönder** ile yeniden denenir); panel linkine geçilmez.
- Fatura belgesi kaydı değişmezdir (silinmez, baytı, özeti, dosyası, sağlayıcı kimliği ve zamanı değişmez). Tek istisna (13 Ara
  2026): linksiz saklanmış eski bir PDF kaydı, belge okuması aynı baytları yeniden getirdiğinde E-Faturam linkini bir kez alır
  (boştan dolu değere; başka hiçbir alan değişmeden) ve iletim o linkle kuyruğa girer. Dolu link asla değişmez ya da silinmez;
  farklı bir link gelirse saklı olan kalır (`AppDbContext.cs` › `IsMissingLinkFill`).
- Ayar: `Invoicing:MarketplaceInvoiceLink` = `Provider` (varsayılan) ya da `Panel` (her pazaryerine panel linki); sunucuda
  `production.env` içindeki `MARKETPLACEHUB_INVOICE_LINK_SOURCE` ve yeniden deploy ile değişir. `Panel` dışındaki her değer
  varsayılan sayılır.

Panel linkinin süresi dolmaz; yalnız iptal edilen faturanın linki kaldırılınca kapanır. Link bir anahtar gibidir (oturum
açmadan faturayı gösterir); bu yüzden Salt Okunur role listelerde verilmez (`InvoiceDocumentLink.cs` › `IsWithdrawnAsync`;
`InvoiceLinkVisibility.cs` › `InvoiceLinkVisibility`).

| Pazaryeri | İletim | Sonra doğrulama |
|---|---|---|
| Trendyol | `seller-invoice-links`, yalnız https | pazaryerinin fatura durumu |
| Hepsiburada | fatura PUT (İstanbul saati); satırlarda fatura bilgisi yoksa gönderilmez, inceleme | paket yeniden okunur |
| N11 | `SaveLinkSellerInvoice`; yeni link eskisinin yerine | yok (`UNVERIFIED`) |
| Pazarama | `order/invoice-link`, sipariş başına tek link | yok (`UNVERIFIED`) |
| PttAVM | `SaveInvoince` | siparişteki `IsInvoice`; çelişkili yanıt `PTTAVM_INVOICE_RESULT_UNCLEAR` |
| Shopify | sipariş metafield'ı; fatura durumu elle: "Fatura Durumunu Değiştir" | — |

- Pazaryerinin fatura durumu: Unknown, NotInvoiced, Received, Invoiced, Rejected. N11, PttAVM ve Pazarama yüklenmiş
  faturayı göremez: **Bilinmiyor** sayılır, asla "Fatura Kesilmedi" değil. Fatura numarası ya da linkin bulunması tek başına
  kanıt değildir (`OrderModels.cs` › `MarketplaceInvoiceStatePolicy`).
- **Faturası Yüklendi** (elle işaret; "Fatura Bekliyor" / "Faturası Yüklendi", not "Elle İşaretlendi"): yalnız panel kaydı
  güncellenir; mali fatura kesilmez, link iletilmez.
- İletim Kanıtı etiketleri: "Platforma gönderildi", "Platformda doğrulandı", "Yeniden denenecek", "Platform aktarımı
  başarısız", "Aktarım sonucu bekleniyor", "İptal edilen faturanın bağlantısı pazaryerinden kaldırılmalı".

**Tekrar Gönder ve elle onay düğmeleri** (`invoicing/pages.tsx` › `InvoiceReferenceActionsMenu`):

| Düğme | Ne yapar |
|---|---|
| **Tekrar Gönder** | Yeni fatura kesmez. Gerekirse belgeyi E-Faturam'dan yeniden alır ve pazaryerine iletir; pazaryerine ulaşmış olabilecek bir iletimi tekrar göndermez. Görünme şartı: Shopify değil, faturası var, iletim tekrarı var, şu an yürümüyor. Sahibin denemesi otomatik deneme sayacını sıfırlar. |
| **Pazaryerinde Gördüm, Tamamla** | Faturayı tamamlandı işaretler; bir daha gönderilmez. |
| **İletildi Say** | Yalnız panel kaydını tamamlar; dışarıya bir şey gitmez. |
| **Portalda İptal Ettim, Yeni Fatura Kes** | Faturayı panelde iptal kapatır; aynı siparişe yeni fatura kesilebilir. Portalda iptal edilmemiş fatura için kullanılmamalı. |
| **Sağlayıcıda Fatura Yok, Yeniden Gönder** | Faturayı yeniden gönderilebilir yapar. Portalda fatura varsa **mükerrer fatura** oluşur. |

**"Portalda İptal Ettim, Yeni Fatura Kes" ne yapar, ne yapmaz** (`InvoiceOwnerStatements.cs` › `ReplaceCancelledInvoiceAsync`):

- E-Faturam'da hiçbir şey iptal etmez, kendisi yeni fatura kesmez; yalnız kaydı siparişin satış yerinden çeker (`REPLACED`),
  böylece sipariş yeniden önizlenip onaylanabilir. Kayıt silinmez; pazaryerindeki linki "kaldırılmalı" olarak işaretlenir.
- Sağlayıcı kimliği olan faturada sahibin sözü yetmez: panel o anda E-Faturam'dan durumu okur. İptal görünüyorsa kayıt
  **İptal Edildi** olur; görünmüyorsa reddeder (`INVOICE_NOT_CANCELLED_AT_PROVIDER`), okunamazsa ya da sağlayıcı
  bağlantısı okumaya uygun değilse kayıt değişmez (`INVOICE_PROVIDER_STATUS_UNAVAILABLE`). Sağlayıcı kimliği olmayan ama
  fatura numarası olan, reddedilmemiş faturada sahibin sözü esas alınır; durumu zaten İptal Edildi olan kayıtta sağlayıcı
  okunmaz.
- Sağlayıcının **reddettiği** fatura kimliksizse değişmez (`INVOICE_PROVIDER_STATUS_UNAVAILABLE`). Taze okuma iptal
  gösterirse kayıt **İptal Edildi** olur; 29 ya da 405 gösterirse ve fatura e-Fatura ise kenara çekilir (durumu ve kodu kalır,
  iptal sayılmaz; e-Arşivde bu yol kapalıdır). Okuma artık geçerli diyorsa yeni kesim açılmaz, durum yeniden okunur
  (`REMOTE_REJECTED_NOW_ACCEPTED`); başka her okumada reddeder.
- Kenara çekilen kayıt 30 gün boyunca günde bir okunur (yalnız durum okuması). Üç gün üst üste okunamazsa sahip zilde bir kez
  uyarılır (`INVOICE_REJECTED_WATCH_UNREADABLE`; işareti bir operasyon sorunu kaydıdır). Bildirim kayıttan sonra yazılır; yazılamadıysa
  (hata ya da süreç kesildi) sonraki tarama, kayıt açık ve 1 günden genç olduğu sürece ve o kayıttan beri bu bildirimden hiç
  yazılmadıysa bir kez daha yazar. Okunmuş, kapatılmış ya da "İncelendi" işaretlenmiş bildirim ve Görüldü/Çözüldü yapılmış kayıt
  yeniden bildirim çıkarmaz (`InvoiceRejectedReplacementWatch.cs` › `NoticeLostAsync`).
- Reddeder: gönderimi ya da iptal isteği bitmemiş fatura, sağlayıcıda hiç oluşmamış fatura (`INVOICE_NOT_ISSUED`; yerine "Sağlayıcıda Fatura
  Yok"), işi sürerken (`INVOICE_JOB_STILL_RUNNING`) ve alıcının reddettiği ticari fatura (`INVOICE_BUYER_REJECTED`).

**Alıcının reddettiği fatura (E-Faturam 105; 8 Ara 2026)**: alıcı ticari faturaya ret yanıtı verdiğinde fatura **kesilmiştir**, yalnız
artık geçerli değildir. Satır "Fatura Oluşturulamadı" ya da "Fatura Sonucu Belirsiz" demez, **Alıcı Reddetti** der ("Kesildi, Alıcı
Reddetti"); süzgeçte "Fatura Oluşturulamadı ya da Alıcı Reddetti" grubundadır; zilde ve sorunlarda kendi başlığı vardır ("Fatura Alıcı
Tarafından Reddedildi"). Panel yenisini kesmez: **Tekrar Gönder**, "Sağlayıcıda Fatura Yok, Yeniden Gönder", **Pazaryerinde Gördüm,
Tamamla** ve portalda iptal düğmeleri verilmez ve sunucu bu eylemleri `INVOICE_BUYER_REJECTED` ile reddeder (fatura E-Faturam'da kayıtlıdır;
ticari fatura iptal olarak da okunmaz, yalnız e-Arşiv portalda iptal edilir). Yol: alıcıyla görüşülür, gerekiyorsa yeni fatura E-Faturam
portalında düzenlenir ve **Faturalar › İşlemler › Manuel Fatura Ekle** ile siparişe eklenir. Bu belge o andan siparişin satış faturası
olur; reddedilen kayıt `REPLACED` olarak kenara çekilir (listelerde, sayaçlarda ve raporlarda satış faturası sayılmaz, durumu ve
sağlayıcı kodu kalır, denetim satırı `INVOICE_SET_ASIDE_AFTER_BUYER_REJECTION` yazılır). **Reddedilmiş faturanın yerine manuel belge
eklemek yalnız Sahip ve Yönetici'ye açıktır** (`PERMISSION_DENIED`; menü öğesi diğer rollerde pasiftir); diğer manuel belgeler fatura
rollerinindir (`InvoiceProblemNoticeContracts.cs` › `InvoiceProblemNoticePolicy`; `BuyerRejectedInvoices.cs` › `BuyerRejectedInvoices`;
`invoicing/pages.tsx` › `InvoiceReferenceActionsMenu`).

**İptal ve link kaldırma**

- **E-Arşiv iptali** (**E-Arşiv İptal İsteği Gönder** / **E-Arşiv İptalini Yeniden İste**): Accepted, Completed,
  AdjustmentRequired, CancellationRejected durumlarında istenebilir. Ağ hatası, kota ya da sunucu hatasında 5 dk sonra
  yeniden denenir; ret (400/422) "İptal Reddedildi" olur ve yeniden istenebilir (`InvoiceCancellationOutcomePolicy.cs` › `InvoiceCancellationOutcomePolicy`).
- **Pazaryeri Fatura Linkleri** paneli: iptal edilen faturanın linki kaldırılmadan aynı pakete yeni fatura iletilemez.
  Trendyol'da link belgelenmiş silme uç noktasıyla kaldırılır; Hepsiburada'da satıcı panelinden elle kaldırılır, panel
  doğrular; diğerlerinde yalnız talimat gösterilir. Her işlem açık onay ister.

**İade ve fatura**

- **İade faturası panelde kesilmez** (6 Kas kuralı): asıl faturaya bağlı istek reddedilir — "Panel iade ya da düzeltme faturası kesmez (sahip kararı, 6 Kasım 2026)…"
  (`INVOICE_ADJUSTMENT_FLOW_UNAVAILABLE`, `InvoiceDraftService.cs` › `InvoiceIssuePolicy.AdjustmentFlowUnavailable`; `InvoiceIssuePolicy.cs` › `AdjustmentFlowUnavailable`). Belge türü sabit
  `SATIS`.
- **Henüz faturalanmamış siparişte iade** (`InvoiceSaleReturns.cs` › `InvoiceSaleReturns`): fatura yalnız müşteride kalan adetler için
  kesilir; tamamı iade edildiyse kesilmez (sahibin uyarıyı onaylaması dışında); açık talepteki adetler faturaya girer; değişim iade sayılmaz.
- **Faturalanmış siparişte iade** (`InvoiceReturnAdjustmentPolicy.cs` › `InvoiceReturnAdjustmentPolicy`): **kısmi iade** — fatura yerinde kalır, iletim
  sürer, ayrıca "İade Belgesi Gerekli" işi açılır; **tam iade** — fatura "Fatura Düzeltme Gerekli" olur ve iletim durur.

**Belge indirme**: siparişte **Faturayı Gör** ve Faturalar'da **Mali Sağlayıcı Yerel PDF'sini Aç** son belgeyi açar. Belge
E-Faturam'dan güvenli indiriciyle alınır: en çok 20 MB, 3 yönlendirme; içeriğine bakılarak PDF olduğu denetlenir (PDF
değilse "henüz hazır değil" sayılıp yeniden denenir); özel/yerel IP adresleri engellenir
(`SafeRemoteDocumentDownloader.cs` › `SafeRemoteDocumentDownloader`). Pazaryerindeki fatura bağlantısı yalnız durum "faturalandı" ve adres güvenli
https ise açılır.

### 4.5 Stok
_Son doğrulama: 9 Aralık 2026._

- **Model** (`InventoryModels.cs`): her varyantın **eldeki stoğu** (`OnHand`), ayrılmış (`Reserved`), kullanılabilir
  (`Available`) ve pazaryerinde son görülen miktarı; her hareket **stok defterine** bir satır yazar.
- **Depo**: depo modeli var ama okuma ve yazmanın hepsi tek **ana depo** (`MAIN`) konumunda yapılır; ekranda "Depo" etiketi
  yok. (canlı: `inventory_locations` = 1 satır, `MAIN`.) Depo tanımları ve eşleşmeleri işleyiş ayarıdır, sıfırlamada silinmez.
- **Rezervasyon yok** (sahip kararı, 30 Eki). Eski rezervasyonlar serbest bırakılıp eksik adet olarak yazıldı. (canlı:
  `stock_reservations` 0 satır.)

**Sipariş düşümü** (`InventoryImportPolicies.cs` › `OrderInventoryStockPolicy`):

- Sipariş **okunduğu anda** adet eldeki stoktan düşülür. Bağlantı izin vermedikçe stok sıfırın altına inmez.
- Stoğun karşılayamadığı adet **eksik adet** (`ORDER_STOCK_SHORTFALL`) olarak kaydedilir; yalnız bilgi amaçlıdır ve
  **sonradan da düşülmez** (Ürün Hareketleri de artık "stok gelince düşülür" demez). İptalde önce eksik adet geri alınır, sonra düşülmüş adetler stoğa döner.
- `STOCK_ORDER_CONSUMPTION_BLOCKED` sorunu satır stoktan tam düşülemediğinde açılır: "Sipariş stoğu kısmen düşürüldü: … N
  adet stoktan düşülemedi. Paneldeki stok sayısını kontrol edin. Rezervasyon tutulmaz; stok sıfırın altına inmedi (bilgi
  amaçlı)." Kapanma yolları: eksik adedin iptalle sıfırlanması (`OrderIngestionService.OrderLineAllocation.cs` › `StockShortfallNotices.DedupeKey`) ya da o kalemin stoğunun
  **elle** düzeltilmesi, belirlenmesi veya dosyadan yüklenmesi; elle sayım sahibin sayımıdır, uyarıyı kapatır
  (`StockShortfallNotices.cs` › `ResolveForInventoryItemsAsync`; `InventoryService.cs` › `AdjustAsync`, `SetOnHandAsync`; `ProductTransferService.cs` › `StockMovementWriter.CloseShortfallNoticesAsync`).
  (canlı: 371 kayıt, hepsi çözülmüş; son 11 Kas 08:30Z.)

**Hareket türleri**: eldeki stoğu değiştirenler — sipariş, elle düzeltme, pazaryeri stoğu çekimi, açılış stoğu, iade
stoğa ekleme; yalnız iz bırakanlar — eksik adet, sipariş baz çizgisi, kargo ilerlemesi, rezervasyon bırakma, iade
karantina/hasarlı/teslim alınmadı (`ProductActivityContracts.cs` › `OnHandLedger`). Ekranda: İşlem Takibi › Loglar › Ürün
Hareketleri (3.14).

**Pazaryerine giden stok ve Güvenlik Stoğu** (`InventoryModels.cs` › `InventoryProjection`):

- Gönderilen = max(0, eldeki stok − Güvenlik Stoğu) (rezervasyon tutulmadığı için).
- **Güvenlik Stoğu** teklif başına tutulur; bağlantının varsayılan değeri yeni tekliflere kopyalanır. Ürün düzenleyicide ve
  Toplu Değer Ata'da değişir, sınır 0–100.000.
- Trendyol: barkod başına en çok 20.000; aynı istek 15 dk içinde tekrarlanamaz (`TrendyolStockRules.cs` › `TrendyolStockRules`).

**Otomatik fiyat/stok yazması açık** (sahip, 30 Kas 2026): bir bağlantıda üç şart birlikte gerekir — Dış Yazma Ana Anahtarı,
Fiyat Gönderimleri, Stok Gönderimleri (`AutomaticPriceStockWrites.cs` › `AutomaticPriceStockWrites.OpenConnectionIdsAsync`). Kapalı bağlantıda stok dağıtım işi kuyruğa
hiç girmez ve Bekleyen Stok ve Fiyat Gönderimi çalışmaz (`StockProjectionOutbox.cs` › `StockProjectionOutbox`). (canlı, 3 Ara 2026: 6 bağlantının
hepsinde açık.) Bekleyen Stok ve Fiyat Gönderimi ilk kez gidecek fiyatı göndermez (2.5; PttAVM hariç). Her gece ayrıca Stok ve Fiyat Kontrolü (gece turu) çalışır
(İstanbul saatiyle 01:10 Trendyol, 01:25 Hepsiburada, 01:40 N11, 01:55 Pazarama, 02:10 PttAVM, 02:25 Shopify; 2.5; `FullStockReconcileContracts.cs` › `DefaultTime`); gece
çalışması da ilk kez gidecek fiyatı göndermez.
Kapalıyken yapılan değişiklikler, politika sonradan açılsa da geriye dönük gönderilmez. Üründen elle başlatılan gönderim (Platformlarda Güncelle)
bu politikalara bakmaz; yalnız genel dış yazma anahtarı karar verir (`InventoryService.cs` › `EnqueueProductPriceInventorySyncAsync`).

### 4.6 Ürün Soruları
_Son doğrulama: 9 Aralık 2026._

- Desteklenen: Trendyol, Hepsiburada, N11, Pazarama. **PttAVM ve Shopify için soru okuyucusu yok** (`QuestionsPage.tsx` › `questionConnections`).
- Görünümler: "Ürün Soruları"; "Sipariş Soruları" (yalnız Hepsiburada ve Pazarama); "Hazır Cevaplar". Filtreler: Cevap
  Bekleyenler, Cevaplananlar, Süresi Dolanlar, Diğer Durumlar, Tümü; mağaza ve sıralama seçimi.
- Durum etiketleri: Cevap Bekliyor · Cevap Gönderildi · Doğrulanıyor · Cevap Onay Bekliyor · Cevaplandı · Süresi Doldu ·
  Reddedildi · İnceleniyor · Bilinmiyor (`QuestionsPage.tsx` › `questionStatus`).
- Uyarılar: N11'de bir soruya yalnız bir kez cevap verilir ve sonradan değiştirilemez; Pazarama'da cevap önce Pazarama
  onayına düşer, reddedilebilir.
- Eşitleme 2 dakikada bir; uzun süre yeni soru gelmeyen bağlantıda seyrekleşir (her yarım saatte aralık ikiye katlanır, en çok 10 dakika; `ScheduleCadencePolicies.cs` › `QuestionCadencePolicy`). İş, İşlem Takibi'nde **Sorular**
  sekmesinde görünür (`job-categories.ts` › `jobCategoryOf`).

---

## 5. Genel Bakış, Raporlar, Hakediş ve Promosyon

> (canlı, 12 Kas 2026 18:45Z) Sipariş, ürün, finans ve ödeme tabloları boş (aynı günün sıfırlaması). Rakam kuralları
> koddan okundu, canlı tutarlarla karşılaştırılamadı. Hesabın saat dilimi `Europe/Istanbul`.

Sık geçen dosyalar: `DashboardReadService.cs` (ana sayfa), `ReportsService.cs`, `ReportBuilder.cs`, `ReportCosts.cs`,
`PayoutsService.cs` (Hakediş), `DashboardPage.tsx`, `ReportsPage.tsx` (+ `reports-page/`).

### 5.1 Ortak kurallar (Genel Bakış ve Raporlar)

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

### 5.2 Genel Bakış (ana sayfa)

_Son doğrulama: 9 Aralık 2026._

Başlık "Genel Bakış", üst satırda "Operasyon Merkezi". Açılış dönemi **Bugün** (saat saat) (`DashboardPage.tsx` › `DashboardPage`).

**5.2.1 Hangi kısım nereden gelir**

| Kısım | Kaynak | Yenilenme |
|---|---|---|
| Bekleyen Siparişler | **Canlı sorgu** (Siparişler › Bekleyen İşler ve menü rozetiyle aynı) | Sekme ekrandayken: gerçek zamanlı kanal kapalıysa 15 sn'de bir; açıkken sipariş değişince hemen, yedek olarak 2 dk'da bir (`order-navigation-count.ts` › `pendingOrdersQuery`). 6 Kas'ta özet tablodan okumayı bıraktı (rozet 13, kart 12 farkı). |
| Geciken Siparişler, Entegrasyon Durumu'ndaki "Son 24 saatte N istek" sayısı | **Pano özet tablosu** (`dashboard.snapshot`) | Worker 15 sn'de bir bakar; değişiklikten en erken 30 sn sonra, değişiklik olmasa da 5 dk'da bir yeniden kurar; panel 60 sn'de bir okur (`DashboardSnapshotRefresher.cs` › `Tick`; `DashboardSnapshotRefresher.cs` › `DashboardSnapshotRefreshPolicy`) |
| Bekleyen İadeler, Tamamlanamayan ve Karar Bekleyen iş sayıları | Canlı: özet tablodan değil, istek anında sayılır (`DashboardReadService.cs` › `BootstrapAsync`) | 60 sn |
| Faturalar | Canlı (fatura çalışma alanı özeti) | 60 sn |
| İptal | Canlı (bugünün iptalleri) | 60 sn |
| Düşük Stok, Aktif Ürün | Canlı (ürün özeti) | 60 sn |
| Performans (Satış, Toplam Sipariş, Ortalama Sepet, grafik, Kanallara Göre Ciro) | **Canlı sorgu**, özet tablo değil | 60 sn; diğer hazır dönemler arka planda önceden okunur |

Özet tablodaki eski `TodayOrders`, `MonthOrders` gibi sütunlar 12 Kas'ta **tablodan kaldırıldı** (göç
`20261112200733_DropDeadDashboardSnapshotColumns`; `DashboardModels.cs` › `DashboardSnapshot`); hiçbir ekran rakamı bunlardan gelmezdi.

**5.2.2 Operasyon kartları** (üzerine gelince — dokunmatikte "?" ile — mağaza dökümü; bilinmeyen değer "—", asla 0 değil):

| Kart | Sayı | Kural |
|---|---|---|
| **Bekleyen Siparişler** · "N Paket \| M Adet Ürün" | Depoda hazırlanacak/gönderilecek siparişler | NEW, PROCESSING, READY_TO_SHIP, PARTIALLY_CANCELLED, MANUAL_REVIEW; etkin bağlantılar. Hepsiburada'da bir aydan eski, paketsiz ve hâlâ açık görünen sipariş düşülür. Adet = sipariş − iptal (iade düşülmez). (`DashboardModels.cs` › `PendingOrderStatuses`; `DashboardReadService.cs` › `PendingOrderMetricsQuery`) |
| **Geciken Siparişler** | Bekleyenlerden kargoya verme son zamanı geçmiş olanlar | Son zaman boşsa gecikmiş sayılmaz (`DashboardReadService.cs` › `LateOrderMetricsQuery`) |
| **Bekleyen İadeler** | Satıcı kararı bekleyen iade talepleri | Yalnız Aksiyon Bekliyor; talep edildi/kargoda olanlar dahil değil |
| **Faturalar** · "N Bekleyen \| M Yaklaşan" | N: faturası kesilmemiş; M: teslimden **4 gün** geçmiş ve hâlâ fatura bekleyen | `DashboardModels.cs` › `InvoiceReminderStartDays`; `InvoiceWorkspaceReader.cs` › `WorkspaceSummaryCacheEntry` |
| **İptal** · "N Sipariş \| K Kısmi İptal" | **Bugün** (İstanbul) iptal edilen siparişler | Satırın iptal zamanı bugünse (yoksa panelde görüldüğü zaman). Sipariş bir kez sayılır. İptal zamanı bilinmeyenler dökümde "Zamanı Bilinmiyor" satırında, karttaki sayıya girmez (`DashboardReadService.cs` › `CancellationsAsync`) |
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
Hata Var / İşlem Yok) ve Webhook. Alt satır: "Son 24 saatte N istek · Açıkta kalan: N tamamlanamayan · N karar bekleyen iş".
5 dk'da bir okunur (`IntegrationStatusPanel.tsx` › `useIntegrationHealth`).

**5.2.5 Genel Bakış ile Raporlar neden farklı sayı gösterebilir**

1. **Toplam Sipariş (ana sayfa) ≠ Sipariş (Raporlar)**: ana sayfa yalnız tutarı > 0 ve ana para birimindeki siparişleri sayar;
   Raporlar tutarsız ve döviz siparişler dahil hepsini (`ReportBuilder.cs` › `Summary`). İki ekranın ipucu da bunu söyler
   (`DashboardPage.tsx` Toplam Sipariş; `OverviewTab.tsx` Sipariş). **Sahip kararı (13 Kas 2026): değişmedi**; döviz siparişi
   yok ve tutarsız sipariş geçmişi sıfırlama yüzünden kontrol edilemedi, sayılar bilerek ayrı kalır.
2. **Satış = Toplam Ciro** yalnız şu durumda kesin tutar: aynı dönem, Raporlar'da platform süzgeci yok, ana sayfada mağaza
   seçili değil, TRY dışı satış yok. Ana sayfa başlık tutarı 0 olan siparişi almaz; Raporlar alır. Satış kartının ipucu bu
   üç koşulu yazar.
3. **Dönem düğmeleri aynı günle hesaplanır**: ana sayfa da Raporlar da İstanbul günüyle (`report-format.ts` › `periodPresets`;
   `date-range.ts` ortak aralıklar); tarayıcının saat dilimi sonucu değiştirmez.
4. Varsayılan dönem: ana sayfa **Bugün**, Raporlar **Son 30 Gün** (`ReportsPage.tsx` › `lastThirtyDays`).

### 5.3 Raporlar

_Son doğrulama: 9 Aralık 2026._

Sekmeler: Genel Bakış, Kârlılık (yanında kâr marjı %), Hakediş, Sipariş Kârlılığı, Ürünler, Stok, Operasyon (yanında
"İptal %"), Müşteriler, Coğrafya. Dönem ve Platform süzgeci tüm sekmelere uygulanır; **Hakediş dönemden bağımsızdır**.
Önbellek: bugüne değen dönem 60 sn, kapanmış dönem 1 saate kadar (o günlerin kaydı değişirse hemen düşer)
(`ReportCache.cs` › `OpenLifetime`; `ReportCache.cs` › `ClosedLifetime`).

**5.3.1 Raporlar › Genel Bakış (6 kart)**

| Kart | Formül |
|---|---|
| **Net Ciro** | Toplam Ciro − İade Edilen Tutar (TRY); iptaller yok, **iadeler düşülmüş** (sahip, 14 Kas 2026). Alt satır "Toplam … · İade …" (`OverviewTab.tsx`) |
| **Net Kâr** / **Tahmini Net Kâr** / **Tahmini Zarar** | 5.3.2'deki Net Kâr; "Sipariş başına" = Net Kâr ÷ tutarı olan sipariş. Maliyet hiç girilmemişse "Maliyet girilmemiş", müşteride kalan adetlerin %95'inden azının maliyeti girili ise **"Maliyet Eksik"**; %95–%100 arasında kâr gösterilir ve **Tahmini** yazar (`report-parts.tsx` › `moneyBreakdown`; `report-parts.tsx` › `profitReason`; `report-parts.tsx` › `profitLabel`) |
| **Kâr Marjı** | Net Kâr ÷ Net Ciro; alt satır "Reklam öncesi" = (Net Kâr + Trendyol reklamı) ÷ Net Ciro |
| **Maliyete Göre Kâr** | Net Kâr ÷ Ürün Maliyeti |
| **Sipariş** | İptal edilmemiş sipariş sayısı (tutarsızlar dahil); alt satır iptal sayısı · sepet |
| **Satılan Adet** | Sipariş − iptal adedi (iade düşülmez); alt satır "Net" = müşteride kalan; iade adedi |

Oranlar: **iptal oranı** = iptal adedi ÷ (satılan + iptal adedi) (Trendyol'un satış raporu gibi); **iade oranı** = iade adedi ÷
satılan adet (iptaller hariç), özette, her platform, mağaza, il, marka, kategori ve üründe aynı formül (`ReportBuilder.ReturnRate`). İptal uyarı eşiği %2.

**5.3.2 Kârlılık sekmesi.** Üstte **beş kart**: Net Ciro, Maliyeti Olan Ciro, Net Kâr, Net Kâr / Satış Fiyatı Oranı, Net
Kâr / Ürün Maliyeti Oranı. Altında Kâr Hesabı, Komisyon ve Trendyol Kargo, Platformlara Göre Net Ciro, Reklam ve Diğer
Kesintiler, platform tablosu. **Brüt Kâr kartı yoktur**: 9 Kas'ta eklenip aynı gün kaldırıldı. Koddaki ölü "Tahmini Brüt Kâr" adımı da
12 Kas'ta silindi; döküm yalnız Net Kâr'ı gösterir (`ProfitBridge.tsx` › `ProfitLedger`).

| Ekrandaki ad | Tanım | İade | Kaynak |
|---|---|---|---|
| **Toplam Ciro** = Kâr Hesabı'nda **Satış Tutarı** | Satıcı indirimi düşülmüş, pazaryeri indirimi eklenmiş satış tutarı (TRY) | dahil | `ReportBuilder.cs` › `Summary` |
| **İade Edilen Tutar** | 5.1'deki iade tutarı | — | `ReportBuilder.cs` › `Facts` |
| **Net Ciro** | Toplam Ciro − İade Edilen Tutar | düşülmüş | `ReportBuilder.cs` › `Summary` |
| **Maliyeti Olan Ciro** | Maliyeti girili (>0) satırların müşteride kalan adetlerinin satış tutarı, Net Ciro gibi (iadeler düşülmüş; `CostedRevenue`, sahip 14 Kas 2026) | düşülmüş | `ReportBuilder.cs` › `CostView` |
| **Ürün Maliyeti** | Σ maliyet × **müşteride kalan adet**; yalnız maliyeti girili satırlar | iade adedi hariç | `ReportBuilder.cs` › `CostView` |
| **Komisyon** | Trendyol: hesap kesiminde gerçek, kesinleşmeyende satırdaki orandan tahmin. HB, N11, Pazarama: finans kaydı okunan siparişte gerçek, diğerlerinde tahmin. Oran yoksa mağazanın dönem ortalaması; o da yoksa **bilinmiyor** (0 sayılmaz, "N siparişin komisyonu bilinmiyor"). Shopify: komisyon yok. | kalan adet üzerinden | `ReportBuilder.cs` › `Facts`; `ReportCosts.cs` › `LineCommission` |
| **Kargo** | Trendyol: kargo faturası gelende gerçek; gelmeyende mağazanın güncel tarifesi (kargo faturalarının son 30 gününde, o aralıkta fatura yoksa son 60 gününde en sık faturalanan tutar, Eki 2026: 98,34 TL), iadede dönüş kargosu da. Diğerleri: 2026 sözleşme tarifeleri (desi ve kargo firmasına göre, KDV dahil; desi yoksa 1 desi; tamamen iade edilen siparişte iki yön). Shopify: sipariş başı 120 TL. | dönüş kargosu eklenir | `ReportCosts.cs` › `ReportCargoSample`; `ReportsService.cs` › `CargoTariffAsync`; `ReportPlatformCosts.cs` › `ReportPlatformCosts.For` |
| **Kesintiler** (Hizmet Bedeli, Ödeme Komisyonu, Stopaj) | Trendyol: ödeme günü faturası siparişlere paylaştırılır; yoksa tahmin — hizmet bedeli 13,19 TL (Azerbaycan 10,99 KDV'siz), yurt dışında +%6 uluslararası hizmet bedeli, stopaj KDV'siz satışın %1'i. HB 10,99+KDV; N11 %1,67+KDV; Pazarama 6,90+KDV; PttAVM %1,5; Shopify iyzico %4,29+0,25 TL ve %2. | — | `ReportCosts.cs` › `PlatformServiceFeePerOrder`; `ReportPlatformCosts.cs` › `ServiceFee` |
| **Masraflar Sonrası** | Toplam Ciro − (İade + Komisyon + Kargo + Kesintiler) | — | `report-parts.tsx` › `moneyBreakdown` |
| **Maliyet Öncesi Kalan** (Kâr Köprüsü, maliyet girilmemişken) | Masraflar Sonrası − Net KDV − Reklam ve Diğer Kesintiler; ürün maliyeti düşülmeden. "Masraflar Sonrası" adı yalnız KDV öncesi tutardır (iki farklı tutar aynı adı taşımaz). | — | `ProfitBridge.tsx` › `ProfitLedger` |
| **Net KDV** | Yurt içi satışların KDV'si − ürün maliyetinin KDV'si − pazaryeri giderlerinin %20 KDV'si; eksiyse devreden KDV'dir, kârı artırır | kalan satış | `ReportCosts.cs` › `ReportCosts.Build` |
| **Reklam ve Diğer Kesintiler** | Siparişe bağlı olmayan Trendyol kesintileri: Reklam, Ceza, Erken Ödeme Kesintisi, Diğer Kesinti; işlem tarihine göre | — | `report-parts.tsx` › `unlinkedTitle` |
| **Net Kâr** = **Tahmini Net Kâr** | Masraflar Sonrası − Net KDV − Ürün Maliyeti − Reklam ve Diğer Kesintiler. **Müşteride kalan adetlerin en az %95'inin maliyeti girili değilse Net Kâr gösterilmez** ("Maliyet Eksik"; hiçbiri girili değilse "Maliyet girilmemiş"); **%95 ve üstünde** kâr gösterilir, eksik adetlerin maliyeti satış payına göre tahmin edilir ve kart **Tahmini Net Kâr** yazar. Aynı koşul Kâr Köprüsü'nde Ürün Maliyeti adımını ve Stok'taki aylık kâr oranını da kapatır. Eksiyse kart adı **Tahmini Zarar**. | — | `report-parts.tsx` › `moneyBreakdown`; `report-parts.tsx` › `profitReason`; `report-parts.tsx` › `profitLabel`; `ReportProfitRate.cs` › `ReportProfitCost`; `ReportProfitRate.cs` › `ReportProfitRate.Of` |
| **Net Kâr / Satış Fiyatı Oranı** = Genel Bakış'taki **Kâr Marjı** | Net Kâr ÷ Net Ciro | — | `report-parts.tsx` › `moneyBreakdown` |
| **Net Kâr / Ürün Maliyeti Oranı** = **Maliyete Göre Kâr** | Net Kâr ÷ Ürün Maliyeti | — | `OverviewTab.tsx` › `onCost` |

- Trendyol cari hesabı hiç okunamadıysa hesap daraltılır: yalnız İade + "Tahmini Komisyon" düşülür; kargo, hizmet bedeli,
  stopaj, reklam, ceza düşülmez ve açıklamada yazılır.
- Masraf Kalemleri (halka) ile Kâr Köprüsü aynı rakamları kullanır; her kategori bir kez sayılır.
- İki dönemden biri Trendyol cari hesabını okumuş, diğeri okumamışsa kârlar karşılaştırılmaz ("—").
- **Net Kâr maliyet kapsamına bağlıdır** (sahip kararı, 13 Kas 2026; önceki "tek adet bile eksikse gizli" kural kalktı):
  kesintiler tüm satışlardan düşüldüğü için maliyetin küçük bir kısmıyla hesaplanan kâr olduğundan yüksek çıkardı. Müşteride kalan
  adetlerin **en az %95'inin maliyeti girili** ise kâr hesaplanır; **eksik adetlerin maliyeti satış payına göre tahmin edilir**
  (girili maliyetin, o adetlerin cirosuna oranı × maliyetsiz adetlerin cirosu; ciro bilgisi yoksa adet başına ortalama maliyet) ve
  kart, ipucu ve Ürün Maliyeti satırı **"Tahmini"** yazar, kaç adedin eksik olduğunu söyler. **%95'in altında** kart **"Maliyet
  Eksik"** yazar ve kâr gösterilmez (`ReportProfitRate.cs` › `ReportProfitCost`; aynı kural ekranda `report-format.ts` › `profitCost`;
  `report-parts.tsx` › `profitReason`; `report-parts.tsx` › `moneyBreakdown`). Sunucuda kâr oranı da aynı kuralı kullanır (`ReportProfitRate.cs` › `ReportProfitRate.Of`).
- **Maliyet KDV dahil kabul edilir**: Net KDV maliyetin içindeki KDV'yi düşer. Maliyet KDV hariç girilirse Net Kâr
  olduğundan yüksek çıkar; Ürün Maliyeti, Net KDV ve Promosyon ipuçları bu varsayımı yazar (`ReportCosts.cs` › `Vat`;
  `report-parts.tsx` › `costMeaning`; `PromotionOffersPanel.tsx` › `PromotionOffersPanel`).
- İade edilen ürünün maliyeti düşülmez (stoğa döndüğü varsayılır); hasarlı iade için ayrı kalem yok.
- **Sipariş Kârlılığı** sekmesindeki kart **Sipariş Kâr Marjı** adını taşır: yalnız kârı bilinen siparişlerin kârı ÷ onların
  tutarı, reklam ve cezalar hariç; ipucu Genel Bakış'taki Kâr Marjı'ndan farkını yazar (`OrderProfitability.tsx` › `summaryKpis`).

**5.3.3 Maliyetin kaynağı**

- Tek kaynak: ürün kartında varyantın **Maliyet** alanı. 0 ya da boş = **girilmemiş** (0 TL maliyet değil)
  (`OrderLineCostSnapshot.cs` › `Entered`).
- Sipariş satırı varyanta ilk bağlandığında o anki maliyeti ve desiyi satıra **dondurur**; sonradan değişen maliyet geçmiş
  satışı değiştirmez. Satırda değer yoksa varyantın **güncel** maliyeti kullanılır; yani maliyeti hiç girilmemiş eski satış,
  maliyet bugün girilince geriye dönük o maliyetle kâra girer.
- Promosyon ve komisyon tarifesi kârları dondurulmuş değil, **güncel** maliyeti kullanır.

**5.3.4 Hakediş sekmesi (Ödeme Özeti dahil)**

_Son doğrulama: 9 Aralık 2026; her formül ve kural kodla satır satır karşılaştırıldı, son tamamlanmış dönemler canlı veriyle
yeniden hesaplandı (aşağıda "Canlı sınama")._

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
gelirinden zaten düşülü; sayılınca Kasım 2026'da ~288 bin TL fazla düşüyordu); para hareketleri (ödeme emri; yalnız iki
bölge bakiyesi arasındaki **Virman Ödemesi** sayılır, her zaman sıfırlanan bir çifttir); Hepsiburada'nın **TotalPayment**
kaydı (haftalık ödemenin kendi toplamı, bir kayıt daha değil; `PayoutsService.cs` › `IsHepsiburadaTotal`); Pazarama'nın
son tam cevabının artık listelemediği hareket (NOT_LISTED; `PayoutsService.cs` › `IsPazaramaNotListed`).

| Kart | Formül |
|---|---|
| **Toplam Güncel Bakiye** | Ödenmemiş (Tahmini ya da Vadesi Geçti) ve sayılan **tüm** TL kayıtların tutar toplamı, vadesi geçmişler ve tarihsizler dahil. Ödenmiş ama kayıtları henüz okunmamış son Trendyol ödemesinin satış ve iade satırları bakiyeden çıkar, ipucunda ayrıca yazılır (`PayoutsService.cs` › `AwaitsRead`; `PayoutsService.cs` › `PaidUnread`). Henüz kesilmemiş kesinti faturaları (aşağıdaki tahminler) dahil değil; Pazarama'nın tahmini iade kargo borcu dahil. 4 Kas 2026'da Trendyol'un "Toplam Güncel Bakiye"siyle kuruşu kuruşuna aynıydı (295.540,76 TL) (`PayoutsService.cs` › `PayoutBuilder.Build`). |
| **Teslim Bekleyen Sipariş** | NEW, PROCESSING, READY_TO_SHIP, SHIPPED durumundaki **TRY** siparişlerin net tutarı (`PayoutsService.cs` › `PendingDeliveryStatuses`); bakiyede yok, teslimden sonra girer. Kısmi iptal ve inceleme durumları dahil değil; bir aydan eski, paketsiz, hâlâ açık görünen Hepsiburada siparişi Genel Bakış'taki gibi girmez (`PayoutsService.cs` › `ExcludeStaleUnpackaged`). |
| **Sıradaki Ödeme** | Vadesi geçmemiş açık kayıtların ödeme günlerinden ödeyeceği tutar > 0 olan **ilk gün**. Günler mağaza ve bölge başına sırayla yürür: toplamı sıfır ya da eksi olan gün ödeme yapmaz, eksisi aynı mağazanın aynı bölgedeki **sonraki gününden düşülür** ("devreden kesinti", ipucunda yazılır; `PayoutsService.cs` › `Carry`). Trendyol ödeme gününde tutar, kayıtlar eksi tahmini kesintilerdir. Vadesi geçmiş ve tarihsiz kayıtlar girmez. |
| **Son Ödeme** | Son 90 gündeki en yeni, tutarı > 0 ödeme (yoksa en yenisi). Trendyol'da ödeme emrinin kendi tutarı; Hepsiburada'da o salının TotalPayment tutarı; n11 ve Pazarama'da pazaryeri ayrı bir ödeme tutarı vermediği için o gün ödendi sayılan kayıtların toplamı (`PayoutsService.cs` › `PayoutBuilder.Build`). Bölge seçiliyken o bölgenin son pozitif ödemesi (`payouts.ts` › `lastPayout`). |
| **Vadesi Geçmiş Bekleyen** | Vadesi geçmiş ama bir ödemeye bağlanmamış bakiye; eksiyse bekleyen kesinti. "Ödenmeyecek" demek değil. Bir kayıt tek yerde sayılır: vadesi geçen kayıt gün satırından çıkar, yalnız burada görünür (sahip kararı, 13 Kas 2026). Vade geçti = kaydın ödenmesi gereken son gün geçti (`PayoutsService.cs` › `PaidOn`): Hepsiburada'da vadeden sonraki ödeme salısı, Trendyol Avrupa'da vadeden sonraki ayın 4. pazartesisi, diğerlerinde vade günü. Ayrıca son okunan Türkiye-Körfez ya da Azerbaycan ödemesi kendi gününe düşen bir kesintiyi almadıysa o kesinti burada bekler; Türkiye-Körfez kesintisi, mağaza Avrupa'dan da ödeme almışsa Avrupa ödemesine gider (`PayoutsService.cs` › `PayDay`). |
| **Erken Ödeme** | Son 90 günde alınan erken ödemelerin (Trendyol para hareketi `CashAdvance`) tutar toplamı. |

Para birimi: tutarlar yalnız TL kayıtlardan toplanır; başka para birimindeki kayıt (ör. Hepsiburada USD) TL'ye eklenmez, Toplam Güncel Bakiye ipucunda kendi para birimiyle ayrı yazılır ve kayıt listesinde kendi simgesiyle görünür (`PayoutsService.cs` › `IsLira`).

Kayıt durumu (`PayoutsService.cs` › `Status`; etiketler `payouts.ts` › `statusLabels`): **Ödendi**, **Tahmini** (vadesi
gelmemiş), **Vadesi Geçti** (ödeme henüz okunmamış olabilir); liste süzgecinde ayrıca **Bekleyen Kesinti** (eksi tutarlı,
ödeme günü gelmemiş grup; `payouts.ts` › `payoutState`). Pazaryerine göre:
- Trendyol: kayıtta ödeme numarası var ve o ödeme listelenmişse Ödendi. Trendyol numarayı ödemeyi listelemeden yarım gün önce
  kesintilere yazar; numarası olup ödemesi listelenmemiş kayıtlar o **gelecek ödemede** toplanır, günü kayıtların kendi ödeme
  günlerinin en geçi (geçmiş gün değil), bölgesi çoğunluğun bölgesidir (`PayoutsService.cs` › `Stage`).
- Hepsiburada: durum `Paid` ise Ödendi, `WillBePaid` ise ödeme salısına kadar Tahmini, sonra Vadesi Geçti.
- n11: durum kelimesi ödendi/paid diyorsa Ödendi, bekliyor/waiting diyorsa Tahmini; başka kelimede (canlıda hep "Success")
  ödeme günü geçmişse Ödendi, değilse Tahmini.
- Pazarama: "Ödeme Yapıldı" Ödendi, "…bekliyor" Tahmini; "Satış" ve "İade" vadesi gelmemişse Tahmini, geçmişse Vadesi Geçti.

**Ödeme günü kuralı** (`PayoutsService.cs` › `PayDay`; `PayoutsService.cs` › `ExpectDay`):

| Pazaryeri | Kural |
|---|---|
| Trendyol Türkiye-Körfez ve Azerbaycan | **Pazartesi** ödemesi o haftanın Pzt–Çar vadelerini, **perşembe** ödemesi Per–Paz vadelerini öder: satış kaydı vadesindeki ya da önceki ilk Pzt/Per'e, kesinti o gün ya da sonraki ilk Pzt/Per'e düşer (`PayoutsService.cs` › `PayoutDayOnOrBefore`; `PayoutsService.cs` › `PayoutDayOnOrAfter`). Ödeme günü geçmiş ama vadesi gelmemiş satış sonraki ödeme gününe kayar. Salı/Cuma "Erken Ödeme" günüdür, düzenli ödeme günü değildir. Kodda tatil takvimi yoktur: resmî tatil ödemeyi kaydırır ama tahmin kaydırmaz, gün tahminidir. |
| Trendyol Avrupa | Ayın **4. pazartesisi** (22–28'i arası); o güne kadar vadesi gelen her şey (`PayoutsService.cs` › `EuropePayoutDayOnOrAfter`). Vadesi ödeme gününün kendisi olan kayıt, o ödeme okunduğu hâlde alınmamışsa sonraki 4. pazartesiye kayar (26 Eki emsali; `PayoutsService.cs` › `EuropePayoutDay`). Kayıt o pazartesi geçmeden "Vadesi Geçti" olmaz. |
| Hepsiburada | Her **salı**: vadeden (paymentDate, yoksa dueDate) sonraki ilk salı, vade salıysa o gün; o salı geçmeden kayıt "Vadesi Geçti" olmaz. |
| N11 | Gönderilmiş kayıt **havale tarihinde** (remittanceDate; canlıda perşembe, 30 Eki 2026 tatil yüzünden cuma); durumu "wait" içeren bekleyen kayıt havale gününde ya da sonraki ilk **perşembe** (`PayoutsService.cs` › `DueDay`). Panelin ipucu yalnız "havale tarihinde öder" yazar (`payouts.ts` › `payoutRuleText`). |
| Pazarama | Aktarım tarihinde (TransferredDate); tarihi geçmiş ve ödenmemiş kayıt "Vadesi Geçti". **İade kargo borcu**: iade hareketinin merchantCargoDebt'i ödeneğe girmez; panel onu ayrı bir "İade Kargo Borcu" kaydı yapar ve iadeden en az **14 gün** sonraki ilk Pazarama ödeme gününe koyar; o gün ödendiyse Ödendi (`PayoutsService.cs` › `WithPazaramaCargoDebts`; `PayoutsService.cs` › `CargoDebtLagDays`). Gün de tutar da tahmindir. |

Trendyol gelecek ödeme tutarı = kayıtlar − **ödemeden önceki akşam kesilecek** tahmini kesintiler; o ödeme için faturası zaten
kesilmiş tür yeniden tahmin edilmez (`PayoutsService.cs` › `PayoutBuilder.Estimate`;
sabitler `ReportCosts.cs` › `PlatformServiceFeePerOrder`):
- Türkiye-Körfez ve Azerbaycan: kargo ve iade kargosu (mağazanın kargo tarifesinin paket fiyatı; kargo faturası kesilmiş sipariş
  hariç); platform hizmet bedeli paket başına **13,19 TL** ("Bugün Kargoda" paketi **5,99 TL**, Azerbaycan **10,99 TL**);
  uluslararası hizmet bedeli yurt dışı satırların **%6**'sı; stopaj yurt içi satırların **KDV hariç** tutarının %1'i + yurt dışı
  satırların %1'i (KDV oranı bilinmeyen yurt içi satır stopaja girmez, sayısı tahminde yazılır); Azerbaycan'da stopaj yok.
- Avrupa: faturası kesilmemiş paketlerin kargo ve platform bedeli, bölgenin tüm satırlarının %6'sı ve %1 stopaj (KDV ayrılmadan).

**Toplam Güncel Bakiye bu tahmini içermez.**

**Ödeme Özeti** ayrı sekme değil, Hakediş sekmesindeki listedir: pazaryeri kartları, süzgeçler (Pazaryeri, Bölge, Durum,
tarih, tutar, Sıralama), "Gelecek Ödemeler" / "Geçmiş Ödemeler". Geçmiş Trendyol ödemesinde okunan kayıt toplamı ödeme
tutarından farklıysa fark yazılır (`payouts.ts` › `payoutGap`); kayıtlar ödemeden bir gün sonra okunduğu için o gün "henüz
okunmadı" yazar. Hepsiburada, n11 ve Pazarama'da ödenmiş gün bir grup olarak durur ("Ödendi"); Hepsiburada grubunun tutarı
TotalPayment'tır, kayıtlarının toplamı Hepsiburada'nın kendi yuvarlamasıyla haftada ±0,04 TL'ye kadar farklıdır ve ekranda
yazılmaz. Trendyol tahmini ile Trendyol'un kendi ekranı arasında açıklanamayan küçük farklar kaldı (11 Kas: 26 Kas ödemesinde
−2.761,83 TL; desi/kargo kademesi farkı; canlıda yeniden ölçülemedi).

**Canlı sınama** (9 Ara 2026, salt okunur SQL; servisin kuralı SQL'de yeniden kuruldu, ham alanlarla ayrıca hesaplandı):

| Pazaryeri, dönem | Servisin değeri | Bağımsız hesap | Fark |
|---|---|---|---|
| Trendyol TR-Körfez, 7 Ara 2026 (ödeme 24.826,09) | 24.826,09 | satış 53.619,56 − iade 11.360,78 − indirim/kupon 1.377,05 − net komisyon 8.466,83 − kargo 6.708,78 − hizmet bedeli 705,06 − stopaj 371,65 + virman 196,68 | 0,00 |
| Trendyol AZ 7 Ara (1.311,35), TR 3 Ara (19.008,39), AZ 3 Ara (80,07), Avrupa 23 Kas (32.535,37) | ödeme tutarı | kayıtların toplamı | 0,00 |
| Hepsiburada, 8 Ara 2026 salı | 3.270,70 (TotalPayment) | satış 3.869,30 + kampanya katkısı 982,74 − komisyon 809,89 − kargo 698,24 − stopaj 35,17 − diğer 38,05 = 3.270,69 | 0,01 (12 haftada −0,03…+0,04) |
| n11, 3 Ara 2026 perşembe | 1.553,61 | paymentAmount 2.300,00 − deductionAmount 534,74 − cargoPrice 211,65 | 0,00 |
| Pazarama, 3 Ara 2026 | 331,42 | ödenek 556,08 (799 − 115,05 − 7,26 − 8,28 − 112,33) − tahmini iade kargo borcu 224,66 | 0,00 |

**n11 komisyonu** (9 Ara 2026): n11 komisyon oranını paymentAmount'a değil, **paymentAmount − satıcı indirimi** tutarına uygular
(canlıda 28 n11 satırının 27'sinde deductionAmount kuruşuna kadar tutar). Hakediş satır listesi ve Raporlar'daki n11 komisyonu bu yüzden
oran × (ödenen − satıcı indirimi) olarak, okunurken satırın kayıtlı `sellerDiscount`'undan hesaplanır; eski satırlar veri
değişikliği olmadan doğru rakamı gösterir, senkron aynı rakamı yazar ve günü yeniden okununca eski tutarlı satırı yeniden yazar. Kupon
indirimi olan, indirimi okunamayan ya da indirimi ödenenden büyük satırın komisyonu **bilinmez** (Hakediş göstermez, Raporlar
siparişin tahminini korur), tahmin yürütülmez. Eskiden indirimli üç satırda toplam 21,06 TL fazla gösteriliyordu; hakediş tutarı
(settlementAmount) hiç etkilenmedi (`N11SettlementSyncJobHandler.cs` › `Commission`; `PayoutsService.cs` › `Commission`;
`ReportMarketplaceCommissions.cs` › `N11`).

Bilinen sapma (9 Ara 2026): Pazarama iade kargo
borcunun 224,66'sı aynı siparişin satış ödeneğinde zaten düşülen 112,33 gidiş kargosunu da içeriyor olabilir: 3 Ara'daki
331,42 "iki iadenin 112,33'er TL dönüş kargosu" ile de açıklanır. Hangisinin doğru olduğunu 10 Ara 2026 Pazarama ödemesi
gösterecek (panel 221,59 bekliyor; ikinci açıklamaya göre 446,25).

**5.3.5 Reklam raporu** (Raporlar'da, Promosyon'da değil). Raporlar › Genel Bakış'taki "Reklam · Trendyol" kartı ve "ROAS
(kampanya)" satırı **Trendyol Reklam Raporu** penceresini açar. Satıcı Trendyol Reklam Yönetimi'nden indirdiği "Ürün
Reklamları Raporum" .xlsx dosyasını yükler; **her yükleme ayrı saklanır, mağaza başına en yenisi gösterilir**. Rakamlar
kampanyaların **başından rapor anına kadarki** toplamlardır; seçili dönemin rakamı değildir ve Net Kâr'dan düşülen
"Trendyol Reklamı" ile **toplanmaz**. 7 günden eski rapor "eski" işaretlenir (`AdReport.tsx` › `staleDays`; `AdReportService.cs` › `LatestAsync`).
Kârlılıktaki **Trendyol Reklamı** cari hesaptaki reklam bedelidir; Reklam Payı = bu tutar ÷ ciro.

### 5.4 Promosyon

_Son doğrulama: 9 Aralık 2026._

Sayfa **Promosyon** (üstte "Analiz"). Yalnız **Trendyol** mağazaları; silinmiş ve test bağlantıları listelenmez. Sekmeler
(`?tab=`): **Ürün Komisyon Tarifesi**, **Plus Komisyon Tarifesi**, **Avantajlı Ürün Etiketi**, **Flash Ürünler**
(`PromotionsPage.tsx` › `tabKeys`). **Pazaryerine gönderim yoktur**: hiçbir sekme Trendyol'a fiyat, teklif ya da seçim yazmaz
(`CommissionTariffEndpoints.cs` › `MapCommissionTariffEndpoints`).

**Ürün Komisyon Tarifesi**

- Trendyol satıcı panelinden indirilen .xlsx (en çok 10 MiB) yüklenir; geçerli günler seçilir. Her satır için bantlar, her
  bandın komisyonu ve kalan kâr, en çok kâr bırakan bant gösterilir.
- **Yeni dosya eskisini değiştirir**: günleri yeni dosyayla **çakışan** ve **tüm günleri geçmiş** dosyalar aynı kayıtta
  silinir (satırları, seçimleri, dosyasıyla). Yürürlükte olup yeni dosyanın kapsamadığı günleri olan dosya bitene kadar
  kalır. Yükleme başarısızsa eskiler korunur. Ekranda: "Yeni dosya yüklenince önceki dosya ve satırları silinir; yürürlükteki
  başka haftanın tarifesi bitene kadar kalır." (`CommissionTariffsPanel.tsx` › `CommissionTariffsPanel`; `CommissionTariffService.cs` › `ReplacedFilesAsync`).
- **Excel İndir**: seçimleri Trendyol'un kendi tarife dosyasına yazar ("YENİ TSF (FİYAT GÜNCELLE)" ve "Tarife Seçimi");
  dosyayı Trendyol'a **satıcı kendisi** yükler. İki dönemli dosyada aynı fiyat "7 Günlük Fiyat" olarak yazılır.
- Kâr = fiyat − komisyon − maliyet (güncel) − mağazanın kargo tarifesi − 13,19 TL hizmet bedeli − %1 stopaj − Net KDV.
  Maliyet, KDV ya da kargo tarifesinden biri yoksa kâr **bilinmiyor**. "Kâr Oranı" = kâr ÷ maliyet (`UnitProfit.cs` › `UnitProfit`; `CommissionTariffService.cs` › `OnCost`).
  Panelin ipucu bunu aynen söyler (`PromotionOffersPanel.tsx` › `PromotionOffersPanel`).
- Raporlardaki komisyon tarifeden değil, sipariş ve finans kayıtlarından gelir (ipucu da böyle yazar,
  `CommissionTariffsPanel.tsx`). Satışın tarifedeki komisyonunu bulan `CommissionTariffLookup` sınıfı **silindi**
  (sahip kararı, 13 Kas 2026: siparişin kendi komisyonu var); kodda artık yoktur.

**Plus Komisyon Tarifesi, Avantajlı Ürün Etiketi, Flash Ürünler**

- Her biri kendi .xlsx dosyasıyla çalışır (10 MiB). Yanlış sekmeye başka türün dosyası yüklenirse doğru türe kaydedilir ve
  söylenir.
- **Yeni dosya eskisini koşulsuz değiştirir** (aynı mağaza ve tür için; teklif haftalıktır). "Dosyayı Sil" ile elle de
  silinir (`PromotionOfferService.cs` › `DeleteAsync`).
- Hesap: teklif fiyatındaki komisyon ve kalan kâr, bugünkü fiyatla kalanın yanında. Plus: Plus üst fiyat limitinde önerilen
  komisyon. Avantajlı Ürün Etiketi: her yıldızın üst fiyatı, yürürlükteki Ürün Komisyon Tarifesi bandıyla (tarife yoksa oran
  bilinmez). Flash: tarifeye dahil üründe flaşın başladığı haftanın bandı. Mevcut komisyon sırası: son Plus dosyası → son
  flash dosyası → son 120 günde o barkodun sipariş satırındaki oran. Varyant maliyetleri farklıysa kâr aralık olarak gösterilir.
- **Excel'e aktarma yok**; Excel İndir yalnız Ürün Komisyon Tarifesi'nde.

### 5.5 Saat dilimi özeti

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

---

## 6. Altyapı, Arka Plan İşleri ve İşlem Takibi

### 6.1 Bileşenler
_Son doğrulama: 9 Aralık 2026._

| Bileşen | Ne yapar | Kaynak |
|---|---|---|
| **Sunucu** | Hostinger KVM 4, `187.126.24.163`, gece gündüz açık. Kök disk 193 GB (canlı: %15 dolu, 8 Aralık 2026 `/prod-logs host`). | canlı |
| **Caddy** (`marketplacehub-caddy-1`) | HTTPS ucu (`panel.ravencia.com`), TLS, sıkıştırma, güvenlik başlıkları. `/health/live` herkese açık; `/health/ready` ve `/health/queues` yalnız sunucunun kendi ağından. Webhook ve herkese açık fatura bağlantıları erişim günlüğüne yazılmaz. | `deploy/caddy/Caddyfile.production` › `@webhook`, `@public_documents`, `@health_private_only` |
| **API** (`marketplacehub-api-1`) | Panelin arka ucu; webhook alır; ekranları anında yeniler (SignalR); saatlik kalıntı temizliği burada çalışır. | `OperationsRealtimeBroadcaster.cs` › `OperationsRealtimeBroadcaster`; `PurgedFileRetentionService.cs` › `PurgedFileRetentionService` |
| **Worker** (`marketplacehub-worker-1`) | İşleri kiralar ve çalıştırır; zamanlayıcı, kira toplayıcı, saklama döngüleri (zamanlayıcı ve bakım döngüleri yalnız zamanlayıcı liderinde, aşağıya bakın). | `Worker.cs` › `ExecuteAsync`, `AddSupportLoops`; `Worker.Scheduler.cs` › `AddSchedulerLoops` |
| **PostgreSQL 18.6** (`marketplacehub-postgres-1`) | Tek veritabanı; en çok 150 bağlantı. İş kilitleri ve kota kovaları da burada. | `deploy/compose/compose.yaml` › `postgres` servisi, `max_connections=150` |
| **migrate** / **backup** | Her deploy'da bir kez çalışan şema göçü konteyneri; yalnız yedek alırken çalışan konteyner. | `deploy/scripts/fast-deploy.sh` › `migrate`; `deploy/compose/compose.yaml` › `migrate` ve `backup` servisleri |

Kaynak sınırları: API ve Worker 1,5 GB bellek / 2 CPU; PostgreSQL 6 GB / 3 CPU. Konteynerler kendiliğinden yeniden başlar.
Worker'ın veritabanı kalp atışı 120 sn'den eski kalırsa Worker kendini durdurur ve Docker yeniden başlatır; bu bilinçli bir
kendini kurtarmadır (`Worker.SupportLoops.cs` › `RunHealthWatchdogAsync`; eşik `Worker:HealthStaleAfterSeconds`, varsayılan 120).

**Zamanlayıcı liderliği** (9 Aralık 2026, tek worker'da davranış değişmez): aynı veritabanına birden çok worker bağlanırsa
zamanlayıcıyı ve bakım döngülerini (iş üretimi, politika bakımı, iş/sorun saklama, sorun eşitleme, webhook bakımı, şerit bekleme
alarmı, dış etki süpürmesi, iş hata alarmı, model taraması, iade kartı ve garanti onarımı, açılış toparlaması) yalnız bir worker
çalıştırır: PostgreSQL oturum düzeyi advisory kilidini (`SchedulerLeadership.cs` › `SchedulerLeadership`, `LockKey`) tutan lider.
Diğerleri yalnız iş kiralar ve çalıştırır (kiralama, kira toplayıcı, bildirim dinleyicisi, vadesi gelen iş uyandırma, sağlık
bekçisi her worker'da kalır) ve kilidi `Worker:Leadership:RetrySeconds` (varsayılan 5 sn) aralıkla dener. Tek worker'da kilit hep
boştur, o worker hep liderdir ve eskisi gibi çalışır.
- Kilit havuzdan alınmayan, ayrı bir bağlantıdadır (`Pooling=false`, `application_name=marketplacehub-scheduler-leader`); bağlantı
  kapanınca, süreç ölünce ya da `pg_terminate_backend` ile öldürülünce sunucu kilidi kendiliğinden düşürür. Bağlantı ek olarak
  havuz dışıdır: Worker'ın bağlantı toplamına +1 ekler (kilidi tutmayan worker da kilidi denemek için bir bağlantı açık tutar).
- Lider kilidi her `Worker:Leadership:CheckSeconds` (varsayılan 5 sn) bir `pg_locks` sorgusuyla doğrular. Kilit düşmüş çıkarsa ya da
  bağlantı kopmuşsa (sunucu kilidi o zaman zaten düşürmüştür) lider hemen bırakılır. Bağlantı açıkken sorgu hata verir ya da zaman
  aşımına uğrarsa lider kalır; art arda 3. hata bırakır (tek bir takılma 12 döngüyü baştan başlatmaz). Bir lider döngü hata ile
  biterse de bırakılır. Bırakınca döngüler iptal edilir, bağlantı atılır, aynı worker (ya da bir diğeri) kilidi yeniden dener;
  art arda kayıplarda bekleme ikiye katlanır (`RetrySeconds` × 2, 4, ... en çok `Worker:Leadership:MaxBackoffSeconds`, varsayılan
  60 sn) ve `StableSeconds` (60 sn) sürmüş bir liderlikten sonra başa döner. Yeniden lider olan worker döngüleri yeniden başlatır ama
  zamanlamaları korunur (`PeriodicMemory.cs` › `PeriodicMemory`: son geçiş süreç içi bellekte tutulur; 30 dakikada bir koşan döngünün
  sayacı sıfırlanmaz, günlük iş hemen yeniden tetiklenmez; süreç yeniden başlarsa bellek sıfırlanır, eskisi gibi). Süre aşımına
  uğramayan bir döngü yüzünden yeniden liderlik engellenmez (`Worker:Leadership:StopGraceSeconds`, varsayılan 20 sn sonra bırakılır).
  Veritabanına hiç ulaşılamıyorsa her deneme kısa sürer ve her `RetrySeconds`'ta tekrarlanır; zamanlama hiçbir yolda kalıcı olarak
  durmaz. Bir döngü hiç başlatılamazsa (okuyamadığı bir ayar: yapılandırma hatası) worker eskisi gibi hata ile durur (`SchedulerLeaderLoops.cs` ›
  `RunSchedulerLeadershipAsync`): sonsuz yeniden deneme yerine açılışta görünür hata tercih edildi.
- Açılış toparlaması (süresi dolan kiraları toplama, politika bakımı, ilk zamanlama turu) lider olan worker'ındır; lider olmayan
  worker açılışta atlar ve kilidi devraldığında bir kez yapar. Kapanışta lider kilidi kendisi bırakır (`pg_advisory_unlock`).
- Kilit çift üretimi azaltır, imkânsız kılmaz: eski lider kaybını ancak bir sonraki denetimde (en çok `CheckSeconds`) fark eder,
  o sürede iki worker zamanlayabilir. Asıl güvence iş tekrar anahtarlarıdır (`IX_jobs_TenantId_JobType_JobDedupKey`,
  `ScheduledJobProducer.cs` › `SaveQueuedJobsAsync`); kilidin asıl koruduğu, anahtarı zaman damgalı ya da hiç anahtarı olmayan
  işlerdir (bağlantı yeniden testi ve otomatik toparlama: `ScheduledJobProducer.cs` › `RetestFailedOperationalConnectionsAsync`;
  saklama, uyarı ve onarım döngüleri).
- İzleme: günlük `Scheduler leadership acquired after N s without a leader` / `lost: <neden>` / `released`; ölçümler
  `marketplacehub.scheduler.is_leader` (1 ise bu worker lider), `marketplacehub.scheduler.leadership.changes` (olay: acquired,
  lost, released), `marketplacehub.scheduler.leaderless` (lidersiz geçen süre, kilidi devralan worker'ın gördüğü) ve
  `marketplacehub.scheduler.lock_held_elsewhere` (kilidi başka bir oturum tutarken bu worker'ın reddedildiği süre, sn; 0 = reddedilmiyor).
  60 sn'den uzun lidersiz kalan worker `The scheduler has had no leader for N s` uyarısını dakikada en çok bir kez yazar. Kilidi başka
  oturum `Worker:Leadership:HeldWarnMinutes` (varsayılan 2) dakikadır tutuyorsa `Scheduler lock held elsewhere for N min` uyarısı
  dakikada en çok bir kez yazılır: tek worker'lı canlıda bu, kilidi tutan hayalet oturumu (kaybolmuş lider, unutulmuş psql) gösterir;
  ikinci worker eklendiğinde takipçide sürekli görünmesi normaldir. Canlıda doğrulama:
  `SELECT pid, application_name FROM pg_locks l JOIN pg_stat_activity a USING (pid) WHERE l.locktype = 'advisory' AND ((l.classid::bigint << 32) | l.objid::bigint) = 5933021107547620437` tek satır döner.
- Kapatma: `Worker:Leadership:Enabled=false` her worker'a döngüleri kilitsiz verir (eski davranış). PostgreSQL olmayan bir veritabanında
  kilit alınamaz, worker döngüleri kilitsiz çalıştırır. İkinci worker'ın compose'a eklenmesi (bağlantı havuzu ve yuva bölüşümü)
  bu fazda yapılmadı.
- Bilinen sınır: lider yaşıyor ve kilidi tutuyor ama bir döngüsü takılmışsa (iptal edilmez, ilerlemez) kilit bunu görmez; bir ilerleme
  nabzı F2'den (ikinci worker) önce yapılacak iştir. Şerit bekleme alarmının sayacı (`LaneWaitAlarm`) liderlik değişince sıfırlanır.

### 6.2 Deploy ve ship akışı
_Son doğrulama: 9 Aralık 2026._

Sıra: **commit → `codex/<konu>` dalı → Validate yeşil → `main` → Deploy → sunucuda fast-deploy → canlı.**

1. **Ship betiği** (`.claude/skills/ship/ship.sh`): commit'i `codex/<konu>`'ya iter, Validate'i bekler, `main`'i yalnız
   `git merge-base --is-ancestor origin/main <sha>` doğruysa ileri sarar. Bütün çalışma ağaçları için tek kilit (60 dakikadan
   eski kilit devralınır). Force-push yok.
2. **Validate** (`.github/workflows/ci.yml`): `main` ve `codex/**` itişlerinde (ayrıca pull request'te); işler: plan, ops, backend-format,
   backend-build, backend, backend-postgres, nuget-cache, image-app, image-edge, frontend, ui-layout (zorunlu), ui-design (bilgilendirici), gate.
3. **Deploy** (`.github/workflows/deploy.yml`): yalnız `main`'in yeşil Validate'inden sonra (ya da elle). Aynı anda tek
   deploy. Sunucuya yalnız sha gönderir; sonunda dışarıdan `/health/live` dener.
4. **Sunucu girişi** (`deploy/scripts/ci-entrypoint.sh`): sha `origin/main` üzerinde değilse reddeder; son başarılı deploy bu
   sha'yı zaten içeriyorsa bir şey yapmaz; geri alınmış ("hold") sha'yı ve atalarını deploy etmez.
5. **fast-deploy.sh**: imajlar sunucuda (`nice`/`ionice` altında, isteğe bağlı cgroup sınırıyla) derlenir → **taze, doğrulanmış yedek** alınır → şema göçü değiştiyse yeni göç yedekten
   açılmış geçici kopyada **prova edilir** (20 dk; başarısızsa canlıya dokunulmaz, eski sürüm hizmete devam eder; disk %80
   üstündeyse durur; neden geçici idiyse `gh workflow run deploy.yml --ref main` aynı sha'yı yeniden dener, göç hatalıysa
   düzeltme commit'i gelir) → göç canlıda
   çalışır (eski API/Worker hizmete devam eder) → yeni api/worker/caddy başlatılır ve doğrulanır → açılmazsa ve göç
   değişmediyse **önceki imajlara otomatik dönülür**, sha "hold" olur, alarm gider → son üç sürümün imajı tutulur → panel alarm
   ayarları sunucuyla eşitlenir (`deploy/scripts/fast-deploy.sh`, baştan sona).
6. **Canlı sayılma**: api, worker ve caddy'nin aynı sha'yı gösterdiği doğrulanmadan "canlı" denmez.

Son migration bu belgede tutulmaz (her yayında değişir): `src/MarketplaceHub.Infrastructure/Persistence/Migrations` klasöründeki en yeni dosya; canlıda `public."__EFMigrationsHistory"` aynı listeyi tutar. Geçmiş tablolarının saklama
varsayılanları `docs/SAKLAMA-SURELERI.md`'dedir.

Deploy anında sağlık izleme bir tur "Unhealthy (run 1)" yazabilir; alarm ancak iki ardışık başarısız turdan sonra gider.

### 6.3 İş kuyruğu (`integration.jobs`)
_Son doğrulama: 9 Aralık 2026._

Her işin yönü: **Okuma** (platformdan okur), **Yazma** (platforma gönderir), **Bildirim** (platform itti), **Panel İçi**
(dışarıya çağrı yok) (`job-presentation.ts` › `JobDirection`).

**Durumlar** (`OperationalModels.cs` › `JobStatus`). Her durumun **tek adı** vardır; rozet, Durum süzgeci, ürün yayın iş penceresi ve
bağlantı akış penceresinin sayıları aynı adı yazar (`job-status-labels.ts` › `jobStatusLabels`). Listede ayrıca bir de
**Devam Ediyor** (`CONTINUING`) adı geçer: uzun bir işin bir dilimi bitip birkaç saniye içinde devam edecekse (`RETRY_SCHEDULED` +
`SLICE_CONTINUES`) sayım ve süzgeç onu Çalışıyor sayar; veritabanında ayrı bir durum değildir:

| Ekranda (rozet, süzgeç, pencereler) | Sabit | Anlamı |
|---|---|---|
| Bekliyor | `PENDING` | Kuyrukta; zamanı gelince bir Worker yuvası kiralar. |
| Çalışıyor | `LEASED` | Bir Worker kiraladı; kira 2 dk, 30 sn'de bir yenilenir (`JobRetryPolicy.cs` › `DefaultLeaseDuration`, `HeartbeatInterval`). |
| Yeniden Denenecek | `RETRY_SCHEDULED` | Hata, erteleme ya da bekleme kontrolü sonrası belirli zamanda yeniden çalışacak. |
| Engellendi | `BLOCKED` | Kalıcı ret (yetki, doğrulama, yazma kapalı); kendiliğinden denenmez. |
| İnceleme Bekliyor | `MANUAL_REVIEW` | Sonuç belirsiz ya da beklenmeyen veri; insan kararı gerekir. |
| Başarılı | `SUCCEEDED` | Bitti ("yapılacak bir şey yoktu" notuyla da olabilir). |
| Deneme Limiti Doldu | `DEAD` | Deneme hakkı bitti ya da açıkça ölü işaretlendi (eskiden bazı yerlerde "Hata" ya da "Ölen İş" yazılırdı; çiplerde Hata sayılır). |
| İptal Edildi | `CANCELLED` | Kullanıcı iptal etti. |

Durum çipleri: **Başarılı**, **Çalışıyor** (Çalışıyor + Devam Ediyor), **Bekliyor** (Bekliyor + Yeniden Denenecek), **Hata** (Engellendi +
İnceleme Bekliyor + Deneme Limiti Doldu; "görüldü" işaretlenenler Hata sayısına girmez, yanında ayrı yazılır), **İptal** (`job-status-summary.ts` › `jobStatusChip`; çipler `operations/pages.tsx` › `statusChipProps`). Deneme satırında ayrıca "bekliyor" sonucu vardır:
pazaryeri kabul ettiği işi hâlâ işliyor; panelde "Kontrol Edildi · İşleniyor / Onay Bekleniyor" (`job-waiting.ts` › `jobAttemptResultLabel`).

**Deneme ve bekleme** (`JobRetryPolicy.cs` › `JobRetryPolicy`; `JobContracts.cs` › `FromAdapterError`; `JobLeaseService.cs` › `CompleteAsync`):

- Varsayılan **en çok 6 deneme**; aralar 5 sn, 15 sn, 1 dk, 2 dk, 5 dk; her aralığa işin numarasından türeyen bir yayılma eklenir
  (ilk yeniden deneme 3–6 sn; sonrakiler aralığın 1–2 katı, en çok 3 dk fazla; `JobRetryPolicy.cs` › `WideDelay`).
- Pazaryeri "şu kadar bekle" (Retry-After) dediyse en çok 15 dakikaya kadar uyulur (`JobContracts.cs` › `MaximumRemoteWait`).
- Fatura iletimi ayrı takvim: 30 sn, 2 dk, 10 dk, 30 dk.
- Hata sınıfına göre: **kota (429)** → hak yenmez, bağlantı + kilit grubu birlikte bekletilir; **ağ / sunucu hatası** → normal
  yeniden deneme; **iç hata / sözleşme ihlali** → İnceleme Bekliyor; **kimlik reddi** → Engellendi + bağlantının aynı
  gruptaki işleri 5 dk bekletilir; diğerleri → Engellendi.
- **Erteleme** (kilit dolu vb.): hak geri verilir; 24 saatten uzun ertelenen iş hakkını geri alamaz.
- **Dilim** (uzun iş bir parçayı bitirdi): hak geri verilir, ~2 sn sonra devam eder.
- **Bekleme kontrolü** (pazaryeri hâlâ işliyor): iş 1 günden gençse (ürün onayında 8 gün) hak yenmez.
- **Yazma çakışması**: aynı kayda eşzamanlı güncelleme ilk 3 kez hak yemeden ertelenir (`JobConflictPolicy.cs` › `DeferredVersionConflicts`); aynı kaydın birlikte eklenmesi
  (tekrarlanan anahtar) 2 kez yeniden denenir, sonra İnceleme Bekliyor olur (`JobConflictPolicy.cs` › `DuplicateInsertRetries`).
- Hak bitince durum Deneme Limiti Doldu olur (hata kodu `MAX_ATTEMPTS_EXHAUSTED`; Hata çipinde sayılır).

**Kira ve kira toplayıcı**: kiralama tek sorgudur; öncelik sırası, aynı bağlantı + kilit grubunda çalışan iş yoksa, bağlantının
kota beklemesi bitmişse ve **Paneli Tamamen Sıfırla** sürmüyorsa (sürerken hesabın başka hiçbir işi başlamaz,
`JobLeaseService.cs` › `TryLeaseAsync`). Aynı öncelikte daha az işi çalışan hesap öne geçer. Kira toplayıcı 30 sn'de bir süresi geçmiş
kiraları geri alır (`LEASE_EXPIRED`; `Worker.SupportLoops.cs` › `RunLeaseReaperAsync`). Bir işin kirası art arda 3 turda geri
alınamazsa (o satırda toplayıcının kendisi hata verirse) iş yeniden çalıştırılmadan durdurulur (Deneme Limiti Doldu, hata kodu
`LEASE_REAP_FAILED`); Sorunlar listesinde ve zilde görünür, gerekirse İşlem Takibi'nden yeniden başlatılır
(`JobLeaseService.cs` › `RetireUnreapableAsync`). İş tipi zaman aşımları: ürün kataloğu okumaları 180 dk (kod varsayılanı 60, Worker ayarında 180), paket fatura kontrolü 15 dk,
Trendyol kargo bilgisi 30 dk, Trendyol açık sipariş durumu taraması 20 dk, diğer sipariş okumaları 10 dk, geri kalanı 60 dk (`JobTypeRegistry.cs` › `TimeoutOf`). Worker kapanırken
(deploy) **yazma işleri** yarıda kesilmez (`JobTypeRegistry.cs` › `WritingJobTypes`).

**Şeritler ve öncelik** (`WorkerLanes.cs` › `WorkerLanes`; `JobPriorityPolicy.cs` › `JobPriorityPolicy`). Aşağıdaki şerit tablosu `flexible`
modelinindir (önceki 11 şerit, geri dönüş modeli); çalışan model 28 Kas 2026'dan beri `dispatcher`'dır, şeritleri 6.10'da. Öncelik küçük olan önce — kullanıcı eylemi
−3, toplu kullanıcı işi −2, ilk veri çekimi −1, anlık 0, yazmalar 1, etkileşimli 2, varsayılan 3, mutabakat 4, katalog 5,
kurtarma 6.

| Şerit | Yuva | Ne alır |
|---|---|---|
| user | 2 | Kullanıcının beklediği işler (öncelik ≤ −2) |
| initial-data-sync | 3 | İlk veri çekimi (bağlantı başına kilit grubu sırayı korur) |
| order-status | 1 | Trendyol/Shopify açık sipariş durumu |
| returns-read | 2 | İade okumaları |
| product-catalog | 3 | Ürün/katalog okumaları, Yayın Kontrolü (gece çalışır) |
| hepsiburada-status, hepsiburada-orders, pazarama-orders, pttavm-orders | 1'er | O pazaryerinin sipariş akışları |
| hot | 3 | Öncelik 0–2 diğer işler (webhook, yeni sipariş, yazmalar) |
| background | 2 | Öncelik ≥3 diğer işler |

Toplam 20 yuva, veritabanı havuzu 55 (18 Kas 2026 ölçümü: katalog ve ilk çekim 1→3). Yeni iş eklenince boştaki şeritler hemen uyanır (`Worker.SupportLoops.cs` › `RunJobNotificationListenerAsync`).

**Elle müdahale** (İşlem Takibi › iş ayrıntısı; yalnız Sahip ve Yönetici görür ve yapabilir; `operations/pages.tsx` › `elevated`):

- **Manuel Yeniden Dene**: yalnız Engellendi, İnceleme Bekliyor, Deneme Limiti Doldu durumunda; **bir** ek hak verir. Fatura işlerinde
  faturanın durumu güvenli değilse reddedilir (`JobOperationsService.cs` › `RetryAsync`). Veri silen işler (`PANEL_FACTORY_RESET`,
  `CONNECTION_FULL_RESET`; `JobTypeRegistry.DestructiveJobTypes`) için düğme yoktur ve sunucu 409
  `JOB_RETRY_NEEDS_CONFIRMATION` verir: yeni sıfırlama onay ve parolayla kendi ekranından başlatılır (IND-004).
- **İptal Et** (çalışan işte **Durdur**): Başarılı, Deneme Limiti Doldu, İptal Edildi dışındaki her durumda (`JobOperationsService.cs` › `CancelAsync`).

**Saklama** (Worker saatte bir; `JobRetentionService.cs` › `JobRetentionService`): zamanlanmış, doğrulama (`effect-reconcile`) ve elle başlatılan
okumalar başarılı ya da iptalse 14 gün; webhook işleri ve diğerleri 30 gün; dış etki koruyan işler (ürün oluşturma, fiyat-stok, paket/iade işlemi, fatura kes/ilet/
iptal) **silinmez** (tekrar gönderimi önleyen anahtar budur); sürüm taşıyan stok/fiyat işleri 90 gün; webhook gelen kutusu
işlenmiş 30 gün, en geç 90 gün; kota kullanım satırları 30 gün (`JobRetentionService.cs` › `RateLimitUsageRetention`). Sorun sayaçlarının hâlâ saydığı
(görüldü işaretlenmemiş, sonradan başarıyla kapanmamış) hatalı iş yaşına bakılmadan silinmez. (canlı, 12 Kas: 1074 Tamamlandı, 1 İnceleme Bekliyor.)

### 6.4 Bütün iş tipleri
_Son doğrulama: 9 Aralık 2026._

"Panel adı" İşlem Takibi'ndeki eylem adıdır (`job-presentation.ts` › `catalogue`). Tetikleyici: **Zamanlayıcı** (akış), **Kullanıcı**
(panel düğmesi), **Webhook**, **Sistem** (Worker'ın kendi taraması ya da başka işin ardından).

| İş tipi | Panel adı | Yön | Tetikleyici |
|---|---|---|---|
| `*_CONNECTION_TEST` | Bağlantı Testi | Okuma | Kullanıcı (panel düğmesi isteği içinde çalıştırır; `ConnectionTestInlineRunner.cs`); başarısız bağlantı kendiliğinden yeniden test edilir |
| `TRENDYOL_CAPABILITY_PROBE` / `EFATURAM_STAGE_CAPABILITY_PROBE` | Yetki Kontrolü / Test Ortamı Yetki Kontrolü | Okuma | Kullanıcı |
| `TRENDYOL_STAGE_TEST_ORDER` | Test Siparişi Oluşturma | Yazma | Kullanıcı (yalnız test ortamı; Hepsiburada testi de bu tipte) |
| `*_REFERENCE_SYNC` | Kategori ve Özellik Listesi Çekme | Okuma | Zamanlayıcı (Kategori ve Marka Listeleri), etkinleştirme, Kullanıcı |
| `CATALOG_STRUCTURE_IMPORT` | Ürün Yapısı Çekme | Okuma | Yalnız API; Kategori Eşleme'ye "Yapıyı Pazaryerinden Çek" düğmesi **eklenmeyecek** (sahip kararı, 13 Kas: yapı ürün çekiminde zaten geliyor; `SalesJobService.Jobs.cs` › `EnqueueCatalogStructureAsync`) |
| `*_ORDER_SYNC` | Yeni Sipariş Çekme | Okuma | Zamanlayıcı (Sipariş Çekimi), Kullanıcı |
| `*_ORDER_RECOVERY_SYNC` | Sipariş Geçmişi Taraması | Okuma | Zamanlayıcı (Sipariş Geçmişi Taraması) |
| `ORDER_STATUS_SYNC`, `*_ORDER_STATUS_SYNC` | Açık Sipariş Durumu Kontrolü | Okuma | Zamanlayıcı; Pazarama, PttAVM ve Shopify taraması açık paket yoksa konmaz (Trendyol ve Hepsiburada taraması konur) |
| `ORDER_RECONCILIATION`, `SHOPIFY_ORDER_RECONCILIATION` | Sipariş Kontrolü | Okuma | Zamanlayıcı (Sipariş Kontrolü; geriye 1 / 90 gün; eski orta kademe 3 gün) |
| `*ORDER_INVOICE_RECONCILIATION` | Paket Fatura Durumu Kontrolü | Okuma | Zamanlayıcı (Fatura Durumu Takibi) |
| `TRENDYOL_ORDER_CARGO_INFO_RECONCILIATION` | Kargo Bilgisi Tamamlama | Okuma | Zamanlayıcı |
| `*_WEBHOOK_INGEST` | Anlık Bildirim İşleme | Bildirim | Webhook |
| `SHIPMENT_ACTION` | Paket İşlemi Gönderme | Yazma | Kullanıcı |
| `TRENDYOL_COMMON_LABEL` | Kargo Etiketi Oluşturma | Yazma | Kullanıcı |
| `PRODUCT_SYNC`, `SHOPIFY_/HEPSIBURADA_PRODUCT_SYNC` | Ürün Çekme | Okuma | Kullanıcı (zamanlanmış ürün çekimi kapalı) |
| `PRODUCT_CREATE` / `PRODUCT_UPDATE` / `PRODUCT_ARCHIVE` | Ürün Oluşturma / Güncelleme / Satışa Kapatma | Yazma | Kullanıcı |
| `PRODUCT_APPROVAL_RECONCILE` | Ürün Onay Durumu Kontrolü | Okuma | Sistem (gönderilen ürünün ardından) |
| `LISTING_VERIFY` | Yayın Kontrolü (gece çalışır) | Okuma | Zamanlayıcı (03:00–06:00), Shopify ürün silme webhook'u |
| `MARKETPLACE_COMPARISON` | Elle Başlatılan Karşılaştırma | Okuma | Kullanıcı (Pazaryeri Karşılaştırması sekmesi; yalnız Sahip ve Yönetici) |
| `LISTING_LOOKUP` | Varyant Pazaryerinde Aranıyor | Okuma | Sistem (çalıştırma başına en çok 300) |
| `PRODUCT_MEDIA_ARCHIVE` / `PRODUCT_MEDIA_ARCHIVE_VERIFY` | Görsel Asıllarını Kopyalama / Görsel Arşivi Denetimi | Okuma | Zamanlayıcı (görsel arşivi) |
| `PRICE_INVENTORY_SYNC` | Fiyat ve Stok Gönderme | Yazma | Sistem (otomatik yazma açıksa) ya da elle güncelleme |
| `STOCK_PROJECTION_DISPATCH` | Stok Gönderim Hazırlığı | Panel İçi | Sistem (stok değişimi) |
| `STOCK_RECONCILIATION` | Bekleyen Stok ve Fiyat Gönderimi; anahtarı `full-stock-reconcile:` ile başlayan Stok ve Fiyat Kontrolü Turu | Panel İçi | Zamanlayıcı — yalnız otomatik fiyat-stok yazması açık bağlantıda; tur: Stok ve Fiyat Kontrolü (gece turu) çalışması |
| `RETURN_SYNC`, `HEPSIBURADA_RETURN_SYNC` | Yeni İade Çekme | Okuma | Zamanlayıcı (İade Çekimi) |
| `RETURN_STATUS_SYNC` | Açık İade Durumu Kontrolü | Okuma | Zamanlayıcı; açık iade yoksa konmaz |
| `RETURN_RECONCILIATION` | İade Kontrolü | Okuma | Zamanlayıcı |
| `RETURN_ACTION` | İade Kararı Gönderme | Yazma | Kullanıcı |
| `EXTERNAL_EFFECT_RECONCILE` | Gönderim Sonucu Doğrulama | Okuma | Sistem (2 dk'da bir süpürme) |
| `MARKETPLACE_QUESTION_SYNC` | Müşteri Sorularını Çekme | Okuma | Zamanlayıcı |
| `TRENDYOL_FINANCE_SYNC` / `PAZARAMA_FINANCE_SYNC` / `N11_SETTLEMENT_SYNC` / `HEPSIBURADA_FINANCE_SYNC` | Cari Hesap Ekstresi / Sipariş Finans Hareketleri / Hakediş Kayıtları / Muhasebe Kayıtları Çekme | Okuma | Zamanlayıcı (Cari Hesap ve Masraf Çekimi; yalnız canlı mağaza) |
| `INVOICE_SUBMIT` | Fatura Oluşturma | Yazma | Kullanıcı (sahip/yönetici onayı) |
| `INVOICE_RECONCILE` / `INVOICE_DOCUMENT_FETCH` | Fatura Durumu Sorgulama / Fatura Belgesi Alma | Okuma | Sistem |
| `INVOICE_MARKETPLACE_DELIVERY` | Faturayı Pazaryerine İletme | Yazma | Sistem/Kullanıcı (kesimden sonra) |
| `MANUAL_ORDER_INVOICE_DELIVERY` | Faturayı Elle İletme | Yazma | Kullanıcı |
| `INVOICE_CANCELLATION` | Fatura İptali | Yazma | Kullanıcı |
| `INVOICE_DUE_SCAN` | Fatura Süresi Taraması | Panel İçi | Zamanlayıcı: faturası olan her hesapta 30 dk'da bir (fatura kesmez) |
| `IMPORT_PREVIEW` / `IMPORT_APPLY` | Dosya Önizleme / Dosyayı Uygulama | Panel İçi | Kullanıcı (İçe Aktarımlar) |
| `CONNECTION_FULL_RESET` | Tam Sıfırlama | Panel İçi | Kullanıcı |
| `PANEL_FACTORY_RESET` | Panel Verisi Sıfırlama | Panel İçi | Kullanıcı (Sistem Ayarları › Veri) |

#### 6.4.1 İşleri kim çalıştırır: işleyiciler (ISLEYICI-9, son durum 17 Kas 2026)
_Son doğrulama: 9 Aralık 2026._

Pazaryeri işlerini `MarketplaceJobProcessor.ProcessAsync` alır ve artık yalnız şunları yapar: ön kontroller (bağlantı,
kapsam, ilk çekim, pasif bağlantı, otomatik yeniden test), bağlantının yürütme kilidi, akış telemetrisi ve çekilen
kayıtlar, sonra işi yönlendirme (`MarketplaceJobProcessor.cs`; `MarketplaceJobProcessor.Dispatch.cs`). İşin mantığı
işlemcide değil; iki yoldan birindedir. Hangi iş tipinin hangi sınıfa gittiğini **tek bir tablo** söyler (`JobRoutes`: işlemcinin her iş
tipi için tam bir satır; aynı tipe ikinci satır tablo kurulurken hata verir, satırı olmayan tür mimari testte yakalanır). Satırı olmayan
tanınmayan bir tür **Engellendi** biter (`F3_JOB_REJECTED`: "İşlem bu kaydın şu anki durumunda yapılamaz ya da mağaza bu işlemi
desteklemiyor; pazaryerine gönderilmedi."); aynı kod, run işleyicisinin "yapılmadı" yanıtında da kullanılır
(`MarketplaceJobProcessor.Dispatch.cs` › `JobRoutes`; `JobErrorMessages.cs` › `F3_JOB_REJECTED`):

- **Kendi işleyici sınıfı olan işler** (`IJobHandler`, kendi `JobOutcome` telemetrisiyle): soru çekme, dört finans çekimi,
  Tam Sıfırlama (`Jobs/Handlers/`).
- **Çalıştırma işleyicileri** (`IRunJobHandler`, `JobProcessing/RunJobHandlers.cs`): işlemcinin çalıştırma durumunu
  (`JobRunContext`) ve çalıştırma servislerini (`JobRunServices`) paylaşır; kilit, sayaçlar, telemetri ve çekilen kayıtlar
  işlemcide kalır, hatalar işlemcinin kendi yakalama bloklarına düşer. Her aile kendi servisindedir:

| İş tipleri | Servis | Yön |
|---|---|---|
| Ürün çekme ×3, ürün yapısı çekme | `CatalogImportService` | Okuma |
| Referans listeleri ×5 | `ReferenceSyncService` | Okuma |
| Yeni sipariş, geçmiş, açık sipariş, sipariş uzlaştırma, Trendyol kargo bilgisi | `OrderReadService` | Okuma |
| Yeni iade, açık iade, iade uzlaştırma | `ReturnReadService` | Okuma |
| Paket fatura durumu kontrolü ×3 | `InvoiceReconciliationService` | Okuma (fatura kesmez, eksik alan "faturasız" sayılmaz) |
| Günlük yayın doğrulaması, tekil varyant sorgusu | `ListingVerificationService` | Okuma |
| Bağlantı testi ×6 | `ConnectionTestService` | Okuma |
| Gönderim sonucu doğrulama | `ExternalEffectReconcileService` | Okuma |
| Paket işlemi, iade kararı | `ActionJobService` | Yazma |
| Ortak kargo etiketi, Stage yetki kontrolü, Stage test siparişi | `LabelJobService` | Yazma |
| Fiyat ve stok gönderme, stok gönderim hazırlığı, stok uzlaştırması | `PriceStockService` | Yazma (otomatik yazma canlıda açık, 30 Kas 2026) |
| Ürün oluşturma, güncelleme, satışa kapatma (Pazarama satış durumu), onay durumu kontrolü | `ProductJobService` (yayın tarafı bağ yazımları dahil) | Yazma |
| Anlık bildirim işleme ×3 | `WebhookIngestService` | Okuma |

Yazma servisleri işlemcinin tek `ExternalEffectGuard`'ını ve aynı dış yazma anahtarlarını (`JobWriteSwitches`) kullanır.
İşlemcide kalan küçük üyeler (`UpsertOrders`, `UpsertReturn`, `RematchUnmatchedOrderLines`, `AddListingLookupJobAsync`,
`QueueListingLookupsForRefusedCodes`, `ApplyHepsiburadaShippingAddressAsync`, `NewImportedOfferVatRateAsync`) yalnız
testlerin işlemci üzerinden çağırdığı yönlendiricilerdir.

**Altın testler** (`tests/…/Contracts/`, ortak düzenek `JobGoldenHarness.cs`): taşınan her işin pazaryerine yaptığı her
çağrı (yöntem, idempotency anahtarı, gönderilen komutun bütün alanları), iş sonucu, etki kaydı ve kiracının taşımadan
sonraki bütün tabloları sabitlendi: `ReadLoopGolden…`, `ReadJobGolden…`, `EffectReconcileGolden…`, `ActionJobGolden…`,
`LabelJobGolden…`, `PriceStockJobGolden…`, `ProductJobGolden…`, `WebhookJobGolden…`, `SingleOrderReadGolden…`. Metinler
bellekte `StringComparer.Ordinal` ile sıralanır; testler değişmez kültürde (`JobGoldenHarness.InvariantCulture`; N11 ve
Pazarama fiyat işaretlerinin özeti her makinede aynı çıkar) ve hem C hem en-US harmanlamalı veritabanında koşar. Kural: bir iş
taşınmadan önce altın testi mevcut kodla yazılıp ayrı commit'lenir; taşımadan sonra altın dosyalar bayt bayt aynı kalır.

ISLEYICI-12 kalanları: Hepsiburada'nın tek sipariş okuması ortak `ReadSingleOrderAsync`'i kullanır; Trendyol'unki farklı
mantıkta olduğu için (ipucuyla sorar, "bulunamadı"yı paket yedeğine başlangıç sayar) kendi yolundadır, paket yedeği ayrı
adımdır (`RecoverTrendyolOrderFromPackagesAsync`). Trendyol açık sipariş tarama konumu metin imleç olarak kalır. Finans
kaydı sorunları kayıtlarını `IssueRecorder.ByPrefixAsync` ile toplu okur; açma/kapama kuralları kendi sınıfındadır.

### 6.5 Kilit grupları
_Son doğrulama: 9 Aralık 2026._

Bir bağlantıda aynı **kilit grubundaki** iki iş aynı anda çalışmaz (`MarketplaceSyncExecutionLock.cs` › `GroupFor`):

| Grup | İşler |
|---|---|
| `orders` | Sipariş okumaları, sipariş mutabakatı, sipariş webhook'u, gönderim sonucu doğrulama, Shopify/HB fatura kontrolü |
| `order-invoices` | Trendyol paket fatura kontrolü |
| `order-cargo-info` | Trendyol kargo bilgisi |
| `shipment-actions` | Paket işlemi gönderme |
| `returns` | İade okuma/karar/mutabakat; iade webhook'ları |
| `stock` | Fiyat-stok işleri |
| `products` | Ürün okumaları/yazmaları, katalog, Yayın Kontrolü (gece çalışır), Pazaryeri Karşılaştırması |
| `listing-lookup` | Tekil varyant aramaları |
| `references` | Kategori/marka listeleri |
| `finance` | Dört finans okuması |
| `connection` | Diğerleri |

Grup doluysa iş hak yemeden ertelenir: webhook birkaç saniye, kullanıcı işi 10 sn, fatura kontrolü 3 dk, tekil sipariş
yenileme 30 sn (`MarketplaceSyncExecutionLock.cs` › `ContentionResult`).

### 6.6 Kota
_Son doğrulama: 9 Aralık 2026._

- **Paylaşılan kova**: API ve Worker aynı jeton kovasını kullanır; kota satıcı başına bir kez sayılır (`SharedRateLimiter.cs` › `ISharedRateLimiter`).
- Dakika başına istek sayıları tutulur, 30 günden eskisi silinir (`JobRetentionService.cs` › `RateLimitUsageRetention`).
- 429 ya da kimlik reddi gelince bağlantı + grup süre dolana kadar kiralanmaz (**bağlantı geri çekilmesi**).
- **Kota farkındalıklı çalışma** (Kuyruk Faz 3, `Worker:QuotaAwareWork:Enabled`, worker'da açık): kotası onu slotta 10 sn
  ya da daha uzun bekletecek iş koşmadan önce kuyruğa geri verilir (deneme harcanmaz, sırası korunur) ve jetonu beklenene
  kadar parkta durur; yazma işleri ve kullanıcı işlemleri hiç bırakılmaz. Aynı kovayı bekleyen istekler sıraya girer (ön
  plan önce, sonra ilk gelen); Pazarama okuma, Hepsiburada listeleme ve Trendyol finans kovalarında arka plan işleri en çok
  %80 kullanır. Ayrıntı, eşikler ve geri dönüş: `docs/RUNBOOK-KUYRUK-DAGITICI.md` 6. bölüm (`QuotaAwareWork.cs`).
- Pazaryeri kota gerekçeleri politikada yazılı (ör. Trendyol sipariş servisleri dakikada 30; ön plan payı 12, arka plan 18)
  (`ScheduleCadencePolicies.cs` › `SyncCadencePolicy`). Pazaryeri limitleri: `/marketplace-docs`.
- Panel: İşlem Takibi › **API Sağlık** tablosu (Anahtar / Yetki, Geride Kalma, Hata Oranı (24 sa), Hız Sınırı (429), Kuyruk
  Yaşı, Webhook) (`ApiHealthSignalsPanel.tsx` › `COLUMNS`).

### 6.7 Tekrarı önleyen yapılar
_Son doğrulama: 9 Aralık 2026._

| Yapı | Ne işe yarar |
|---|---|
| **Outbox** (değişiklik olayı) | Veri değişince aynı işlemde bir "değişti" olayı yazılır; API saniyede bir okuyup açık panelleri yeniler. Yayınlanan olay 3 gün tutulur. Pazaryerine mesaj göndermez. |
| **Inbox** (webhook gelen kutusu) | Her webhook teslimatı bir kez yazılır; aynı teslimat ikinci kez gelirse yeni iş açılmaz. |
| **İş tekrar anahtarı** | Aynı işin iki kez kuyruğa girmesini ve dış etkinin iki kez uygulanmasını önler. |
| **İstek tekrar anahtarı** (`Idempotency-Key`) | Yazan isteklerde aynı anahtar + aynı istek aynı cevabı döner; yarım kalmış istek körlemesine tekrar çalışmaz. Kullanıcıya özel; çalışan istek anahtarını 10 dk tutar (süre dolarsa kayıt "belirsiz" olur ve 7 gün saklanır, körlemesine tekrarlanmaz), biten isteğin cevabı 24 saat boyunca aynı anahtarla tekrar sunulur (`IdempotencyMiddleware.cs` › `InProgressLease`, `ReplayWindow`). |
| **Dış etki kaydı** | Pazaryerine yapılan her yazma önce kaydedilir; sonucu belirsiz kalırsa 2 dk'da bir süpürme **Gönderim Sonucu Doğrulama** işi açar; doğrulanamazsa "çözülemedi" kalır (`WorkerUpkeepLoops.cs` › `RunExternalEffectSweepAsync`). |

### 6.8 Sağlık izleme, yedekler, güvenlik
_Son doğrulama: 9 Aralık 2026 (canlı ölçüm notları kendi tarihleriyle durur; koddan doğrulanamaz)._

**Sağlık uç noktaları**: `/health/live` (süreç ayakta), `/health/ready` (veritabanı), `/health/queues` (kuyruk; 5 dk'dan eski
süresi geçmiş kira ya da 10 dk'dan uzun bekleyen çalıştırılabilir iş varsa 503; kilit/kota yüzünden bekleyenler sayılmaz)
(`JobQueueHealthCheck.cs` › `Evaluate`; bekleme eşiği `Health:Queues:MaximumWaitMinutes`, varsayılan 10). Kuyruk derinliği ve bu
uç nokta aynı sayım sorgusunu kullanır; sorgunun "meşgul kilit grubu" adımı `MATERIALIZED` yazılır, böylece PostgreSQL'in eski
istatistikle iş başına ayrı tarama planlaması engellenir (plan kararlıdır; `QueueHealthService.cs` › `RunnableDepthAsync`).

**Healthwatch** (`deploy/scripts/healthwatch.sh`): 5 dk'da bir, gün boyu; açılıştan sonraki ilk 10 dk atlanır. Kontroller:
ready, queues, Worker sağlığı, TLS sertifikasının bitişine 14 günden az kalması (`RAVENCIA_CERT_ALERT_DAYS`), disk ≥ %85, veritabanı bağlantıları ≥ %80, en yeni yedek 30 saatten eski; WAL arşivi açıksa (`archive_mode=on`) son arşivlenen WAL parçasının 20 dakikadan eski olması ya da arşivleme hatası (`RAVENCIA_WAL_ARCHIVE_MAX_AGE_MINUTES`); sır emaneti açıksa (`deploy/secrets/secrets_escrow.enabled`) emanetin sırlardan eski kalması (`deploy/backup/secrets-escrow.sh --check`). API iki ardışık turda
sağlıksız ve veritabanı sağlıklıysa API yeniden başlatılır (en çok 30 dk'da bir). Alarm iki ardışık başarısız turdan sonra,
sürdükçe saatte bir, düzelince bir "Recovered". Aktif bir mağazada yeni sipariş okumasının durması (`/health/order-reads` 503) ayrı bir olaydır:
iki ardışık turdan sonra bir alarm, düzelince bir "Recovered" gider, saatlik tekrar yoktur.

**Yedekler**

| Konu | Kural |
|---|---|
| Zamanlanmış yedek | Günde iki kez **11:59 ve 23:59 İstanbul**; kaçarsa açılışta telafi (`deploy/systemd/ravencia-backup.timer`) |
| Deploy yedeği | Her deploy'da taze, doğrulanmış set |
| İçerik | Veritabanı dökümü, yüklenen dosyalar + şifreleme anahtarları, SHA256SUMS (manifest de içinde, 13 Kas'tan beri), manifest; yazıldıktan sonra doğrulanır, doğrulama geçince sete `.verified` işareti yazılır |
| Google Drive yedeği (panel) | Worker yalnız `.verified` işaretli en yeni seti age açık anahtarıyla şifreleyip yükler; Drive'ın bildirdiği boyut ve MD5 gönderilen şifreli akışla tutmazsa kopya silinir ve gönderim başarısız sayılır. Aynı adlı kopya ancak son gönderimin kaydıyla (set, boyut, MD5) eşleşirse "zaten var" sayılır (`OffsiteBackupCopier.cs` › `OffsiteBackupCopier`, 13 Kas). İşaretten önce yazılmış setler gönderilmez; ilk işaretli set sonraki zamanlanmış yedekle (11:59/23:59 İstanbul) ya da deploy yedeğiyle oluşur |
| Saklama | En yeni set her zaman; son 72 saatin en yeni 5 seti; 7 gün boyunca her yarım günün en yenisi; 4 hafta haftalık; 6 ay aylık (`deploy/backup/backup.sh` › `retention_cutoffs`) |
| Disk koruması | Yeni set diski %85'i geçirecekse önce haftalık setler (en eskiden), yetmezse aylık setler silinir; son 7 günün ve son 72 saatin setlerine dokunulmaz; %95 üstünde yedek reddedilir (`deploy/backup/backup.sh` › `guard_disk_space`) |
| Geri yükleme tatbikatı | Ayın ilk pazarı 22:00 İstanbul: en yeni seti yalıtılmış geçici konteynerlerde açar; canlıya dokunmaz. Geçince de alarm kanallarına tek satırlık rapor gider (gelmediyse tatbikat çalışmamıştır) |
| Sunucu dışı kopya | `deploy/backup/offsite-copy.sh`: en yeni seti sahibin açık anahtarıyla şifreleyip (ör. Google Drive'a) yükler. Zamanlayıcı birimleri depoda hazır (`deploy/systemd/ravencia-offsite-copy.service` ve `.timer`, 09:30 ve 21:30 UTC); `install-backup-timer.sh` bunları **yalnız** `deploy/secrets` altında açık anahtar ve uzak hedef dosyası doluysa kurar. Sahip bu iki dosyayı koymadığı için sunucuda **kurulu değil** (`docs/CI-CD-DEPLOY.md` › "Sunucu dışı yedek"; sahip adımı) |
| WAL arşivi ve sır emaneti | WAL arşivi 10 Aralık 2026 paketinden beri açıktır (`archive_mode=on` compose'ta; sunucuda kurtarma noktası en çok ~5 dk geride; sunucu tümüyle kaybolursa son Drive kopyası). Sır emaneti sahibin açtığı bir adımdır, açılmadıkça kurulu değildir. WAL arşivi: günlük fiziksel temel yedek (02:30 UTC) ve yedek setlerinden önce WAL yayını (08:45 ve 20:45 UTC) (`deploy/systemd/ravencia-wal-ship.timer`; `docs/RUNBOOK-GERI-ALMA.md` bölüm 9a). Sır emaneti: `deploy/secrets/secrets_escrow.enabled` konunca günlük 08:40 UTC'de dört gizli dosyanın age'li emaneti Drive kopyasına eklenir (`deploy/backup/secrets-escrow.sh`; `docs/RUNBOOK-GERI-ALMA.md` bölüm 5). Healthwatch ikisini de izler |
| Başarısızlık | Yedek ya da tatbikat düşerse alarm gider |

(canlı, 12 Kas 22:10Z) Zamanlayıcılar doğru; disk %49 (94 / 193 GB). Yedek klasöründe yalnız 5 set var (hepsi 12 Kas
20:26–21:58Z, 156–197 MB) — saklama kuralına göre önceki yarım günlerin, haftaların ve ayların setleri de durmalıydı;
silinmeleri 12 Kas 11:36–18:02Z arasında olmuş; sahip eski setleri kendisi silmiş olabileceğini bildirdi (13 Kas; konu kapandı). `backup.sh` yorumu artık
gerçek boyutu söyler (set 0,3–0,5 GB, disk 193 GB). Aylık bakım: ayın ilk pazarı 04:00 İstanbul, paket güncellemesi; bitince alarm kanallarına başarı raporu gider (gelmediyse pencere çalışmamıştır).

**Günlükler**: üretimde konteynerler journald'a yazar, deploy'larda kaybolmaz (önerilen 2 GB / 30 gün). Okuma yalnız
salt okunur kullanıcıyla (`/prod-logs`).

**Uygulama güvenliği**: roller ve izinler 7.5'te; oturum kuralları 1.4'te; iki adımlı doğrulama 7.1'de. Hız sınırları: giriş
dakikada 10, ikinci adım/şifre değişikliği dakikada 10, genel ağ başına dakikada 1800, ürün görseli içeriği için (webhook çağrıları da ayrı sayılır) ayrıca ağ başına
dakikada 6000 (`RateLimitPolicies.cs` › `DefaultPerNetworkPerMinute`, `DefaultMediaPerNetworkPerMinute`). Bir ağdan bir hesaba 5 yanlış → o ağ o
hesap için 15 dk durur, her yeni blokta iki katı, en çok 1 gün; hesaba toplam olarak 15 dk'da 30 yanlış gelirse hesap "saldırı altında" sayılır; o sırada
yalnız daha önce o hesaba tam girmiş (30 gün) ağlar, hiç hata yapmamış ağlar ve açık oturumlar yine deneyebilir
(`SignInThrottle.cs` › `SignInThrottle`).

**CrowdSec** (saldırı engelleyici): sunucuda SSH ve Caddy günlüklerini izler. **Kurulumdan beri simülasyon modunda**: uyarı
kaydeder, hiçbir IP'yi engellemez. Sahibin IP'si dinamiktir (ev ve mobil hat), bu yüzden izin listesi **IP'ye göre değil, isteğin
şekline göre** kurulur: **panel beyaz listesi** (`ravencia/panel-whitelist`, ayrıştırıcı) panelin kendi API okumalarını,
SignalR'ı, derlenmiş dosyalarını, simgelerini ve sayfa adreslerini HTTP senaryolarından düşürür; `.env`, `.git`, `*.php`, `/wp-*`
gibi tarama yolları ve API'ye her `POST`/`PUT`/`DELETE` görünür kalır. 12 Kas 18:20Z'de sahibin tarayıcısının (TürkNet,
159.146.51.200) aldığı `http-probing` (simul)ban'ının nedeni, silinmiş bir ürünü yoklayan açık sayfanın 404'leriydi.
Beyaz liste **12 Kas 23:54Z'de simülasyon modunda kuruldu** (sahibin bildirimi); regex RE2 sınırına uyduruldu
(`deploy/crowdsec/ravencia-panel-whitelist.yaml`; `deploy/scripts/install-crowdsec.sh`; çevrimdışı test
`tests/ops/test-crowdsec-whitelist.sh`). **Sahip kararı (13 Kas):** `--enforce` **2–3 sessiz günden sonra** çalıştırılır; bu
sürede `cscli alerts list`'te sahibin IP'siyle yeni `http-*` uyarısı çıkmamalı, çıkarsa yol kuralı eklenir, IP değil. Enforce
yine **sahibin adımıdır**: `bash deploy/scripts/install-crowdsec.sh --enforce` simülasyonu kapatır, topluluk blok listesini açar
ve bir işaret dosyası bırakır (`--enforce-ssh` yalnız SSH senaryolarını gerçek engellemeye alır, GitHub runner aralıkları o senaryolardan muaf kalır;
`--simulate` geri döner); deploy bu betiği çalıştırmaz, geri dönüş yolu belgededir (`docs/CI-CD-DEPLOY.md` › "CrowdSec").
(canlı, 13 Kas: `global simulation: enabled`; 159.146.51.200 için 12 Kas 18:20Z'den kalma (simul)ban kararı durur; 12 Kas
23:54Z'den sonra yeni `http-*` uyarısı yok.) **13 Kas güvenlik taraması:** beyaz liste artık yalnız tarayıcı benzeri istemciye
uygulanır; User-Agent'ı boş olan ya da bilinen tarayıcı/kütüphane (sqlmap, nikto, nmap, masscan, zgrab, nuclei, python-requests,
curl, Go istemcisi…) olan istek, yolu ne olursa olsun senaryolara düşer. Depoda; sunucuya **sahip kurar**: deploy'dan sonra
sunucuda depo kökünden `bash deploy/scripts/install-crowdsec.sh` (bayraksız; simülasyon açık kalır, yalnız beyaz liste yenilenir ve
CrowdSec yeniden yüklenir), ardından `sudo cscli parsers inspect ravencia/panel-whitelist` ile durumun "enabled" olduğu görülür.

### 6.9 Dosyalar ve saatlik kalıntı temizliği
_Son doğrulama: 9 Aralık 2026._

- Yüklenen dosyalar (ürün görselleri, fatura belgeleri, etiketler) hesap klasöründe tutulur; klasör dışına çıkan yol
  reddedilir (`PrivateFileStorage.cs` › `Resolve`).
- **Saatlik kalıntı temizliği** (API, açılıştan 2 dk sonra ve saatte bir; `PurgedFileRetentionService.cs` › `PurgedFileRetentionService`); her adım
  ayrı çalışır, biri düşerse diğerleri sürer:
  1. **Sahipsiz dosyalar**: bilinen türden, 24 saatten eski ve hiçbir kaydın göstermediği dosya silinmek üzere işaretlenir
     (`FileAssetReferences.cs` › `OrphanAge`, `MarkOrphansAsync`).
  2. **Silinmek üzere işaretli dosyalar** diskten ve satırıyla birlikte kaldırılır; 15 dk güvenlik payı, tur başına 200; silmeden
     önce başka sahibi olup olmadığı yeniden denetlenir (`PurgedFileRetention.cs` › `Grace`, `SweepAsync`).
  3. **Değiştirilmiş eski anahtarlar** silinir.
  4. **Silinmiş bağlantıların** kalan ayarları ve satırı kaldırılır (2.7).
  5. **Tamamlanmamış yüklemeler**: bir günden eski geçici (`.staged`) dosyalardan satırı kayıtlı olanın adı düzeltilir, kaydı olmayan silinir (`PrivateFileStorage.cs` › `StagedMaximumAge`).
  6. **Görsel arşivinin sahipsiz kopyaları**: satırı silinmiş görsellerin arşiv kopyaları kaldırılır (saatte en çok 20.000 kayıt).
- Worker'ın saatlik iş temizliği **bildirim merkezinin** 7 günden eski satırlarını da siler (`JobRetentionService.cs` › `PurgePanelNotificationsAsync`; `WorkerUpkeepLoops.cs` › `RunJobRetentionAsync`; `PanelNotificationPolicy.Retention`; 6.10).
- Silinen ürünlerin görselleri ve beden tabloları, Tam Sıfırlama ve panel sıfırlamasının bıraktığı dosyalar da bu yolla gider.

### 6.10 İşlem Takibi sayfası
_Son doğrulama: 9 Aralık 2026._

- Ana sekmeler: **İşler**, **Loglar**, **Sorunlar**, **API Sağlık**, **Kuyruk ve Kota**, **Pazaryeri Karşılaştırması** (yalnız Sahip ve Yönetici görür),
  **Bildirimler** (`operations/pages.tsx` › `mainTab`).
- **İşler kategori sekmeleri** (`job-categories.ts` › `jobCategoryTabs`): Tüm İşlemler; Sipariş/Kargo (sipariş, paket, kargo, etiket,
  webhook; fatura işleri hariç); Fiyat/Stok; Ürün/Yayın (ürün, katalog, içe aktarma, yayın; görsel arşivi de burada);
  Katalog Listeleri (kategori, marka ve özellik listeleri); Müşteri Soruları; Faturalar (fatura, E-Faturam; paket fatura kontrolü ve
  Fatura Süresi Taraması da); Finans ve Hakediş; İadeler; Sistem (test, yetki kontrolü, sıfırlama — Ayarlar › Veri'nin `PANEL_FACTORY_RESET` işi de
  burada, "Panel Verisi Sıfırlama" adıyla — ve gönderim sonucu doğrulama).
- Süzgeçler: **Zaman Aralığı**, **Yön** (Okuma / Yazma / Bildirim / Panel İçi), durum çipleri ve ayrıntılı **Durum** (6.3).
  Filtreler ve sayfa adreste tutulur; geri tuşu ve paylaşılan bağlantı aynı görünümü açar (`jobs-url-state.ts` › `JobsViewState`).
- **Loglar**: **Ürün Hareketleri** (stok, fiyat, durum, iade hareketleri; 3.14) ve **Pazaryeri Gönderimleri** (pazaryerine
  gönderilen fiyat ve stok satırları) (`OperationLogs.tsx` › `views`).
- Bazı düğmeler yalnız Sahip ve Yönetici'ye açılır (`operations/pages.tsx` › `elevated`).
- **Kuyruk ve Kota** (sahip kararı, 13 Kas 2026; salt okunur, 30 sn'de bir yenilenir): worker şeritlerinin doluluğu (çalışan iş / yuva,
  yuvayı bekleyen), seçilen pencerenin işleri duruma ve iş tipine göre, her mağazanın pazaryeri kotasının son saatteki kullanımı
  (`QueueQuotaView.tsx` › `QueueQuotaView`; uçlar `/jobs/metrics`, `/jobs/metrics/lanes`, `/jobs/metrics/quota`, `/jobs/counts`:
  `JobEndpoints.cs` › `/metrics/quota`).
- **Şerit modeli ve dağıtıcı** (Kuyruk Faz 2, 27 Kas 2026; `Worker:LaneModel`; geçiş, doğrulama sorguları ve geri dönüş
  eşikleri `docs/RUNBOOK-KUYRUK-DAGITICI.md`, geri dönüşün yayını `docs/RUNBOOK-GERI-ALMA.md` 2b). Çalışan model
  28 Kas 2026'dan beri `dispatcher`'dır; geri dönüş `flexible` (önceki 11 şerit, 20 slot tek havuz). Dağıtıcıyla:
  - **Şeritler iş türüne göre**, her iş tek bir şeride düşer (`DispatcherLanes.LaneFor`); slotlar toplam 20
    (`Worker:Dispatcher:Reserved:<şerit>`, `Share:<şerit>`):

    | Şerit | Ne taşır | Ayrılmış / asgari | Pay | Neden |
    |---|---|---|---|---|
    | Kullanıcı | Panelden tek tek başlatılan işler (öncelik -3 ve altı): paket, iade, etiket, elle sipariş yenileme, fatura kesme ve iletme | 2 | 0 | Kullanıcı bekler (hedef 5 sn); iki slot pay değil garanti |
    | Webhook | Pazaryeri bildirimleri (öncelik 0 ve üstü) | 1 | 0 | Kısa işler; kendi slotu hiç dolmaz, hedef 5 sn |
    | Pazaryerine Yazma | Yazmalar (öncelik 0 ve üstü); öncelik -3 olsa da fiyat-stok gönderimi (toplu fiyat yayınında ürün başına bir iş) ve otomatik geri okumalar (`INVOICE_RECONCILE`, `*ORDER_INVOICE_RECONCILIATION`, `EXTERNAL_EFFECT_RECONCILE`) | 1 | 1 | Bir yazma okumaların arkasında beklememeli; yüzlerce fiyat işi Kullanıcı slotunu tutmasın |
    | Elle Başlatılan Okuma | Diğer kısa okumalar (öncelik 0-2) | 0 | 0 | Az ve kısa; boş ortak slotu kullanır |
    | Sipariş Okuma | Bütün pazaryerlerinin yeni sipariş ve kurtarma okumaları | 3 asgari | 0 | Siparişler en önce okunur; asgari hiç ödünç verilmez |
    | Durum Taraması | Açık sipariş durumları | 2 asgari | 0 | Sipariş okumasıyla aynı kilit grubu; 3 asgari iadeyi yavaşlatıyordu (replay) |
    | İade | Yeni iade ve iade durumu okumaları | 0 | 2 | |
    | Toplu İşler | Toplu fatura, toplu ürün güncelleme ve yayın (öncelik -2), dosyadan içe aktarma (`IMPORT_PREVIEW`, `IMPORT_APPLY`), panel ve bağlantı sıfırlaması (`PANEL_FACTORY_RESET`, `CONNECTION_FULL_RESET`, öncelik -3) | 0 | 2 | Yüzlerce iş ya da uzun bir sıfırlama tek kullanıcı işinin önüne geçmesin |
    | Katalog | Ürün çekme, yapı aktarımı, yayın doğrulaması | 0 | 2 | |
    | Arka Plan | Uzlaştırma, soru, finans, liste ve diğer zamanlanmış okumalar (öncelik 3 ve üstü) | 0 | 2 | |
    | İlk Çekim | Yeni mağazanın ilk çekimi (öncelik -1) | 0 | 2 | |

    Ayrılmış 4 + asgari 5 = 9 slot başka şeride hiç verilmez; kalan 11 ortak slottan her şerit işi varken payı kadarını önce
    alır, boşken başkası kullanır. Kullanıcı'nın ikinci ayrılmış slotu ortak slotlardan geldi (ikinci doğruluk incelemesi):
    boşta beklediği için açılış dalgasında durum taraması p95 44 → 63 sn (hedef 300 sn), iade p95 62 → 70 sn olur. Slotu
    Pazaryerine Yazma'nın ayrılmışından almak bunu geri getiriyordu ama o zaman yazmalar uzun arka plan okumalarının
    arkasında ~15 dk bekledi (replay); yazmanın garantisi seçildi. Şerit eşlemesi yalnız dağıtıcınındır: işlerin öncelik değerleri değişmez, `flexible` ve
    `legacy` modellerinde öncelik -3'ün hepsi yine kullanıcı şeridindedir (ikinci doğruluk incelemesi, 28 Kas).
  - **Karar tek yerde** (`DispatcherCore.Decide`, saf ve deterministik). Boş slot sırayla: ayrılmış/asgarisinin altındaki
    şeride; sonra payının altındaki şeride; sonra payının ötesindeki kısa iş şeridine (Kullanıcı, Webhook, Yazma, Elle
    Başlatılan Okuma, Sipariş, Durum, İade); en son toplu ve uzun şeritlere (Toplu İşler, Katalog, Arka Plan, İlk Çekim).
    Aynı basamakta payının en az ötesinde çalışan şerit, eşitse tablo sırası. `LaneDispatcher` tek döngüdür ve **işleri tek
    tek kiralar**; hangi işin kiralanacağı yine `JobLeaseService`'tedir (öncelik, mağazalar arası 15 dk öne alma, kilit
    grupları, kota geri çekilmesi ve bekletmesi, pazaryeri sınırları, mağaza sınırı).
  - **Mağaza sınırı** (`ConnectionCap` 3, `CappedLanes` = Katalog, Arka Plan, İlk Çekim): bir mağazanın bu üç şeritteki işleri
    **birlikte** sayılır; mağaza aynı anda en çok 3 yığın işi çalıştırır. Sipariş, durum, iade, webhook, yazma, toplu ve
    kullanıcı işleri sınıra girmez ve sayılmaz. Varsayılan ikinci incelemeden (28 Kas) beri 3: replay'in ölçtüğü her hücrede
    2'den iyi (bir mağazanın 50 işlik selinde arka plan p95 444 → 210 sn, sipariş okuması maks 35 → 12 sn; Tüm Ürünleri Çek'te
    sipariş okuması p95 9,6 → 8,2 sn; iki 8,5 dk'lık referans okuması varken mağazanın uzlaştırmaları ~500 → ~15 sn). Bedeli
    kalır: iki yeni mağazanın altı ilk çekim işi üçer üçer çalışır, sonuncusu ~11 dk sonra başlar (bugün ~3 dk, sınır 2'de ~21
    dk). Sınırı bütün şeritlere yaymak sipariş okumasını bozar (Tüm Ürünleri Çek'te p95 ~1,7 → 21 sn).
    `Worker:Dispatcher:ConnectionCap` ile değiştirilebilir.
  - **Erteleme** (`DeferStatusScans`, varsayılan açık): mağazanın aynı kilit grubunda **şu an kiralanabilecek bir yeni sipariş
    okuması** (`*_ORDER_SYNC`, öncelik 0-2: kota bekletmesinin hiç tutmadığı aralık; vadesi gelmiş, geri çekilmede değil,
    mağaza sınırında değil) varken durum taraması ve arka plan işi (örneğin `ORDER_RECONCILIATION`) kiralanmaz; önce siparişler
    okunur. Kurtarma okuması (`*_ORDER_RECOVERY_SYNC`, öncelik 6, 15 dk'ya kadar kota bekletmesinde kalabilir) ve ilk çekimin
    sipariş okuması (öncelik -1) erteletmez. Kira ve sayım aynı koşulu aynı parametrelerle uygular (`JobDeferral`). Sipariş
    okuması geldiğinde zaten çalışan bir uzlaştırmayı bekler.
  - **İşi nereden öğrenir**: NOTIFY yükü `job:<tip>:<öncelik>` o şeridi hazır yapar; vadesi gelen iş (due-time wake) ve kota
    bekletmesinin bitişi de öyle. Kira boş dönerse tek bir "sayım" sorgusu her koşulabilir işi mağazasıyla ve onu tutan
    mağazayla (`HeldBy`: o mağazanın aynı kilit grubundaki çalışan işi, mağaza sınırı, öndeki sipariş okuması ya da dolu bir
    bölme sınıfının işini çalıştıran mağaza) listeler. Yalnız bir mağazaca tutulan şerit o mağazanın bir işi bitince yeniden
    dener; nedeni adlandırılamayan şerit en çok saniyede bir denenir (bir iş bitişi her engelli şeridi sorgulatmaz); boş
    şerit bildirim gelene kadar sorgulanmaz. Bildirim kaybolsa bile sayım her 15 sn'de (`SafetyTickSeconds`), Kullanıcı,
    Webhook ya da Yazma bekliyorken her 5 sn'de bir okunur. Boşta işçi saniyede ~0,09 sorgu yapar (esnek modelde ~1,5).
  - **Hatalar**: kira ya da sayım 10 sn'de dönmezse iptal edilir (`LeaseTimeoutSeconds`) ve şerit 1, 2, 4 ... 15 sn bekler.
    Zaman aşımı yalnız iş satırı kilitlenene kadar geçerlidir: satır kilitlendikten sonra kira kaydı ve COMMIT iptal edilmeden
    tamamlanır (`JobAttemptStart.FinishOnceLocked`), yani iş yarım kirada kalıp reaper'ı beklemez ve bir deneme hakkı yanmaz.
    Döngünün bir turu hata verirse günlüğe (her hata türü dakikada bir kez) yazılır, 1 sn sonra döngü sürer. Worker'ın sağlık
    dosyası son başarılı dağıtıcı turunu izler; tur durursa watchdog worker'ı yeniden başlatır. `SafetyTickSeconds`,
    `Worker:HealthStaleAfterSeconds` değerinden kısa değilse açılışta uyarı yazılır ve sayım aralığı onun üçte birine indirilir
    (boştaki worker boşuna yeniden başlatılmasın). Kapanışta çalışan işler
    bitirilir (yazma işi tamamlanır, okuma kuyruğa geri verilir), sonra döngü durur.
  - Ölçüm: denemenin `Lane` sütunu yeni şerit adını (`kullanici`, `siparis-okuma` ...), `Borrowed` "şeridin kendi payının
    (ayrılmış + pay) dışında çalıştı" bilgisini yazar. `WaitSlotMs` dağıtıcıda slot için beklemedir: bütün bekleme eksi kilit,
    geri çekilme ve kota bekletmesi (sayım ve kira gecikmeleri, engelli şeridin yeniden deneme aralığı dahil; nedeni bilinmeyen
    bekleme kalmaz).
  - Kanıt: `QueueReplayTests` iki modeli aynı sahte saat ve kira modeliyle oynatır (5 tohum, ortanca ve en düşük-en yüksek
    bant; canlı 27 Kas 13:33-19:43 penceresi esnek modelde canlının p95 ve maksına tolerans içinde oturur).
- **Bildirimler** (bildirim merkezi; sahip kararı, 13 Kas 2026): zilin gösterdiği **her bildirim** sunucuda **7 gün** saklanır;
  zilden temizlenenler "Zilden Kaldırıldı" etiketiyle, hesap geneli uyarılar "Herkese" etiketiyle kalır. Yeniden eskiye, sayfada
  50 kayıt; kategori, önem, tarih, durum (Okunmuş/Okunmamış) ve arama süzgeçleri vardır; ilk sayfa 30 sn'de bir yenilenir.
  Salt Okunur dahil her rol bildirimleri okur; yazma ve okundu işaretleme çalışan rollerindir. 7 günü geçen satırı Worker'ın
  saatlik temizliği siler (`NotificationCenter.tsx` › `NotificationCenter`; `NotificationEndpoints.cs` › `MapNotificationEndpoints`; `PanelNotificationContracts.cs` › `PanelNotificationPolicy`;
  `JobRetentionService.cs` › `PurgePanelNotificationsAsync`; `RoleAuthorizationMiddleware.cs` › `WorkingRoles`).

### 6.11 Kayıt kancaları: bir `SaveChanges` yazılan satırlardan başka ne yapar
_Son doğrulama: 10 Aralık 2026 (büyük iş 7: faz F0 görünürlük; F2 iş meta verisi, F3 alıcı türü ve F4 müşteri arama adı kancaları kalktı, `AppendOnlyGuard` öne alındı; ARC-002 kapanış faz A: hata politikası tablosu, adım başına süre bütçesi ve atlama envanteri; davranış değişti: fabrikasız (elle kurulmuş) iş artık `SaveChanges`te reddedilir)._

Panelin veritabanı bağlamı (`AppDbContext`) her kayıtta, çağıranın görmediği adımlar da çalıştırır: değişen satırlardan
türetilen sütunlar, değişiklik olayları, korumalar, model bağları, zil bildirimleri. Bu adımların **tek listesi**, adları,
tetikleyen varlık türleri ve yan etkileri kodda `src/MarketplaceHub.Infrastructure/Persistence/SaveHooks.cs` › `Pipeline`'dadır;
`SaveChangesAsync` o listedeki adımları **tam bu sırayla** çağırır ve `SaveHooksArchitectureTests` listeyle yöntemin, listeyle
kancaların okuduğu varlık türlerinin ve listeyle bu tablonun uyuşmasını sabitler (yeni kanca, silinen kanca ya da değişen sıra
testi düşürür); `SaveHookScopeArchitectureTests` ayrıca gövdeleri ifade ifade okur: adımın kapsamı (`using (SaveHooks.Time(…))`)
dışında kalan çağrı, kanca olmayanların kısa listesinde değilse ve bir adımın sarmaladığı çağrı kaydın `Source`'unun adıyla
uyuşmuyorsa testi düşürür. Senkron `SaveChanges` aynı tek yolu çalıştırır. Birden çok SQL ifadesi yazan kayıtta EF kendi işlemini
`EntityFrameworkWrite` içinde commit eder; `CommitDeferredModelValuesRefresh` ve `CommitInvoiceProblemFlush` o kayıtlarda orada çalışır. Kancalar tek tek çıkarılıyor: `IntegrationJobMetadata` (F2) ve `OrderBuyerType` (F3) ve `OrderCustomerSearchName` (F4) kancaları kalktı (alanlar yazıldıkları yerde, `IntegrationJobFactory.New` ve `OrderSnapshots`, dolar; `SaveChanges` yalnız eksiğini hata olarak reddeder), diğerleri yerinde; ham SQL ve
`ExecuteUpdate` yazarları kancaları atlar (`HookedTableBulkWriteArchitectureTests` bu atlamaları sayar ve artmasına izin vermez).

Her adımın süresi `marketplacehub.persistence.save_hook.duration` ölçümüne (saniye; tek etiket `hook` = adım adı; çağrı sayısı =
ölçümün sayısı) yazılır; dinleyici yokken adım başına tek bayrak denetimidir. `EntityFrameworkWrite` satırın kendi yazımıdır (kanca
değil): kancaların süresini yazımla karşılaştırmak içindir.

| Adım | Evre | Tetikleyen varlıklar | Yan etki |
|---|---|---|---|
| `AppendOnlyGuard` | Yazımdan önce (1) | `AuditLog`, `OrderStatusHistory`, `ProductChangeEntry`, `InvoiceLine`, `InvoicePartySnapshot`, `InvoiceDocument`, `InvoiceSubmissionAttempt`, `MarketplaceDelivery`, `MarketplaceInvoiceReferenceHistory` | Eklenebilir-yalnız satır değiştirilir ya da silinirse hata fırlatır, hiçbir şey yazılmaz |
| `IntegrationJobMetadataCheck` | Yazımdan önce (2) | `IntegrationJob` | Kanca değil, denetim: kaynak türü hâlâ "jobs" olan ve iş türünün kaynak, işlem ya da tetikleyici türü vermesi gereken yeni iş (elle kurulmuş, `IntegrationJobFactory.New`'den geçmemiş) hata fırlatır; hiçbir şey doldurulmaz. Üç alan işin kurulduğu yerde (`IntegrationJobFactory.New`) iş türünden dolar. Denetimin kendisi iş ekleme kapısının yanındadır (`JobEnqueuer.CheckBuiltByFactory`); kayıt yalnız onu çağırır |
| `OrderBuyerTypeCheck` | Yazımdan önce (3) | `Order` | Kanca değil, denetim: yeni ya da müşteri/fatura adresi görüntüsü değişen siparişin `BuyerType`'ı görüntülerinin verdiği değere eşit değilse (görüntüler `OrderSnapshots` dışından yazılmış) hata fırlatır; hiçbir şey doldurulmaz. Tür, görüntülerin yazıldığı yerde (`OrderSnapshots.Write` / `Derive`) dolar. Görüntüsü değişmeyen kayıt denetlenmez; türü boş sipariş saatlik doldurma geçişini bekler |
| `OrderCustomerSearchNameCheck` | Yazımdan önce (4) | `Order` | Kanca değil, denetim: yeni ya da görüntüsü (müşteri, teslimat adresi, fatura adresi) değişen siparişin `CustomerSearchName`'i görüntülerin verdiği isme eşit değilse ya da damgası yoksa (değişen siparişte: önceki damgayla aynıysa) hata fırlatır; hiçbir şey doldurulmaz. İsim ve yeni damga, görüntülerin yazıldığı yerde (`OrderSnapshots.Write` / `Derive`) dolar. Görüntüsü değişmeyen kayıt denetlenmez
| `ResetReaddressedOfferMarks` | Yazımdan önce (5) | `MarketplaceVariantLink` | Adresi değişen ya da silinen varyant bağının teklifleri (bir sorguyla yüklenir) "gönderilmedi" olur: LastPriceHash, LastStockProjectionVersion, LastSentCode silinir |
| `SyncCursorProgress` | Yazımdan önce (6) | `SyncCursor` | İmleç ya da filigran ilerlediyse LastCursorAdvancedAt yazılır. İmleç alanlarını (`OpaqueCursor`, `LastModifiedWatermark`, `LastSuccessAt`) yazan bütün yerler tek kapıdan, `SyncCursorWrites`'tan geçer (`SyncCursorWriterArchitectureTests` doğrudan atamayı yasaklar); kural kapının yanında, `SyncCursorProgressTracker.Settle`'dadır ve kayıt anında son değerleri saklı değerlerle karşılaştırır (damga, yazıcının konumdan sonra koyduğu sayılara da baktığı için kapı çağrısında hesaplanamaz). `SyncCursorProgressDoorArchitectureTests` kuralın `AppDbContext`'e dönmesini, başlatıcıda konum yazımını ve toplu kapı yazımlarının yeni çağıranını yasaklar |
| `DataChangeOutbox` | Yazımdan önce (7) | 22 tür: sipariş, sipariş satırı, paket, paket satır dağılımı, ürün, varyant, görsel, stok kalemi, stok defteri, rezervasyon, iade, iade satırı, fatura, fatura satırı, fatura belgesi, elle fatura belgesi ve teslim durumu, pazaryeri fatura referans geçmişi, pazaryeri teslimi ve durumu, bağlantı, soru | Eklenen, değişen ya da silinen her satır için kaynak türü, küme ve kayıt başına bir değişiklik olayı (yalnız "son kontrol" saati değişen satır hariç); raporlar, panel yenilemesi ve rapor önbelleği bunlara bağlıdır |
| `ReturnCardColumnsBefore` | Yazımdan önce (8) | `ReturnClaim`, `ReturnLine`, `ReturnDecision` | Kayıtla eklenen/değişen iadenin TabGroup, CardSplit, ApprovedAt sütunları (iki okuma); diğer iadeler `ReturnCardColumnsAfter`'a bırakılır. İki adım da kapıdan geçer (`ReturnCardColumns.SettleBeforeSaveAsync` / `SettleAfterSaveAsync`, koruması kendi içinde); sütunları yalnız `ReturnCardColumns` yazar, kaydı atlayan iade yazımları (iptal temizliği, veri temizliği, onarım) adlıdır ve onarım geçişi bağlı kalır: `ReturnCardColumnsDoorArchitectureTests` |
| `ProductModelLinkCapture` | Yazımdan önce (9) | `Product`, `ProductVariant`, `ProductAttributeAssignment`, `ProductSizeChart`, `ProductMedia` | Değişen kart, varyant, model kodu, marka ve verilen model alanları yazımdan önce okunur (özgün değerler sonra yok) |
| `CatalogListGenerationBump` | Yazımdan önce (10) | `Product`, `ProductVariant` | Kartı/varyantı değişen kiracının sayacı artar (ürün listesinin önbellekli kural denetimi). Kural `CatalogListGenerations` içindedir; kaydı atlayan toplu/ham SQL kart-varyant yazanları (`ProductDeleteService`, `ProductEditorSaveService`, `OperationalDataMaintenanceService`, `PanelFactoryResetService`, `ModelMirror`, `ProductModelLinks`) sayacı kendileri, yazımdan ve kendi işlemlerinin onayından sonra artırır; `CatalogListGenerationDoorArchitectureTests` artırmayan yazanı kırmızıya çevirir |
| `InvoiceProblemCapture` | Yazımdan önce (11) | `Invoice`, `ShipmentPackage`, `Order` | Satış faturasının sorun durumu hareketi ve "fatura gerekmiyor" kararını değiştiren paket/sipariş hareketi okunur; hata günlüğe yazılır, kayıt bildirimsiz sürer |
| `ProductModelLock` | Yazım çevresi | (model bağı varsa) | Kaydın alan verdiği model satırları kilitlenir (kaydın işleminde) |
| `ProductModelGiveNewCards` | Yazım çevresi | (model bağı varsa) | Yeni karta eklenmeden önce kendi modeli ("#kart-no") ve model değerleri verilir |
| `EntityFrameworkWrite` | Yazım | | Satırların kendisi yazılır (kanca değil, ölçüm işareti) |
| `CatalogListGenerationBumpAfter` | Yazımdan sonra | | Yazımdan önce bulunan kiracıların sayacı bir daha artar |
| `ReturnCardColumnsAfter` | Yazımdan sonra | | Satırları/kararları kaydedilen diğer iadelerin kart sütunları veritabanındaki hâlinden yazılır (koşullu güncelleme) |
| `ProductModelLinkAfterSave` | Yazımdan sonra | (model bağı varsa) | Kartlar modeline bağlanır (`products.FamilyId`), model açılır/yeniden anahtarlanır/silinir, değerleri yazılır (ModelMirror, ProductModelValues, EffectiveCatalog) |
| `ProductModelSettleFresh` | İşlemden sonra | (model bağı varsa) | Yeni kartlara verilen kendi modeller kart satırları oturunca kesinleşir |
| `DeferredModelValuesRefresh` | İşlemden sonra | | Çağıranın işleminde ertelenen modellerin türetilmiş değerleri yenilenir |
| `InvoiceProblemRecord` | İşlemden sonra | (yakalama bir şey bulduysa) | Zilin fatura sorun bildirimleri yazılır; çağıranın işlemindeyse onun commit'ine ertelenir |
| `GivenModelFieldsForget` | İşlemden sonra | | Bu kayıt için verilen model alanları unutulur (başarısız kayıt yeniden deneme için tutar) |
| `ProductModelFreshForget` | Kayıt başarısızsa | | Yeni kartlara verilen kendi modeller geri alınır |
| `ModelMirrorReportForget` | Kayıt başarısızsa | | Başarısız kaydın "modele yazıldı" bildirimi düşürülür |
| `CommitDeferredModelValuesRefresh` | Her commit'te | | Ertelenen model değerleri commit'ten hemen sonra yenilenir |
| `CommitInvoiceProblemFlush` | Her commit'te | | İşlem içindeki kayıtların fatura sorun bildirimleri commit'ten sonra yazılır |
| `InvoiceProblemSavepoints` | Kayıt noktasında | | Bekleyen bildirimler kayıt noktasında sayılır, ona dönüşte kesilir (süre ölçülmez) |
| `InvoiceProblemDrop` | İşlem commit'siz biterse | | İşlemin bekleyen fatura bildirimleri düşürülür (süre ölçülmez) |

Sıranın nedenleri (yalnız bunlar bağımlılıktır; kalanı bağımsızdır): `AppendOnlyGuard` ve `IntegrationJobMetadataCheck`, `OrderBuyerTypeCheck` ve `OrderCustomerSearchNameCheck` en başta çalışır (fırlattıklarında outbox olayı, sipariş sütunu ya da temizlenmiş gönderim işareti izleyicide kalmaz); `DataChangeOutbox`, `ReturnCardColumnsBefore`'dan önce
gelir (kart sütunları iadede kendi olayını doğurmaz); `ProductModelLinkCapture` ve `InvoiceProblemCapture` özgün değerleri
yazımdan önce okur; model satırları kart satırı yazılmadan kilitlenir; ürün listesi sayacı yazımdan önce ve sonra artar;
fatura bildirimi hiçbir zaman çağıranın (serileştirilebilir) işlemine yazılmaz.

**Hata politikası ve süre bütçesi.** Her adımın başarısız olunca ne yaptığı ve en çok ne kadar sürebileceği kodda tek tablodadır
(`SaveHookPolicies.cs` › `All`); `SaveHookPoliciesArchitectureTests` tabloyu boru hattıyla eşler ve politika matrisini sabit bir liste olarak
tutar. Yedi politika vardır: **Rejects** (koruma ya da denetim: hiçbir şey yazılmadan hata fırlatır; `AppendOnlyGuard` ve üç `…Check`),
**Throws** (hata kaydı düşürür, kayıt geri alınır; çoğu adım), **ThrowsInTransactionElseLogged** (`ReturnCardColumnsBefore/After`: işlem
içinde kaydı düşürür, dışında günlüğe yazıp sürer, kart sütunları saatlik onarımı bekler), **ThrowsInTransactionElseRecordedAsIssue**
(`ProductModelLinkAfterSave`: işlem içinde kaydı düşürür, dışında `PRODUCT_MODEL_LINK_FAILED` sorunu açar), **RecordedAsIssue**
(`DeferredModelValuesRefresh`, `CommitDeferredModelValuesRefresh`: commit sonrası, sorun açılır, commit durur), **SwallowedAndLogged**
(`InvoiceProblemCapture/Record`, `CommitInvoiceProblemFlush`: fatura akışı bildirim yüzünden asla düşmez; adım başına dakikada en çok bir uyarı)
ve **Bookkeeping** (bellek içi defter tutma). Politikası "kaydı düşürür"ten fazlası olan adımlar kendini gösteren testi tabloda adıyla
taşır; testi henüz olmayanlar testteki açık boşluk listesindedir (yalnız kısalır). Her adımın süre bütçesi aynı tablodadır
(`BudgetMs`): adım bütçeyi aşarsa `marketplacehub.persistence.save_hook.over_budget` sayacı artar (etiket `hook` = adım adı) ve adım başına
dakikada en çok bir uyarı günlüğe yazılır ("SaveChanges step … took … ms, over its budget of … ms"; satır, kiracı ya da değer yok). Bütçeler
sakin bir sunucunun çok üstünde başlangıç değerleridir; bir haftalık canlı `save_hook.duration` okumasıyla sıkılaştırılır (sahip adımı; gözden geçirme tarihi `ShadowCodeRegistryArchitectureTests` tablosundadır).

**Kancaları atlayan yazımlar.** `ExecuteUpdate`/`ExecuteDelete` ve ham SQL yazarları bu adımları çalıştırmaz.
`HookedTableBulkWriteArchitectureTests.Allowed` bunları sayar ve artmasına izin vermez (atlama, anahtar ve dosya sayısının tavanları `HookBypassInventoryArchitectureTests` içinde sabit olarak durur ve yalnız düşer; sayı bu belgede tekrarlanmaz);
`HookBypassInventory.cs` her dosya için hangi sembollerin yazdığını, neden güvenli olduğunu ve atlanan adımın işini hangi onarımın
(ör. saatlik `BackfillAsync`, iade kartı sütunu onarımı, model taraması, sıfırlamanın kendi olayı) telafi ettiğini yazar;
`HookBypassInventoryArchitectureTests` her dosyanın girişi olmasını, girişin adlandırdığı sembollerin dosyada durmasını ve atlanan
adımın boru hattından türetilebilmesini (adı elle yazılmaz) sınar. Yeni bir atlama hem tabana hem bu envantere nedeniyle eklenir
ya da izleyiciden geçer.

**Fatura durumu tek kapıdan yazılır.** Faturanın durumu (`Status`, `LastErrorCode`, `ExternalReference`) ve teslim yeniden deneme sayaçları
(`DeliveryRetryAttempts`, `DeliveryRetryNextAt`) yalnız `InvoiceStatusTransition` (`InvoiceStatusTransition.cs`) üzerinden yazılır: tek alanlı
yöntemler (`SetStatus`, `SetErrorCode`, `ClearError`, `SetExternalReference`, `SetDeliveryRetryAttempts`, `CountDeliveryAttempt`,
`SetDeliveryRetryNextAt`) ve eski kodun iki alanı art arda yazdığı yerlerde bileşik yöntemler (`Move`: durum sonra hata kodu,
`SetDeliveryRetry`: sayaç sonra zaman). Yöntemler eski atamanın aynısını koşulsuz ve aynı sırayla yapar; eski durumu yakalamaz, bildirim
çağırmaz: bildirim hâlâ `SaveChanges`'teki `InvoiceProblemCapture`/`InvoiceProblemRecord` adımlarından gelir (davranış değişmedi).
`InvoiceStatusWriterArchitectureTests` derlenmiş derlemelerdeki `Invoice` ayarlayıcı çağrılarını okur (tür bazlıdır, değişken adı
gizleyemez): yardımcı dışında yalnız yeni fatura kuran yöntem (`InvoiceDraftService.CreateDraftAsync`) bu alanları ayarlayabilir; toplu
`SetProperty`, `Property(...).CurrentValue` ve `UPDATE billing.invoices` yazımları kaynak metinde taranır.

---

## 7. Sistem Ayarları, Kullanıcılar, Bildirimler ve Veri Temizliği
_Son doğrulama: 9 Aralık 2026._

**Sistem Ayarları** altı grup sekmesinden oluşur; bir grubun birden çok bölümü varsa grup içinde ikinci sekme satırı çıkar.
Açık bölüm adreste `?tab=` ile tutulur; bilinmeyen değer Authenticator'ı açar (`SystemSettingsPage.tsx` › `settingsSectionFrom`).

| Grup | Bölüm (`tab`) | Kim görür / değiştirir |
|---|---|---|
| Güvenlik ve Oturumlar | Authenticator (`auth`), Oturumlar (`sessions`), Alarm Bildirimleri (`alerts`) | Authenticator ve Oturumlar: herkes, kendi hesabı için. Alarm Bildirimleri: Sahip ve Yönetici |
| Kullanıcılar | Kullanıcılar (`users`) | Yalnız Sahip ve Yönetici (okuma dahil) |
| Veri | Veritabanı Temizliği (`database`), Google Drive Yedeği (`offsite`) | Veritabanı Temizliği: Sahip ve Yönetici. Google Drive Yedeği: okuma Sahip ve Yönetici, hedefi değiştirme yalnız Sahip (7.5) |
| Yapay Zekâ | Yapay Zekâ (`ai`) | Sahip ve Yönetici |
| Kargo Ayarları | Gönderici ve Yazdırma (`sender`), Etiket Ölçüleri (`dims`), Etiket Tasarımı (`designer`) | Okuma herkes; kaydetme Sahip ve Yönetici |
| Görünüm | Okunabilirlik ve Tema (`read`), Renk Paleti (`palette`), Kayıtlı Temalar (`themes`), Bildirimler (`notify`) | Okuma herkes; kaydetme Sahip ve Yönetici |

Ayarlar **hesap düzeyinde** saklanır (`SettingsEndpoints.cs` › `MapSettingsEndpoints`). Kaydetme sürüm kontrolüyle yapılır; başka bir
oturum araya kaydettiyse "Ayarlar başka bir oturumda değişti" (`SettingsEndpoints.cs` › `Precondition`). (canlı: `ai` v4,
`alert-email` v1, `appearance` v64, `shipping-label` v4, `orders-resend-reminder` v3.)

### 7.1 Güvenlik ve Oturumlar
_Son doğrulama: 9 Aralık 2026._

**Authenticator** (iki adımlı doğrulama, TOTP — telefon uygulamasının ürettiği 6 haneli kod): kurulum üç adım.

1. **Parola**: Mevcut Parola; yalnız bu kurulum için doğrulanır, saklanmaz.
2. **QR Kod**: Google Authenticator, Microsoft Authenticator ya da uyumlu uygulamayla taranır. Okunamazsa **Kurulum
   Anahtarını Elle Göster**. Ardından 6 haneli kod.
3. **Kurtarma Kodları**: **yalnız bir kez** gösterilir; pencere Esc ya da dışına tıklamayla kapanmaz, yalnız **Kodları
   Sakladım** ile. **Kopyala** panoya alır.

Doğrulama açıkken "Hesabınız Korunuyor" ve kalan kurtarma kodu sayısı görünür. **Panelde doğrulamayı kapatma düğmesi yok.**
Yanlış kod oturum içinde sayılır, 5. yanlışta oturum kapanır (`MfaAttemptPolicy.cs` › `RegisterFailure`). Yükseltilmiş rollerde doğrulama
zorunluluğu ayarı varsayılan **kapalı** (`ElevatedRoleMfaMiddleware.cs` › `ElevatedRoleMfaMiddleware`). (canlı: tek kullanıcı, Sahip; TOTP kurulumu
tamamlanmamış.)

**Oturumlar**: aktif oturumlar ("Bu Cihaz" en üstte; son etkinlik ve bitiş zamanı İstanbul saatiyle) ve ayrı listede kapalı
oturumlar. İşlemler: **Oturumu Sonlandır**, **Diğer Tüm Oturumları Kapat**, **Kaydı Sil**, **Kapalı Oturumları Sil**; hepsi
onay penceresiyle. Sonlandırmak o cihazın bağlantısını keser; kaydı silmek yalnız geçmiş satırını kaldırır. (canlı: 2 aktif.)

**Alarm Bildirimleri** (`AlertEmailSection.tsx`): sunucunun **sağlık izleme, yedek, deploy ve geri alma**
alarmları bir Gmail hesabından e-postayla gönderilir.

- **Gönderen Gmail Adresi**; **Uygulama Şifresi** (Google'ın 16 harflik uygulama şifresi, hesap şifresi değil; sunucu hiç geri
  göndermez, ekranda "Kayıtlı" ve **Değiştir**); **Alıcılar** (en çok 5).
- **Test E-postası Gönder** yalnız kaydedilmiş ayarlarla çalışır.
- Sunucu bu ayarların bir kopyasını tutar; panel çökse de alarm gider. Panel ayarı tek doğru kaynaktır; her alarmdan önce ve
  her deploy'da eşitlenir (`deploy/scripts/alert-settings-sync.sh`). Alarmı üretenler: sağlık izleme, başarısız yedek ya da
  tatbikat, başarısız/geri alınmış deploy (`deploy/scripts/send-alert.sh`). (canlı: ayar kayıtlı, 3 Kas.)

### 7.2 Veri › Veritabanı Temizliği
_Son doğrulama: 9 Aralık 2026._


Bütün sayfa (kategori sayıları, pazaryerleri listesi ve sıfırlama) yalnız **Sahip ve Yönetici**'ye açıktır; diğer roller
"Veritabanı temizliğini yalnız hesap sahibi ve yöneticiler görür ve yapar." uyarısını görür ve sayfa başka bir şey sormaz
(`DataResetSection.tsx` › `forbidden`; `RoleAuthorizationMiddleware.cs` › `ReadRoles`). Üç parça var. Kategori silme ve pazaryeri
sıfırlaması alt çubuktaki onay kelimesiyle çalışır: bazı veri türleri seçiliyse **Verileri sil**, **bütün veri türleri**
seçiliyse **PANELİ SIFIRLA**; Paneli Tamamen Sıfırla'nın kendi onay kelimesi de **PANELİ SIFIRLA**'dır.

**a) Kategori grupları** (19 kategori, `PanelFactoryResetInventory.cs` › `Groups`). Bağımlılık: Siparişler seçilince Faturalar da
seçilir; Ürünler seçilince Stok ve Fiyatlar da seçilir; bir kategori kaldırılınca ona bağlı olanlar da kalkar.

| Bölüm | Kategori | Silinenler (özet) |
|---|---|---|
| Satış ve Faturalar | Faturalar ve Belgeleri | Faturalar, satırları, gönderim denemeleri, pazaryerine teslim kayıtları, elle yüklenen fatura belgeleri, gizlenen paket listesi |
| | Siparişler, Paketler ve İadeler (Faturalar'ı da seçer) | Siparişler, satırlar, durum geçmişi, paketler, gönderi belgeleri, iade talepleri, kararları, kanıtları, iade stok işlemleri |
| | Müşteri Soruları | Sorular ve soru eşitleme durumu |
| | Soru Cevap Şablonları | Hazır cevaplar |
| | Finans, Hakediş ve Kargo Faturaları | Finans hareketleri, hakediş siparişleri, kargo faturası kalemleri, finans eşitleme durumu |
| Katalog | Stok ve Fiyatlar | Stok kalemleri ve hareketleri, rezervasyonlar, kanal teklifleri ve fiyatları, fiyat geçmişi |
| | Ürün Seçenekleri | Seçenek grupları, değerleri, varyant bağları |
| | Ürünler (Stok'u da seçer) | Ürünler, varyantlar, görseller, özellik atamaları, beden tabloları, pazaryeri bağları, ilan profilleri, içe aktarma oturumları. Sipariş satırları metnini korur, yalnız varyant bağı boşalır. |
| | Kategori Özellikleri | Özellik başlıkları ve değerleri, kategori gereksinimleri, özellik/değer eşlemeleri, eşleme şablonları |
| | Varsayılan Özellik Değerleri | Bağlantıların sabit özellik değerleri (Platform Varsayılanları; ör. Menşei) |
| | Kategori Listesi | Kategori ağacı ve eşlemeleri; ürünlerin kategori bağı boşalır |
| | Marka Listesi | Markalar ve marka eşlemeleri; ürünlerin marka bağı boşalır |
| Pazaryeri Kayıtları | Pazaryeri Referans Listeleri | İndirilen kategori, özellik ve marka listeleri |
| | Promosyon, Komisyon ve Reklam Dosyaları | Komisyon tarifeleri, promosyon dosyaları, reklam raporları |
| Sistem Kayıtları | İşlem Takibi | Bütün işler ve denemeleri (çalışan sıfırlama işi hariç), mutabakat, dış işlem kayıtları, **değişiklik olayları** (iç olaylar; eskiden Bildirimler'deydi, `PanelFactoryResetInventory.cs` › `Jobs`), **eşitleme imleçleri** (sonraki eşitleme baştan başlar), bağlantı beklemeleri (`PanelFactoryResetService.cs` › `CleanUpConnectionsAsync`) |
| | Loglar (**yalnız hesap sahibi**) | API istek kayıtları, **yapay zekâ kullanım kaydı**, ürün etkinlik logu (Ürün Hareketleri), fiyat/stok gönderim logu, gelen webhook kayıtları. **Denetim kaydı (`ops.audit_logs`) silinmez** (SEC-002, 6 Ara 2026; `docs/SAKLAMA-SURELERI.md`). Yöneticiye 403 `OWNER_REQUIRED`; bütün türleri içerdiği için Paneli Tamamen Sıfırla da yalnız sahibe açık. |
| | Bildirimler | Sorun kayıtları ve alarmlar, **bildirim merkezi** (`ops.panel_notifications`); iş bitince **bu tarayıcıdaki** zil geçmişi de silinir (`PanelFactoryResetInventory.cs` › `Notifications`) |
| | Raporlar ve Özet Tabloları | Pano özeti, günlük ciro, düşük stok, eşitleme durumu; sonra yeniden hesaplanır |
| | Eski Bağlantı Kayıtları ve İptal Edilmiş Anahtarlar | Silinmiş bağlantıların kalan ayar satırları ve satırın kendisi, iptal edilmiş anahtarlar (`PanelFactoryResetService.cs` › `CleanUpLegacyConnectionsAsync`). 12 Kas'tan beri bunları saatlik temizlik de kendiliğinden siler; kategori çoğunlukla boş gelir. |

**Nasıl çalışır** (`PanelFactoryResetService.cs` › `RunAsync`):

- Tek bir `PANEL_FACTORY_RESET` işi kuyruğa girer; önce hesabın bekleyen işlerini iptal eder, çalışanların bitmesini en çok 2
  dk bekler (bitmezse 30 sn sonra yeniden dener). Sürerken hesabın başka hiçbir işi başlamaz.
- Her bağlantının eşitleme kilitleri alınır; tablolar 20.000 satırlık partilerle, önce alt sonra üst tablolar silinir.
- Silinen kayıtların kullandığı ve başka hiçbir kaydın kullanmadığı dosyalar işaretlenir; saatlik temizlik siler.
- **Pazaryerine ve e-fatura sağlayıcısına hiçbir şey gönderilmez.**
- Sıfırlama **kendi izlerini kalan kayıt saymaz**: kendi işi ve denemesi, tek denetim satırı, çıkardığı olaylar ve yeniden
  kurulan boş pano özeti sayılan "kalan" kayıtlara girmez.
- Denetim kaydına iki satır yazılır: istekte `PANEL_RESET_REQUESTED` (kim, ne zaman, hangi türler), bitince
  `PANEL_FACTORY_RESET` / `PANEL_DATA_RESET` (türler, toplam ve tür başına silinen kayıt sayısı). Worker'ın kendi yeniden
  denemesi (meşgul bekleme, geçici hata) kaldığı yerden devam eder; **yarım kalan bir sıfırlama İşlem Takibi'nden Manuel
  Yeniden Dene ile çalıştırılamaz** (IND-004, 409 `JOB_RETRY_NEEDS_CONFIRMATION`): yenisi onay ve parolayla buradan
  başlatılır. Bağlantı Tam Sıfırlaması (`CONNECTION_FULL_RESET`) için de aynı kural geçerli. İlerleme sayfanın altındaki
  "Sıfırlama İlerlemesi" alanında.
- **Bütün veri türleri seçilirse** bu Paneli Tamamen Sıfırla'dır: bu oturum dışındaki **bütün oturumlar kapanır**, dosyaların
  tamamı silinir. Sayfa bunu onay kutusundan önce kalın uyarıyla söyler ("Bütün veri türleri seçili: bu, Paneli Tamamen Sıfırla
  demektir…") ve **PANELİ SIFIRLA** ister; sunucu bu durumda "Verileri sil" kelimesini reddeder
  (`PanelFactoryResetService.cs` › `RequestAsync`; `panel-factory-reset.ts` › `dataResetConfirmWord`).
- Listede olmayan bir tablo varsa sıfırlama durur (`PANEL_RESET_UNCLASSIFIED`); sistem tahmin yürütmez.

**b) Pazaryerleri (toplu Tam Sıfırlama).** Silinmemiş ve gizlenmemiş her pazaryeri bağlantısı listelenir; E-Faturam listede
yoktur (onun kayıtları faturalardır). Pasif bağlantının satırında "Bağlantı pasif." yazar. Seçilen bağlantının Tam
Sıfırlaması 2.7'deki listeyi siler (**eşleme şablonlarını ve Platform Varsayılanları'nı da**; kural 10.6); bağlantı ayarları korunur. Satırdaki sayı ürün bağlarını toplama katmaz. Bağlantının
Tam Sıfırlama sayıları ve ilerlemesi de yalnız Sahip ve Yönetici içindir (`RoleAuthorizationMiddleware.cs` › `ReadRoles`). Sayfadaki
bilgi kutusu "Yukarıdaki veri türleri bütün pazaryerleri için birlikte silinir. Yalnız bir pazaryerinin kayıtları için Pazaryerleri
bölümünü ya da Entegrasyonlar sayfasında bağlantının Verileri Sıfırla menüsünü kullanın." der.

- Önce pazaryerleri sıfırlanır, **sırayla**, her biri bitene kadar 2,5 sn'de bir izlenerek; **biri başarısız olursa** kalanlar
  ve kategori silme hiç başlamaz; sonra kategori silme başlar. Sayfadan çıkılırsa izleme durur, başlamış sunucu işi sürer
  (`marketplace-bulk-reset.ts` › `runMarketplaceResets`).
- (canlı: 12 Kas'ta 6 `CONNECTION_FULL_RESET` başarılı.)

**c) Paneli Tamamen Sıfırla** (sayfanın en altı, `PanelFactoryResetSection.tsx`):

- Onay kelimesi **PANELİ SIFIRLA**. Türkçe büyük harfe çevrilerek karşılaştırılır; baş/son ve çift boşluklar yok sayılır:
  "paneli sıfırla" kabul edilir, noktasız "PANELI SIFIRLA" reddedilir (`PanelFactoryResetService.cs` › `NormalizeConfirmation`).
- 19 kategorinin tamamını seçmekle aynı iştir (sunucu ikisini ayırmaz). **Silinenler** listesi kategori sayılarını gösterir.
- **Kalanlar** listesi: "Hesap, kullanıcılar ve bu oturum", "Entegrasyon bağlantıları ve giriş bilgileri", "Sistem ayarları", "Denetim kaydı (kim, ne zaman, ne yaptı)"
  (`PanelFactoryResetInventory.cs` › `KeptForPanel`).
- Uyarılar: **Geri alınamaz** notu sade metindir (yalnız uyarı simgesi, sarı bant yok; `DataResetSection.tsx` › `SettingsDataReset`; `PanelFactoryResetSection.tsx` › `PanelFactoryResetSection`; `settings-sade.css` › `ss-dr-note`); bu oturum açık kalır, diğer cihazlardaki oturumlar kapanır. **Açık bağlantılar sıfırlamadan sonra
  pazaryerinin izin verdiği tarih aralığındaki siparişleri yeniden çeker**; hiç veri gelmesin isteniyorsa önce bağlantılar
  kapatılmalı.

**d) İşleyiş ayarları veri değildir** (sahibin kuralı). Aşağıdakiler hiçbir sıfırlamada silinmez ve Kalanlar listesinde de
anılmaz (`PanelFactoryResetInventory.cs`):

| Ayar | Tablo |
|---|---|
| Stok kuralları | `inventory.connection_inventory_policies` |
| Depo tanımları ve depo eşleşmeleri | `inventory.inventory_locations`, `inventory.connection_location_mappings` |
| Kargo firması eşleşmeleri | `sales.cargo_provider_mappings` |
| Eşitleme kuralları (akışlar) | `integration.connection_sync_policies` |
| Yetenek ve webhook kaydı | bağlantı kayıtları |
| Fatura kuralları | `billing.invoice_policies` |
| Excel kolon profilleri | `catalog.import_column_profiles`, `catalog.import_column_mappings` |

İstisna: **silinmiş** bir bağlantının bu ayarları, bağlantıyla birlikte kalkar (Bağlantıyı Sil ve saatlik temizlik; 2.7). Açık
ve pasif bağlantıların ayarlarına dokunulmaz.

### 7.3 Yapay Zekâ ve Kargo Ayarları
_Son doğrulama: 9 Aralık 2026._

**Yapay Zekâ** (`AiSettingsSection.tsx`; `AiEndpoints.cs`):

- **Claude API Anahtarı**: hesabın kendi Anthropic anahtarı; şifreli saklanır, gösterilmez ("Kayıtlı" / **Değiştir**). Anahtar
  değişirse eski anahtarla yüklenen beceriler unutulur; **Beceriyi Yükle** ile yeniden yüklenmeli.
- **Varsayılan Model** (fiyat 1 milyon token başına girdi / çıktı): Claude Sonnet 5.5 (varsayılan) 2 $ / 10 $; Claude Opus 5.5
  4 $ / 20 $; Claude Haiku 5.5 0,10 $ / 0,50 $ (`ClaudeService.cs` › `ClaudePricing`). Her özellik bu tek modeli kullanır. (canlı:
  `claude-sonnet-5-5`.)
- **Bağlantıyı Sına**: kayıtlı anahtar ve modelle küçük bir istek gönderir.
- **Beceriler** (Claude'a yüklenen talimat paketi): şimdilik yalnız **Beden Tablosu** (3.7). **Beceriyi Yükle** / **Beceriyi
  Güncelle** (`.skill` ya da `.zip`, en çok 10 MB); **Panelle Gelen Sürümü Yükle** yalnız hiç yükleme yapılmadıysa. Panelle
  gelen kopya koddakinden eskiyse "Güncel Değil".
- Beden tablosu üretimini İşletme rolü de yapabilir; ayarları yalnız Sahip ve Yönetici görür.
- **Kullanım Kaydı** (son 50 çağrı): Tarih, Özellik (Bağlantı Sınaması, Beceri Yükleme, Beden Tablosu), Kişi, Konu, Token,
  Maliyet, Durum (Başarılı / Başarısız / İptal Edildi). **Maliyet tahminidir**: liste fiyatı × token; Anthropic'in ayrıca
  faturaladığı kod çalıştırma süresi dahil değildir. Başarısız çağrı da ücret yazar. "Loglar" kategorisiyle silinir. (canlı: 7
  çağrı; 12 Kas'ta 3 başarısız Beden Tablosu çağrısı toplam 0,2604 $.)

**Kargo Ayarları** (`ShippingLabelSection.tsx`):

- **Gönderici ve Yazdırma**: Gönderici Adı, Varsayılan Kargo Çıktısı (A4 / Sticker), Gönderici Adresi, A4 Sayfa Düzeni (1, 2
  ya da 4 etiket), **A4 Yazdırma Butonunu Göster** / **Sticker Yazdırma Butonunu Göster**.
- **Etiket Ölçüleri**: Sticker genişlik/yükseklik 40–300 mm; Bloklar Arası Boşluk 0–20 mm; **Müşteri İletişim Alanını Göster**.
- **Etiket Tasarımı**: sürükle-bırak tasarım alanı. Bloklar: Takip Barkodu, Teslimat Adresi, Paket / Sipariş Bilgileri, Paket
  Barkodu, Gönderici ve Kargo Bilgileri, Özel İçerik Bloğu. Blok ayarları: hizalama, başlık biçimi, satırda 1–3 alan, çerçeve,
  yazı boyutu, büyük harf, **Yazıyı Kutuya Sığdır**, barkod numarası, döndürme. Klavye: Tab ile blok seçilir, oklarla taşınır
  (Shift ile 5 kat). **Düzeni Toparla**; **Varsayılanı Yükle** (Sticker için Trendyol Express 100 × 100 mm'ye benzer).
  Taşma riskinde "Baskıda Sorun Çıkabilir". Kayıt düğmesi **Ayarları Kaydet** (hesaba yazılır).
- **Kenar durum**: **Şablon Kaydet** ile kaydedilen tasarım şablonları **hesaba** kaydedilir (hesap başına tek liste,
  `/settings/shipping-label-templates`); bütün cihazlarda görünür. Bu tarayıcıda eskiden kalmış bir şablon kopyası varsa hesabın
  listesi okunurken bir kez hesaba taşınır (`shipping-label-templates.ts` › `mergeShippingLabelTemplates`). Hesapta kargo ayarı yoksa tarayıcıda kalmış eski kopya bir kez sunucuya aktarılır; Sahip ya da Yönetici değilseniz
  bu aktarma **hiç denenmez**: sunucu reddedeceği için istek gönderilmez, tarayıcıdaki kopya ekranda kalır (`shipping-settings.ts` › `useShippingLabelSettings`).

### 7.4 Görünüm ve Bildirimler (zil)
_Son doğrulama: 9 Aralık 2026._

**Görünüm** (`AppearanceSection.tsx`):

- **Okunabilirlik ve Tema**: Font Tipi (Inter, Sistem Yazı Tipi, Segoe UI, Arial); Yazı Boyutu (Çok Küçük … Ekstra Büyük);
  Tema (Ravencia — Aydınlık, Ravencia — Grafit, kayıtlı temalar). Değişiklikler önce **önizleme**dir; **Görünüm Ayarlarını
  Kaydet** gerekir, kaydetmeden çıkılırsa eski görünüm döner.
- **Renk Paleti**: 20 renk değişkeni; düzenlenen palet o an seçili temanınkidir.
- **Kayıtlı Temalar**: ad (en çok 60 karakter) + **Renk Temasını Kaydet** — **anında** hesaba yazılır. Varsayılan tema silinemez.
- **Bildirimler**: Başarılı, Bekliyor, Başarısız örnekleri; bu örnekler geçmişe yazılmaz.
- Font, boyut, renkler ve kayıtlı temalar **hesap düzeyindedir**; açık/koyu tema seçimi **tarayıcı başınadır**.

**Üç ayrı bildirim türü vardır, karıştırılmamalı:**

1. **Zil (Bildirim geçmişi)** — görünen liste tarayıcıda tutulur (`notifications.ts` › `capNotificationHistory`); zilin gösterdiği her bildirimin, okundu ve temizlendi bilgisinin bir kopyası ayrıca sunucuya gider ve **7 gün** **İşlem Takibi › Bildirimler**'de durur (6.10); zilden Temizle yalnız zilden kaldırır:
   - Hesap ve kullanıcı başına ayrı; başka cihazda görünmez; her türde en çok **20** kayıt (kendi bildirimleriniz ve sunucudan gelen her bildirim türü ayrı sayılır); 5 dakika içinde tekrarlanan aynı bildirim
     tek kayıtta birleşir ("N×").
   - Yazılanlar: her hata; sonuç doğuran başarılar (gönderim, iade kararı, fatura, etiket, kargo, paket, stok, yayın, silme,
     oturum, eşitleme, aktarım). Form doğrulama, önizleme, kopyalama ve "kuyruğa alındı" gibi ilerleme mesajları yalnız ekranda
     görünür.
   - Panel: Tümü / Okunmamış / Hatalar; Bugün, Dün ve eski günler; **Tümünü Okundu Yap**, **Temizle**, her kayıtta **Okundu** ve
     **Ayrıntı**. Hedefe gitmek bildirimi okundu yapar (`NotificationPanel.tsx` › `NotificationPanel`).
   - **Sunucudan gelen dikkat bildirimleri** 5 dakikada bir okunur (`App.tsx` › `attentionNotices`). Veritabanına yazılmaz, her okumada
     durumdan hesaplanır (`AttentionNoticeService.cs` › `ListAsync`). İki türdür: (1) ürün onay kontrolünün süresi dolduğunda — **Ürüne Git** ya da **İşlem
     Takibine Git**; (2) Google Drive yedeği durduğunda (Google yetkisi geçersiz ya da gönderim art arda başarısız) —
     **Ayarlara Git**. Art arda başarısız okuma artık dikkat bildirimi değil, operasyonel sorundur (aşağıda). Neden ortadan kalkınca kendiliğinden kaybolur; temizlenen bildirim, sorun yeniden başlamadıkça çıkmaz.
2. **Operasyonel sorunlar** (sunucuda kayıtlı sorunlar; Açık / Kabul Edildi / Çözüldü): zilin kendi geçmişinden ayrıdır; zil her sorunu açıldığında bir kez haber verir
   (Görüldü işaretli sorun için hiç; `OperationalIssueAlerts.cs` › `OperationalIssueAlerts`), sorunun kendisi İşlem Takibi › Sorunlar'da ve
   ilgili ekranlarda durur (webhook paneli, fiyat-stok izleme, iş ayrıntısındaki hata nedenleri). 30 gün görülmeyen açık sorun çözüldü sayılır
   (sipariş aktarılamadı, Trendyol fiyat reddi ve eşitlemenin durumdan türettiği sorunlar hariç);
   çözülmüş sorun 30 gün sonra silinir (`OperationalIssueRetentionService.cs` › `ResolveStaleAsync`). (canlı, 12 Kas: 1311 açık, 9933 çözülmüş;
   başta `PRODUCT_WEBCOLOR_MAPPING_REQUIRED` 734, `ORDER_LINE_VARIANT_UNMATCHED` 550.) Açık sorun yalnız iki durumda
   kendiliğinden çözülür: **konusu yok** (anahtarındaki panel varyantı ya da pazaryeri bağlantısı silinmiş) ya da **koşul
   artık geçerli değil** (uyarıyı yazan kontrolün kendi şartı artık tutmuyor: "birden fazla karta düştü" uyarısının ürün
   bağlantısı kuruldu; doğrulamanın gözlem dönemi bitti). Her kural tek bir sorun koduna bağlıdır; kuralı olmayan koda
   dokunulmaz (kod çakışması, yanlış varyanta bağlı ilan, başarısız aktarım, varyantı duran PttAVM renk uyarısı bunlardan:
   onları bir sonraki aktarım kendisi çözer). Ürün/bağlantı silmede ve günlük bakımda (worker açılışından 15 dk sonra, sonra
   günde bir; `Worker:IssueRetention:ResolveOrphaned=false` kapatır; 500'lük partiler, kural başına geçişte en çok 10 parti)
   çalışır; kayıt silinmez, özetine "Otomatik kapatıldı (sistem, …): konu artık yok / koşul artık geçerli değil" eklenir,
   aynı anahtarla yeniden görülürse yeniden açılır (`OrphanedOperationalIssues.cs` › `OrphanedOperationalIssues`, tarama 23 Kas).
3. **Alarm** — sunucunun e-postayla (ya da Telegram/Slack ile) gönderdiği operatör uyarısı (7.1). Zil ile bağlantısı yoktur.

### 7.5 Kullanıcılar, roller, izinler
_Son doğrulama: 9 Aralık 2026._

- **Roller**: Sahip (`OWNER`), Yönetici (`ADMINISTRATOR`), İşletme (`OPERATIONS`), Muhasebe (`ACCOUNTING`), Salt Okunur
  (`READONLY`) (`RoleAuthorizationMiddleware.cs` › `Normalize`).
- **Kullanıcı yönetimi: Ayarlar › Kullanıcılar** (sahip kararı, 13 Kas 2026; **yalnız Sahip ve Yönetici**, okuma dahil;
  `SystemSettingsPage.tsx`, `UserManagementSection.tsx`; `RoleAuthorizationMiddleware.cs` › `ReadRoles`). Listede ad, e-posta, rol, iki adımlı doğrulama, son giriş
  ve durum görünür. İşlemler: **ekleme** (yeni hesap tek seferlik parola alır, ilk girişte değiştirilir; var olan hesap
  **davet edilir**, aşağıda; e-posta gönderilmez), rol değiştirme, parola sıfırlama (yeni tek kullanımlık parola, oturumlar kapanır),
  iki adımlı doğrulamayı sıfırlama, Pasife Al / Etkinleştir ve oturumları kapatma. Her değişiklik çağıranın parolasını (ve
  doğrulama açıksa kodunu) yeniden ister ve denetim loguna yazılır. Korumalar: kimse kendi hesabını burada değiştirmez, Yönetici
  Sahip'e dokunamaz ya da Sahip yapamaz, son etkin Sahip'in rolü düşürülemez ya da pasife alınamaz
  (`UserManagementEndpoints.cs`). Sahip hesabı ilk kurulumda zorunlu parola değişikliğiyle oluşturulur
  (`BootstrapService.cs` › `ForcePasswordChange`).
- **Davet** (sahip kararı, 16 Kas 2026; `iam.tenant_invitations`; `WorkspaceInvitationEndpoints.cs`,
  `UserManagementEndpoints.cs`, `WorkspaceInvitationsPrompt.tsx`): var olan bir hesabın e-postası eklenince üyelik açılmaz,
  **14 gün** geçerli bir davet yazılır. Kabul edilene kadar davet hiçbir yetki vermez. Davet edilen kişi kendi çalışma alanına
  girdiğinde daveti görür: **Kabul Et** üyeliği ekler (çalışma alanı girişte seçilir), **Reddet** daveti kapatır. Kabulde
  davet edenin yetkisi yeniden denetlenir: hesabı ve üyeliği etkin olmalı, rolü daveti verebilmeli (Sahip daveti yalnız
  Sahip'ten, diğerleri Sahip ya da Yönetici'den). Davet eden pasife alınınca davetleri geri çekilir; rolü düşürülünce artık
  veremeyeceği davetleri geri çekilir. Liste bekleyen davetleri gösterir; **Geri Çek** siler (Sahip davetini yalnız
  Sahip). Reddedilen davetten sonra **7 gün** aynı çalışma alanı aynı hesabı yeniden davet edemez; davet eden bunu "yanıt
  bekleyen bir davet var" diye görür, reddedildiğini öğrenmez. Süresi dolmuş davet yeniden eklemeyle aynı satırda yenilenir.
  Yeni hesap ile davet yanıtı aynı biçimdedir; yalnız yeni hesabın yanıtında tek seferlik parola vardır.

| İşlem | İzinli roller | Kaynak |
|---|---|---|
| Her okuma | Bütün roller (aşağıdaki satırlardaki okumalar hariç) | `RoleAuthorizationMiddleware.cs` › `ReadRoles` |
| Fatura PDF ve belgelerini açma | Sahip, Yönetici, İşletme, Muhasebe | `RoleAuthorizationMiddleware.cs` › `ReadRoles` |
| Etiket ve gönderi belgeleri, içe aktarma hata dosyası | Sahip, Yönetici, İşletme | `RoleAuthorizationMiddleware.cs` › `ReadRoles` |
| Pazaryerini canlı sorgulayan okumalar | Salt Okunur hariç hepsi | `RoleAuthorizationMiddleware.cs` › `IsLiveMarketplaceRead` |
| Alarm Bildirimleri, Yapay Zekâ, Kullanıcılar, Paneli Tamamen Sıfırla (okuma dahil) | Sahip, Yönetici | `RoleAuthorizationMiddleware.cs` › `ReadRoles` |
| Bildirim merkezi (okuma, okundu, zilden kaldırma) | Çalışan roller yazar; Salt Okunur okur. Tarayıcı yalnız kendi kişisel bildirimini yazar; herkese görünen (paylaşılan) ve `attention:` dikkat bildirimlerini yalnız sunucu yazar (`/jobs/attention` okunurken); bağlantı yalnız `/` ile başlayan panel içi yol olabilir (güvenlik taraması, 13 Kas). **Paylaşılan bildirimi her kişi kendisi için okur ve zilden kaldırır** (8 Ara 2026): kişinin işareti `ops.panel_notification_user_states` tablosunda kişi başına tutulur, listeler, okunmamış sayacı ve zil o kişinin kendi işaretini okur; panelde "herkes için" işaretleme yoktur. Bildirimi yeniden yeni yapan yazıcılar (büyüyen dikkat salvosu, yeni yeniden etkinleştirme, büyüyen sorun özeti) herkesin okundu işaretini de siler. İşaret yalnız bu çalışma alanının var olan paylaşılan bildirimine yazılır; kaldırılmış, başka çalışma alanına ait ya da kişisel bildirime işaret yazılmaz | `RoleAuthorizationMiddleware.cs` › `RequiredRoles`; `NotificationEndpoints.cs`; `PanelNotificationService.cs` › `PanelNotificationService` |
| Ürün silme (tek, toplu ve düzenleyicide varyant silme) | **Sahip ve Yönetici** her kartı siler. **İşletme yalnız düz taslağı** siler: pazaryeri ürün ya da varyant bağı, kanal teklifi, stok hareketi ve sipariş satırı olmayan taslak. Bir pazaryerinden eksik alanla içe aktarılmış kart taslak sayılsa da bağları ve satışı olduğundan İşletme silemez (`403 PRODUCT_DELETE_NOT_DRAFT` / `PRODUCT_DELETE_DRAFT_IN_USE`). Karar, kartların kilidi altında yeniden verilir (aynı anda satışa açılan kart silinmez); toplu silmede kimlikler ya hep ya hiç. Her silinen kart `PRODUCT_DELETED`, kayıtla silinen her varyant `VARIANT_DELETED` denetim satırı bırakır (8 Ara 2026) | `ProductDeleteService.cs` › `NotDraftDeleteCode` |
| Maliyet, kâr, sermaye ve kâr oranı görme | Sahip, Yönetici, İşletme, Muhasebe (ürün çalışma kitabını indirebilen roller). **Salt Okunur bunların hiçbirini görmez** (8 Ara 2026): ürün maliyeti, ürün hareketlerindeki maliyet değişimi, tarife ve promosyon kâr rozetleri/süzgeçleri, sipariş kârlılığı, Stok'taki sermaye ve kâr ile eksik maliyet sayısı; Genel Bakış'ta kâr, marj, ürün maliyeti ve net KDV satırları, kâr köprüsü ve Kârlılık kartı yoktur, Raporlar'da Kârlılık yerine Platformlar ve Sipariş Kârlılığı sekmesi yoktur; **En Çok Sermaye** ona hiç gönderilmez. Satışlar, adetler, pazaryeri kesintileri ve stok adetleri görünür; süzgeç ve sıralamalar ona uygulanmaz. Yalnız yanıt değişir, depodaki veri aynıdır | `CostProfitVisibility.cs` › `CostProfitVisibility`; `RoleAuthorizationMiddleware.cs` › `CanSeeCostAndProfit` |
| Alıcı kişisel verisini görme | Sahip, Yönetici, İşletme, Muhasebe. **Salt Okunur** alıcı adını baş harfe indirgenmiş, adres, telefon, e-posta ve vergi/kimlik numarasını maskeli görür (yer adları kalır); iade satır notları ve soru yazarları da maskelenir; sipariş, iade ve fatura listelerinde alıcı adı, telefon ya da e-postayla **arama yapamaz** (sipariş no, talep no, SKU, barkod, başlık ve neden aramaları aynı kalır) (SEC-009) | `PersonalDataVisibility.cs` › `PersonalDataVisibility`; `RoleAuthorizationMiddleware.cs` › `CanSeePersonalData` |
| Google Drive Yedeği: hedefi değiştiren her şey (kaydetme, Google ile Bağlan, Bağlantıyı Kes) | Yalnız Sahip; okuma, Bağlantıyı Test Et ve Şimdi Gönder Sahip ve Yönetici. age anahtarı ya da Google hesabı değişince Sahip'e Alarm Bildirimleri e-postası ve paylaşılan bildirim gider (13 Kas) | `RoleAuthorizationMiddleware.cs` › `RequiredRoles`; `OffsiteBackupChangeAlert.cs` |
| Sipariş işleri (işleme alma, paket vb.) | Sahip, Yönetici, İşletme | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| "Etiket yazdırıldı" kaydı | Sahip, Yönetici, İşletme, Muhasebe | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Ürün, katalog, stok, eşleştirme, iade ve soru işleri | Sahip, Yönetici, İşletme | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Toplu Değer Ata | Sahip, Yönetici | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Hızlı Güncelle seçiminin kaydı (`/settings/platform-update`) | Sahip, Yönetici, İşletme | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Fatura kesme, iptal, pazaryerine iletme, link kaldırma | Sahip, Yönetici (sahip kararı, 6 Kas) | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Fatura önizlemesini onaylama, elle yüklenen faturanın linkini gönderme | Sahip, Yönetici | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Diğer fatura işleri | Sahip, Yönetici, İşletme, Muhasebe | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Bağlantı oluşturma, kimlik değiştirme, test siparişi, veri sıfırlama ve Tam Sıfırlama, webhook kaydı, dış yazma anahtarları | Sahip, Yönetici. Tam Sıfırlama, Bağlantıyı Sil ve Paneli Tamamen Sıfırla / Veritabanı Temizliği ayrıca **parolayı (doğrulama açıksa kodu da) yeniden ister**; bir doğrulama aynı oturumun 5 dakika içindeki sıfırlamalarını kapsar (Ayarlar › Veri birden çok pazaryerini sırayla sıfırlar) (13 Kas; `AuthEndpoints.ReauthenticateForResetAsync`) | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| E-Faturam test ortamı yetki kontrolü (`stage-capability-probe-jobs`) | Sahip, Yönetici (13 Kas) | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Diğer bağlantı değişiklikleri | İşletme de | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |
| Eşlenmeyen her yazma (ayarlar ve İşlem Takibi'nde yeniden dene/iptal dahil) | Sahip, Yönetici | `RoleAuthorizationMiddleware.cs` › `RequiredRoles` |

---

## 8. Terimler Sözlüğü
_Son doğrulama: 9 Aralık 2026 (Raporlar ve para satırlarının formülleri 5.3'te doğrulanmıştır)._

Ekranda geçen ad kalın yazılıdır. "Kaçınılacak" sütunu, aynı şey için gevşek ya da yanlış kullanılan adları verir. Birden
çok ekran adı olan terimlerde hepsi yazılmıştır; 12 Kas'taki ad birleştirmelerinden sonra çoğu terimin tek adı vardır.

**Panel, bağlantı, eşitleme**

| Terim | Anlamı | Kaçınılacak |
|---|---|---|
| **Bağlantı** | Bir platform + ortam + mağaza kaydı | "entegrasyon" (sayfanın adı), "hesap", tek başına "mağaza" |
| Pazaryeri | Trendyol, Hepsiburada, N11, Pazarama, PttAVM, Shopify | E-Faturam'a "pazaryeri" demek (o fatura sağlayıcısı) |
| **Canlı / Test Ortamı** | Gerçek mağaza / pazaryerinin deneme ortamı (Trendyol Stage, Hepsiburada SIT) | "prod", "sandbox" |
| **Bağlı ve Aktif** / **Bağlı, Aktifleştirilmedi** / **Pasif** / **Test Edilmedi** | Okur ve yazar / okur ama yazmaz / kapatılmış, hiçbir şey yapmaz / hiç test edilmemiş ya da kimliği değişmiş, okumaz | "Devre Dışı" demek (eski ad kalktı) |
| **Bağlantıyı Test Et** | Yazmayan okuma denemesi (menü, kart ve sekmede aynı ad) | "Bağlantıyı Kontrol Et", "Test Et" |
| **Verileri Çek** | Elle ilk çekim planı: referans listeleri + sipariş geçmişi + iadeler (ürün yok) | "ürünleri çek", "senkronize et" |
| **Akış** | Bir okuma işini ne sıklıkla üreteceğini söyleyen bağlantı ayarı (Veri Eşitleme sekmesi) | "iş" (akış iş üretir), "cron" |
| **Kontrol Sıklığı** | Akışın temel aralığı | "çalışma aralığı", "senkron süresi" |
| **Tekrar Payı** | Okuma penceresinin geriye taşması (kaçan kayıt güvenliği) | "örtüşme", "tolerans" |
| **Seyrekleşme** / **Seyrek Sıklık** | Sessizken aralığın büyümesi ve üst sınırı | "uyku modu", "durdurma" |
| İmleç | Bir okumanın kaldığı yer | "cursor" (ekranda "İmleç Durumu") |
| **Kontrol** (akış ve iş adı) | Bir pencereyi baştan okuyup panelle karşılaştırma. Akış adı "Güncel Sipariş Kontrolü" / "Geniş Sipariş Kontrolü" (Orta kademe 3 Ara 2026'da kalktı), ürettiği işin adı "Sipariş Kontrolü" (eski "Uzlaştırma" ve "Mutabakat" adları kalktı). | Hakedişle karıştırmak |
| **Bekleyen Stok ve Fiyat Gönderimi** | 15 dakikada bir, gönderilemeyen ya da sonucu belirsiz kalan stok ve fiyatı yeniden gönderen akış; pazaryerinden okumaz, ilk kez gidecek fiyatı göndermez (eski Kısa / Orta / Günlük Stok Uzlaştırması) | "Stok Uzlaştırması" (eski ad) |
| **Stok ve Fiyat Kontrolü (gece turu)** (ve **Turu**) | Bağlantının bütün tekliflerinin stoğunu geçerli fiyatla, imlere bakmadan gönderen çalışma (elle ya da gece); her turu bir iş | Bekleyen Stok ve Fiyat Gönderimi ile karıştırmak |
| **Sipariş Geçmişi Taraması** | Kaçan siparişleri arayan okuma | "recovery" |
| Webhook (anlık bildirim) | Pazaryerinin panele anında attığı bildirim; doğruluk kaynağı yine okumadır | "anlık senkron"; zildeki bildirimle karıştırmak |
| **Yazma Durumu** | Entegrasyonlar › bağlantı › Pazaryerine Yazma altındaki salt okunur kart: dokuz yazmanın her biri **Açık** / **Gönderim Anında Kontrol Edilir** / **Kapalı** ve tutan anahtarlar (2.5) | karar veren anahtar sanmak |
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
| İşleyiş ayarı | Stok kuralları, depo ve depo eşleşmeleri, kargo eşleşmeleri, eşitleme kuralları, fatura kuralları, Excel kolon profilleri; hiçbir sıfırlamada silinmez | "veri" demek; Kalanlar listesinde aramak |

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
| **Maliyeti Olan Ciro** | Maliyeti girili satırların satış tutarı, iadeler düşülmeden | "net ciro" |
| **Ürün Maliyeti** | Maliyet × müşteride kalan adet; maliyet KDV dahil varsayılır | "alış fiyatı toplamı" |
| **Masraflar Sonrası** | Toplam Ciro − iade − komisyon − kargo − kesintiler | "Brüt Kâr", "hakediş" |
| **Net Kâr** / **Tahmini Net Kâr** / **Tahmini Zarar** | Masraflar Sonrası − Net KDV − Ürün Maliyeti − Reklam ve Diğer Kesintiler | "kesin kâr" |
| Brüt Kâr | Ekranda karşılığı yok (kart kaldırıldı) | Raporlardan "Brüt Kâr" okumak |
| **Kâr Marjı** (Raporlar Genel Bakış) = **Net Kâr / Satış Fiyatı Oranı** | Net Kâr ÷ Toplam Ciro | Sipariş Kârlılığı'ndaki **Sipariş Kâr Marjı** ile aynı sanmak |
| **Maliyete Göre Kâr** = **Net Kâr / Ürün Maliyeti Oranı**; tarifede **Kâr Oranı** | Kâr ÷ ürün maliyeti | "marj" |
| **Toplam Sipariş** (ana sayfa) / **Sipariş** (Raporlar) | Ana sayfa yalnız tutarı > 0 ve ana para birimindeki; Raporlar hepsini sayar | ikisini aynı sanmak |
| **Ortalama Sepet** | Ciro ÷ tutarı olan sipariş, iadeler dahil | "net sepet" |
| **Yaklaşan** (Faturalar kartı) / **Süresi Yaklaşanlar** | Teslimden 4 gün geçmiş, faturası kesilmemiş | "5 gün", "vadesi geçmiş" |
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
| **Alarm Bildirimleri** | Sunucu alarmlarının Gmail ile gönderimi | "Bildirimler" (o zil ya da Görünüm önizlemesi) |
| **Uygulama Şifresi** | Google'ın 16 harflik uygulama şifresi | "Gmail şifresi" |
| **Claude API Anahtarı** / **Varsayılan Model** / Beceri | Hesabın Anthropic anahtarı / bütün yapay zekâ özelliklerinin tek modeli / Claude'a yüklenen talimat paketi | "yapay zekâ şifresi", "eklenti" |
| **Sistem Ayarları** | `/settings` sayfası (üst yol etiketi "Ayarlar") | menüde "Ayarlar" demek |
| **Hızlı Arama** | Ctrl+K ile açılan sayfa listesi | "arama" (kayıt aramaz) |
| Sahip / Yönetici | `OWNER` / `ADMINISTRATOR`; ayarlar, sıfırlama, fatura kesme yetkisi | tek başına "admin" |
| Validate / Deploy / Canlı | GitHub doğrulama iş akışı / sunucuya kurulum / api, worker ve caddy aynı sha'da | "main'e itildi" = canlı sanmak |
| Geri yükleme tatbikatı / şema göçü provası | Aylık yedekten açma denemesi / deploy'da göçün yedek kopyada denenmesi | ikisini karıştırmak |
| CrowdSec simülasyon modu | Uyarı kaydeder, engellemez | "CrowdSec koruyor" |

---

## 9. Bilinen Tutarsızlıklar

12 Kasım 2026'da beş düzeltme turu (siparişler/iadeler/faturalar/stok, entegrasyonlar, raporlar, sistem/ayarlar, katalog)
`origin/main`'e girdi ve canlıya çıktı. Önceki sürümdeki 67 maddenin 53'ü kodda giderildi; 14 sahip sorusunun
tamamı **13 Kasım 2026'da sahip tarafından yanıtlandı** ve kararlar ilgili bölümlere ile 10. bölüme yazıldı. Yalnız bir madde
(Ürün Hareketleri özeti) belirsiz kaldı. "Doğrulanmadı" yazanlar koddan çıkarılmıştır, canlıda denenmemiştir.

### 9.1 Sahip Kararı Bekleyenler
_Son doğrulama: 9 Aralık 2026._

Sahibin 13 Kasım 2026'da yanıtladığı 14 sorunun 13'ü kapandı (kararlar ilgili bölümlerde ve 10. bölümün 8. kuralında);
mevcut davranış sürer.

1. **Ürün Hareketleri'ndeki beş türlük özet çubuğu (Stok, Fiyat, Durum, İade, Ürün Bilgisi) uygun mu?** Sahip yanıtı belirsiz;
   çubuk şimdiki hâliyle durur (3.14; `product-activity.ts` › `activityKinds`).

### 9.2 Açık Teknik Notlar
_Son doğrulama: 9 Aralık 2026._

Karar değil, bilinen kalan işler ya da doğrulanamayanlar.

1. **Sunucu dışı yedek kopyası sunucuda kurulu değil**: birimler depoda hazır, `deploy/secrets` altına açık anahtar ve uzak hedef
   konunca deploy kurar; sahibin yapılandırma adımı bekliyor (6.8; `docs/CI-CD-DEPLOY.md` "Sunucu dışı yedek").
2. **Etiket tasarım şablonları hesaba kaydedilir** (7.3); yalnız bu tarayıcıda eskiden kalmış kopya varsa bir kez taşınır. Hesapta kargo ayarı yokken Sahip/Yönetici olmayan
   kullanıcının tarayıcısındaki eski kopyanın sunucuya aktarımı hiç denenmez (7.3; `shipping-settings.ts` › `useShippingLabelSettings`;
   `ShippingLabelSection.tsx`).
3. **İki adımlı doğrulama zorunluluğunun canlı değeri okunamadı**; Sahibin TOTP'si kurulmamışken yazma işleri çalıştığına göre
   kapalı olduğu çıkarılıyor (7.1).
4. **N11 iade sayfalaması**: kod 6 Aralık 2026'dan beri iç içe `pagingData` biçimini de okur ve sayfa sayısı yoksa dolu 20'lik sayfayı
   izler; canlıda hangi biçimin geldiği doğrulanmadı (`N11Returns.cs` › `N11ReturnMapper`; `.claude/skills/marketplace-docs/n11.md` › "Windows and paging").
5. **Bağlantıyı Sil sonrası kalan finans kayıtlarının raporlara etkisi** doğrulanmadı (2.7; `ConnectionLeftovers.cs` › `ConnectionLeftovers`).

---

## 10. Sahip Kuralları
_Son doğrulama: 9 Aralık 2026 (kodla denetlenebilen sayılar, adlar ve atıflar; sahibin kararlarının kendisi koddan çıkarılamaz, kayıt olarak durur)._

Sahibin verdiği ve sistemin uyduğu kararlar. Bir değişiklik bunlardan birine dokunuyorsa önce sahibe sorulur.

1. **Fatura asla kendiliğinden kesilmez.** Kesim yalnız Sahip ya da Yönetici önizlemede **Onayla ve Faturayı Kes** dediğinde
   olur; fatura politikası `AutoSubmit=false` yazılır, Fatura Süresi Taraması fatura kesmez. Tür seçimi (e-Arşiv / e-Fatura)
   otomatiktir ama mükellef sorgusu başarısızsa fatura durur; son kontrolde sipariş değiştiyse yeniden onay istenir. Kendiliğinden
   olan yalnız kesilmiş faturanın **linkinin** iletimi ve yeniden denenmesidir (4.4; `InvoiceJobCommands.cs` › `RetryDeliveryAction`).
2. **Otomatik fiyat/stok yazması açık** (sahip, 30 Kas 2026, bütün bağlantılarda; 1 Kas – 30 Kas arası kapalıydı). Elle
   gönderim (Yayınla, Hızlı Güncelle, Platformlarda/Platformlara Güncelle) de çalışır. Kendiliğinden çalışan akışlar (Bekleyen Stok ve
   Fiyat Gönderimi, gece Stok ve Fiyat Kontrolü (gece turu)) ilk kez gidecek fiyatı göndermez (PttAVM hariç: stoğu fiyatsız almaz) (2.5;
   `FullStockReconcileContracts.cs` › `FirstPriceHeld`; `PriceStockService.cs` › `NotifyFirstPricesHeldAsync`).
3. **İşleyiş ayarları veri değildir.** Stok kuralları, kargo eşleşmeleri, eşitleme kuralları, depo tanımları ve eşleşmeleri,
   fatura kuralları ve Excel kolon profilleri **hiçbir sıfırlamada silinmez** ve Paneli Tamamen Sıfırla'nın Kalanlar listesinde
   de **anılmaz**. Yalnız silinmiş bir bağlantının ayarları bağlantıyla birlikte kalkar (7.2 d; `PanelFactoryResetInventory.cs`).
4. **Marka listesi çekimi tam listedir, ad araması yoktur.** Marka listesi Trendyol ve Pazarama'dan bütün olarak indirilir;
   hiçbir pazaryerinde ada göre marka aranmaz (sayfadaki arama indirilmiş listede çalışır). Eşleştirmeler › Marka Eşleme'de otomatik seçim ve öneri yoktur; elle eşlemeyi
   kullanıcı yapar (3.10; `brand-reference.tsx` › `brandReferencePath`). Ürün çekimi, klasik içe aktarma ve Excel için kural 5 geçerlidir.
5. **12 Kasım kararı — ürün çekiminde marka, kategori ve özellik gibi kendiliğinden kurulur**: önce bağlantıdaki eşleme,
   yoksa panelde aynı adlı marka, o da yoksa yeni panel markası; eşleme de yazılır (3.11; `ImportedBrandRule.cs` › `ImportedBrandRule`).
   Değişiklik 12 Kas 19:10Z'de canlıya çıktı. Aynı kural artık üç yolda tek kodla işler (`PanelBrandByName.cs`):
   Platformdan Ürün Çek, klasik içe aktarma ve Excel'in **Marka** sütunu markayı **ada göre** bulur ya da açar; bir ad
   her yolda aynı markaya iner, kapalı marka yeniden açılmaz (3.9, 3.11, 3.12).
6. **Bağlantının Tam Sıfırlaması eşleme şablonlarını ve varsayılan özellik değerlerini (Platform Varsayılanları) de siler**
   (12 Kas 2026; `OperationalDataMaintenanceService.FullReset.cs` › `DeleteFullResetRecordsAsync`). Pencere metni de bunu söyler.
7. **Yeni promosyon ya da komisyon dosyası eskisini değiştirir.** Plus, Avantajlı Ürün Etiketi ve Flash dosyalarında önceki
   dosya koşulsuz silinir; Ürün Komisyon Tarifesi'nde günleri çakışan ve süresi geçmiş dosyalar silinir, yürürlükteki başka
   haftanın tarifesi bitene kadar kalır (5.4).
8. **13 Kasım 2026 kararları** (sahibin 14 soruya yanıtı):
   - **İade Edildi / İadede / Ödeme Bekleniyor / Doğrulanmadı sekmeleri gelmeyecek**; bu siparişler ve sayıları Tümü'dedir
     (4.2; `order-status-tabs.ts` › `orderStatusTabs`).
   - **Pasife Al** Trendyol ve Shopify webhook'unu pazaryerinde kapatır, **Aktifleştir** yeniden açar ve aradaki siparişleri okur;
     Hepsiburada webhook'u elle kalır (2.6; `InstantNotificationService.cs` › `PauseForInactiveConnectionAsync`, `ResumeAfterActivationAsync`).
   - **Net Kâr**: maliyet kapsamı ≥ %95 ise gösterilir, eksik maliyet satış payına göre tahmin edilir ve "Tahmini" yazar; altında
     "Maliyet Eksik" (5.3.2; `ReportProfitRate.cs` › `MinimumCoverage`).
   - **Toplam Sipariş** (ana sayfa) değişmedi; Raporlar'daki Sipariş'ten ayrı kalır (5.2.5; `DashboardPage.tsx` › `periodFigures`).
   - **`CommissionTariffLookup` silindi**: siparişin komisyonu kendi kaydında (5.4).
   - **Kuyruk ve Kota** ekranı ve **Bildirimler** merkezi İşlem Takibi'ndedir; bildirimler 7 gün saklanır (6.10).
   - **Kullanıcı yönetimi** Sistem Ayarları › Kullanıcılar'dadır, yalnız Sahip ve Yönetici (7.5).
   - **CrowdSec**: panel beyaz listesi isteğin şekline göre kuruldu (12 Kas 23:54Z, simülasyon); sahibin IP'si dinamik olduğu için
     IP izin listesi yok; `--enforce` 2–3 sessiz günden sonra, sahibin adımıyla (6.8; `deploy/crowdsec`,
     `docs/CI-CD-DEPLOY.md`).
   - **Pazaryerinden aktarılan eksik alanlı ürün normal (taslak değil) kaydedilir**; klasik içe aktarmaya Garanti/Teslimat
     sütunları eklendi; **Toplu Satışa Aç eksikleri atlar ve bildirir** (3.2).
   - Kategori Eşleme'ye **"Yapıyı Pazaryerinden Çek" eklenmeyecek**; yapı ürün çekiminde gelir (6.4).
   - Yedek setlerinin silinmesi: sahip eskileri kendisi silmiş olabilir; konu kapandı (6.8).
   - **Fabrika sıfırlaması kendi izlerini saymaz** ve kiracısız giriş loglarını siler (7.2);
     Ayarlar › Veri'de "Geri alınamaz" notu sade metindir (7.2); Eşleştirmeler'de Panel ve Platform seçicileri
     aynı hizadadır (3.10).
9. Diğer yürürlükteki kararlar (ilgili bölümde ayrıntılı):
   - Rezervasyon tutulmaz; sipariş okununca stok düşer, eksik adet yalnız bilgi amaçlıdır (30 Eki; 4.5).
   - İade faturası panelde kesilmez; kısmi iade faturayı yerinde bırakır, tam iade düzeltme bekletir (6 Kas; 4.4).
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
   - Var olan hesap çalışma alanına eklenmez, davet edilir; kabul edene kadar yetki almaz (16 Kas; 7.5).
   - Hepsiburada'da `11111111111` tek başına bireysel değildir; belirsiz alıcı türünde fatura durur (16 Kas; 4.2).
   - **Model = marka + model kodu**; ad, açıklama, KDV, desi, teslimat, garanti, marka ve kategori modelindir, her renk
     modelden alır. Yeni model ilk getirilen karttan değer alır; çekim var olan modeli değiştirmez, yalnız KDV farkı uyarı
     açar; otomatik yollar bu alanları yazmaz (17 Kas; 3.1).
   - Fatura linki: Trendyol, Hepsiburada ve Shopify'a E-Faturam'ın kalıcı linki, N11, Pazarama ve PttAVM'ye panel linki; E-Faturam
     linki yoksa iletim durur, panel linkine geçilmez (17 Kas; 4.4).
