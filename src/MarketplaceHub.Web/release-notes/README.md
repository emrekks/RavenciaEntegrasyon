# Sürüm notları

Panel sahibinin ve `Kime: Herkes` yazan notlarda bütün firmaların okuduğu metinler. Üst çubuktaki "Sürüm Notları" penceresinde görünürler: ilk kısa satır notun satırında, ayrıntı satır açılınca. Kullanıcının göreceği bir değişiklik getiren her branch buraya bir dosya ekler:

- Ad: `yyyy-mm-dd-konu.md` (küçük harf, tire ile), ör. `2026-12-26-varyant-tablosu.md`. Tarih, notun penceredeki sürümüdür: aynı günün notları tek sürümdür.
- İçerik, Türkçe ve panel sahibi için ("sen" diye), ekran adlarıyla; teknik terim, dosya adı ve orta nokta (" · ") yok:

```
Kategori: Faturalar
Tür: Düzeltme
Başlık: Yurt Dışı Adresli Siparişte Fatura

Yurt dışı adresli siparişin faturasına Türkiye yazılmaz; fatura durur, nedenini yazar.

Ayrıntı:
Adresinde başka bir ülke yazan alıcının faturasına artık Türkiye yazılmıyor; fatura durur ve nedenini yazar.

- Gerekirse maddeler "- " ile yazılır.
```

- `Kategori`, şunlardan biri: Siparişler, İadeler, Faturalar, Ürünler ve Katalog, Stok ve Fiyat, Entegrasyonlar ve Eşleştirmeler, Raporlar ve Hakediş, Sorunlar ve İşlem Takibi, Ayarlar ve Güvenlik, Mobil Uygulama, Genel.
- `Tür`: Yeni, İyileştirme ya da Düzeltme.
- `Başlık`: en çok 70 karakter, Her Kelime Büyük Harfle (ve, ile, ya, da, de gibi bağlaçlar küçük kalır).
- `Kime` isteğe bağlıdır: `Herkes` ya da `Sahip`. Yazmayan not yalnız sahibindir. `Herkes` yalnız paneli kullanan her firma için doğru olan bir yenilikte yazılır; sunucu, yedek, yayın düzeni, Admin Paneli, başka bir firma ya da sahibin mağazasına özgü bir sayı anlatan not `Herkes` olamaz. Firma, yalnız açıldığı günden sonraki notları görür. `Herkes` notları girişsiz okunabilen bir dosyadadır.
- `Saat` isteğe bağlıdır (İstanbul saati, `SS:DD`; notun gününden sonraki bir gün yayınlandıysa `26.12 00:59` gibi gün de yazılır). Pencere yalnız saati gösterir; gün, üzerine gelince okunur. Pencerede notun yanındaki saati sunucu yayında kendisi yazar (`deploy/scripts/release-note-times.sh`: notun panele eklendiği an); `Saat` yalnız sunucunun kaydı yoksa gösterilir. Yazmana gerek yok.
- Kısa satırlar: bir ile üç satır, cümle düzeninde, satır başına en çok 90 karakter.
- `Ayrıntı:` ne değişti, nerede görünür, sahibi için ne anlama gelir; en az bir paragraf, uzunluğu serbest. Metin "Ayrıntı:" ile aynı satırda da başlayabilir. Paragrafları boş satır ayırır. Yalnız doğru olduğu bilinen yazılır.

Adındaki tarih 2026-12-26 ve sonrası olan notta `Kategori`, `Tür`, `Başlık` ve `Ayrıntı` zorunludur. Daha eski tarihli not yalnız kısa satırlardan oluşabilir; pencere onu Genel kategorisinde, İyileştirme olarak, ilk satırı başlık yaparak gösterir. Yazılmış bir üst bilgi her tarihte kurala uymalıdır.

Derleme (`scripts/release-notes.mjs`) dosyaları yalnız okur, kurala uymayanda uyarı yazar ve iki dosya üretir: `dist/owner/release-notes.json` (bütün notlar; Caddy yalnız kurulumun kendi çalışma alanına verir) ve `dist/release-notes.json` (`Kime: Herkes` notları). Sayfa kodunda notların yalnız günleri durur, adı ve metni durmaz. Kuralları Validate'teki `npm run check:release-note` denetler ve uymayan not dosyasında kırmızı döner. Uzunluk harf sayısıdır (ş, ü, İ birer karakter), bayt değil.

Validate'teki `check:release-note` denetimi, panelin kaynağında (`src/`) test dışı bir `.ts`, `.tsx` ya da `.css` dosyasını değiştiren her `codex/*` dalından yeni bir not dosyası bekler. Yalnız iç yeniden düzenlemeler ve kimsenin görmediği değişiklikler için commit mesajına `Release note: none` satırı yazılır; satır yalnız o commit'in değişikliklerini muaf tutar. Dalın kendi geri aldığı değişiklik (dosya `main`'deki ya da o değişiklikten önceki hâline dönmüşse) not istemez; dosyada izi kalan her görünür değişiklik ister. Yeniden adlandırılan dosyada (adı `main` değiştirse de) eski addaki commit'ler sayılır. Satırsız gönderilmiş bir commit için sonraki bir commit mesajına `Release note: none <sha>` yazılır.

Yayın treninde denetim notu dala eşlemez: trendeki bir dalın notu, başka bir dalın eksik notunu trenin kendi denetiminde gizler. Eksik notu her dalın kendi Validate'i yakalar: o koşu kırmızı olunca dal trenden çıkar (tren o koşunun bitmesini beklemez).
