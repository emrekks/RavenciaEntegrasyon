[İşleyiş Kılavuzu](../ISLEYIS-KILAVUZU.md) › Bölüm 9

# 9. Bilinen Tutarsızlıklar

Bu bölüm yalnız bugün açık olanları tutar: belirsiz kalan sahip kararlarını ve koddan çıkarılmış ama canlıda denenmemiş notları.
Giderilen madde buradan silinir. "Doğrulanmadı" yazanlar koddan çıkarılmıştır, canlıda denenmemiştir.

## 9.1 Sahip Kararı Bekleyenler
_Son doğrulama: 20 Aralık 2026._

Kararlar ilgili bölümlerde ve 10. bölümün 8. kuralında; mevcut davranış sürer.

1. **Ürün Hareketleri'ndeki beş türlük özet çubuğu (Stok, Fiyat, Durum, İade, Ürün Bilgisi) uygun mu?** Sahip yanıtı belirsiz;
   çubuk şimdiki hâliyle durur (3.14; `product-activity.ts` › `activityKinds`).

## 9.2 Açık Teknik Notlar
_Son doğrulama: 20 Aralık 2026._

Karar değil, bilinen kalan işler ya da doğrulanamayanlar.

1. **Etiket tasarım şablonları hesaba kaydedilir** (7.3); yalnız bu tarayıcıda eskiden kalmış kopya varsa bir kez taşınır. Hesapta kargo ayarı yokken Sahip/Yönetici olmayan
   kullanıcının tarayıcısındaki eski kopyanın sunucuya aktarımı hiç denenmez (7.3; `shipping-settings.ts` › `useShippingLabelSettings`;
   `ShippingLabelSection.tsx`).
2. **İki adımlı doğrulama zorunluluğunun canlı değeri okunamadı**; Sahibin TOTP'si kurulmamışken yazma işleri çalıştığına göre
   kapalı olduğu çıkarılıyor (7.1).
3. **N11 iade sayfalaması**: kod 6 Aralık 2026'dan beri iç içe `pagingData` biçimini de okur ve sayfa sayısı yoksa dolu 20'lik sayfayı
   izler; canlıda hangi biçimin geldiği doğrulanmadı (`N11Returns.cs` › `N11ReturnMapper`; `.claude/skills/marketplace-docs/n11.md` › "Windows and paging").
4. **Bağlantıyı Sil sonrası kalan finans kayıtlarının raporlara etkisi** doğrulanmadı (2.7; `ConnectionLeftovers.cs` › `ConnectionLeftovers`).
