[İşleyiş Kılavuzu](../ISLEYIS-KILAVUZU.md) › Bölüm 9

# 9. Bilinen Tutarsızlıklar

12 Kasım 2026'da beş düzeltme turu (siparişler/iadeler/faturalar/stok, entegrasyonlar, raporlar, sistem/ayarlar, katalog)
`origin/main`'e girdi ve canlıya çıktı. Önceki sürümdeki 67 maddenin 53'ü kodda giderildi; 14 sahip sorusunun
tamamı **13 Kasım 2026'da sahip tarafından yanıtlandı** ve kararlar ilgili bölümlere ile 10. bölüme yazıldı. Yalnız bir madde
(Ürün Hareketleri özeti) belirsiz kaldı. "Doğrulanmadı" yazanlar koddan çıkarılmıştır, canlıda denenmemiştir.

## 9.1 Sahip Kararı Bekleyenler
_Son doğrulama: 9 Aralık 2026._

Sahibin 13 Kasım 2026'da yanıtladığı 14 sorunun 13'ü kapandı (kararlar ilgili bölümlerde ve 10. bölümün 8. kuralında);
mevcut davranış sürer.

1. **Ürün Hareketleri'ndeki beş türlük özet çubuğu (Stok, Fiyat, Durum, İade, Ürün Bilgisi) uygun mu?** Sahip yanıtı belirsiz;
   çubuk şimdiki hâliyle durur (3.14; `product-activity.ts` › `activityKinds`).

## 9.2 Açık Teknik Notlar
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
