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
- [1. Sayfa Haritası ve Panelin Kabuğu](kilavuz/01-sayfa-haritasi.md)
  - [1.1 Menü ve sayfalar](kilavuz/01-sayfa-haritasi.md#11-menü-ve-sayfalar)
  - [1.2 Menü rozetleri](kilavuz/01-sayfa-haritasi.md#12-menü-rozetleri)
  - [1.3 Üst çubuk, arama, tema](kilavuz/01-sayfa-haritasi.md#13-üst-çubuk-arama-tema)
  - [1.4 Oturum ve giriş](kilavuz/01-sayfa-haritasi.md#14-oturum-ve-giriş)
  - [1.5 Pencereler](kilavuz/01-sayfa-haritasi.md#15-pencereler)
- [2. Pazaryeri Bağlantıları ve Veri Eşitleme](kilavuz/02-baglantilar-ve-veri-esitleme.md)
  - [2.1 Bağlantı kurma](kilavuz/02-baglantilar-ve-veri-esitleme.md#21-bağlantı-kurma)
  - [2.2 Entegrasyonlar sayfası](kilavuz/02-baglantilar-ve-veri-esitleme.md#22-entegrasyonlar-sayfası)
  - [2.3 Akışların sıklığı](kilavuz/02-baglantilar-ve-veri-esitleme.md#23-akışların-sıklığı)
  - [2.4 Pazaryerleri tek tek: neler çekilir](kilavuz/02-baglantilar-ve-veri-esitleme.md#24-pazaryerleri-tek-tek-neler-çekilir)
  - [2.5 Pazaryerine yazma: kapılar](kilavuz/02-baglantilar-ve-veri-esitleme.md#25-pazaryerine-yazma-kapılar)
  - [2.6 Webhook (anlık bildirim)](kilavuz/02-baglantilar-ve-veri-esitleme.md#26-webhook-anlık-bildirim)
  - [2.7 Verileri Sıfırla, Tam Sıfırlama ve Bağlantıyı Sil](kilavuz/02-baglantilar-ve-veri-esitleme.md#27-verileri-sıfırla-tam-sıfırlama-ve-bağlantıyı-sil)
  - [2.8 Trendyol yurt dışı vitrinleri (cross-border)](kilavuz/02-baglantilar-ve-veri-esitleme.md#28-trendyol-yurt-dışı-vitrinleri-cross-border)
  - [2.9 Platform farkları tablosu](kilavuz/02-baglantilar-ve-veri-esitleme.md#29-platform-farkları-tablosu)
  - [2.10 Platform profili ve pazaryeri kodları](kilavuz/02-baglantilar-ve-veri-esitleme.md#210-platform-profili-ve-pazaryeri-kodları)
  - [2.11 Teklif yazma modeli (gölge ve ayna)](kilavuz/02-baglantilar-ve-veri-esitleme.md#211-teklif-yazma-modeli-gölge-ve-ayna)
  - [2.12 Kiracı filtresi gölgesi](kilavuz/02-baglantilar-ve-veri-esitleme.md#212-kiracı-filtresi-gölgesi)
  - [2.13 Ortak referans deposu (ARC-010, faz 1)](kilavuz/02-baglantilar-ve-veri-esitleme.md#213-ortak-referans-deposu-arc-010-faz-1)
- [3. Katalog ve Ürünler](kilavuz/03-katalog-ve-urunler.md)
  - [3.1 Model, renk kartı, varyant](kilavuz/03-katalog-ve-urunler.md#31-model-renk-kartı-varyant)
  - [3.2 Zorunlu alanlar, Taslak ve kaydetme](kilavuz/03-katalog-ve-urunler.md#32-zorunlu-alanlar-taslak-ve-kaydetme)
  - [3.3 Stok kodu, barkod, model kodu](kilavuz/03-katalog-ve-urunler.md#33-stok-kodu-barkod-model-kodu)
  - [3.4 Ürünler listesi](kilavuz/03-katalog-ve-urunler.md#34-ürünler-listesi)
  - [3.5 Ürün düzenleyici](kilavuz/03-katalog-ve-urunler.md#35-ürün-düzenleyici)
  - [3.6 Görseller](kilavuz/03-katalog-ve-urunler.md#36-görseller)
  - [3.7 Beden Tablosu Oluştur (yapay zekâ)](kilavuz/03-katalog-ve-urunler.md#37-beden-tablosu-oluştur-yapay-zekâ)
  - [3.8 Toplu Değer Ata](kilavuz/03-katalog-ve-urunler.md#38-toplu-değer-ata)
  - [3.9 Kategoriler, özellikler, markalar, seçenekler (panel tarafı)](kilavuz/03-katalog-ve-urunler.md#39-kategoriler-özellikler-markalar-seçenekler-panel-tarafı)
  - [3.10 Eşleştirmeler sayfası](kilavuz/03-katalog-ve-urunler.md#310-eşleştirmeler-sayfası)
  - [3.11 Platformdan Ürün Çek](kilavuz/03-katalog-ve-urunler.md#311-platformdan-ürün-çek)
  - [3.12 Excel ile içe / dışa aktarma](kilavuz/03-katalog-ve-urunler.md#312-excel-ile-içe--dışa-aktarma)
  - [3.13 Yayınlama ve güncelleme](kilavuz/03-katalog-ve-urunler.md#313-yayınlama-ve-güncelleme)
  - [3.14 Ürün Hareketleri (ürün etkinlik logu)](kilavuz/03-katalog-ve-urunler.md#314-ürün-hareketleri-ürün-etkinlik-logu)
- [4. Siparişler, İadeler, Faturalar, Stok ve Ürün Soruları](kilavuz/04-siparis-iade-fatura-stok.md)
  - [4.1 Sipariş ve paket](kilavuz/04-siparis-iade-fatura-stok.md#41-sipariş-ve-paket)
  - [4.2 Siparişler sayfası](kilavuz/04-siparis-iade-fatura-stok.md#42-siparişler-sayfası)
  - [4.3 İadeler](kilavuz/04-siparis-iade-fatura-stok.md#43-i̇adeler)
  - [4.4 Faturalar](kilavuz/04-siparis-iade-fatura-stok.md#44-faturalar)
  - [4.5 Stok](kilavuz/04-siparis-iade-fatura-stok.md#45-stok)
  - [4.6 Ürün Soruları](kilavuz/04-siparis-iade-fatura-stok.md#46-ürün-soruları)
- [5. Genel Bakış, Raporlar, Hakediş ve Promosyon](kilavuz/05-genel-bakis-raporlar-hakedis.md)
  - [5.1 Ortak kurallar (Genel Bakış ve Raporlar)](kilavuz/05-genel-bakis-raporlar-hakedis.md#51-ortak-kurallar-genel-bakış-ve-raporlar)
  - [5.2 Genel Bakış (ana sayfa)](kilavuz/05-genel-bakis-raporlar-hakedis.md#52-genel-bakış-ana-sayfa)
  - [5.3 Raporlar](kilavuz/05-genel-bakis-raporlar-hakedis.md#53-raporlar)
  - [5.4 Promosyon](kilavuz/05-genel-bakis-raporlar-hakedis.md#54-promosyon)
  - [5.5 Saat dilimi özeti](kilavuz/05-genel-bakis-raporlar-hakedis.md#55-saat-dilimi-özeti)
- [6. Altyapı, Arka Plan İşleri ve İşlem Takibi](kilavuz/06-altyapi-ve-islem-takibi.md)
  - [6.1 Bileşenler](kilavuz/06-altyapi-ve-islem-takibi.md#61-bileşenler)
  - [6.2 Deploy ve ship akışı](kilavuz/06-altyapi-ve-islem-takibi.md#62-deploy-ve-ship-akışı)
  - [6.3 İş kuyruğu (`integration.jobs`)](kilavuz/06-altyapi-ve-islem-takibi.md#63-i̇ş-kuyruğu-integrationjobs)
  - [6.4 Bütün iş tipleri](kilavuz/06-altyapi-ve-islem-takibi.md#64-bütün-iş-tipleri)
  - [6.5 Kilit grupları](kilavuz/06-altyapi-ve-islem-takibi.md#65-kilit-grupları)
  - [6.6 Kota](kilavuz/06-altyapi-ve-islem-takibi.md#66-kota)
  - [6.7 Tekrarı önleyen yapılar](kilavuz/06-altyapi-ve-islem-takibi.md#67-tekrarı-önleyen-yapılar)
  - [6.8 Sağlık izleme, yedekler, güvenlik](kilavuz/06-altyapi-ve-islem-takibi.md#68-sağlık-izleme-yedekler-güvenlik)
  - [6.9 Dosyalar ve saatlik kalıntı temizliği](kilavuz/06-altyapi-ve-islem-takibi.md#69-dosyalar-ve-saatlik-kalıntı-temizliği)
  - [6.10 İşlem Takibi sayfası](kilavuz/06-altyapi-ve-islem-takibi.md#610-i̇şlem-takibi-sayfası)
  - [6.11 Kayıt kancaları: bir `SaveChanges` yazılan satırlardan başka ne yapar](kilavuz/06-altyapi-ve-islem-takibi.md#611-kayıt-kancaları-bir-savechanges-yazılan-satırlardan-başka-ne-yapar)
- [7. Sistem Ayarları, Kullanıcılar, Bildirimler ve Veri Temizliği](kilavuz/07-sistem-ayarlari.md)
  - [7.1 Güvenlik ve Oturumlar](kilavuz/07-sistem-ayarlari.md#71-güvenlik-ve-oturumlar)
  - [7.2 Veri › Veritabanı Temizliği](kilavuz/07-sistem-ayarlari.md#72-veri--veritabanı-temizliği)
  - [7.3 Yapay Zekâ ve Kargo Ayarları](kilavuz/07-sistem-ayarlari.md#73-yapay-zekâ-ve-kargo-ayarları)
  - [7.4 Görünüm ve Bildirimler (zil)](kilavuz/07-sistem-ayarlari.md#74-görünüm-ve-bildirimler-zil)
  - [7.5 Kullanıcılar, roller, izinler](kilavuz/07-sistem-ayarlari.md#75-kullanıcılar-roller-izinler)
- [8. Terimler Sözlüğü](kilavuz/08-terimler-sozlugu.md)
- [9. Bilinen Tutarsızlıklar](kilavuz/09-bilinen-tutarsizliklar.md)
  - [9.1 Sahip Kararı Bekleyenler](kilavuz/09-bilinen-tutarsizliklar.md#91-sahip-kararı-bekleyenler)
  - [9.2 Açık Teknik Notlar](kilavuz/09-bilinen-tutarsizliklar.md#92-açık-teknik-notlar)
- [10. Sahip Kuralları](kilavuz/10-sahip-kurallari.md)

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
