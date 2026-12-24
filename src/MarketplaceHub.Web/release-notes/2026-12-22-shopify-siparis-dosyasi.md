Kategori: Siparişler
Tür: Düzeltme
Başlık: Shopify Sipariş Dosyasında Tutar Güvenliği

Shopify sipariş dosyası: belirsiz tutar aktarılmaz, hatalı satır ve sütun pencerede yazar.
Faturalı siparişte tutar ve satırlar korunur; sonraki Shopify okuması geçerlidir.
Dış yazma kapalıyken Shopify webhook'u açılmaz, kapatılmaz; Bağlantıyı Sil kaldırır.

Ayrıntı:
Shopify Siparişlerini Aktar "12,50" gibi belirsiz yazılmış bir tutarı artık tahmin etmiyor. O sipariş aktarılmaz, hatanın satırı ve sütunu pencerede yazar; dosyadaki öteki siparişler aktarılır.

- Tutarlar noktalı ondalıkla yazılmalı, örneğin 1250.50.
- Faturası kesilmiş siparişte dosyadan yalnız alıcı ve adres alınır, tutar ve satırlar korunur.
- Dış yazma kapalıyken Shopify webhook'u açılmaz ve kapatılmaz; yalnız Bağlantıyı Sil onu kaldırır.
