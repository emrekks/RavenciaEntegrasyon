# Sürüm notları

"Yeni Sürüm Hazır" kartında görünen kısa metinler. Kullanıcının göreceği bir değişiklik getiren her branch buraya bir dosya ekler:

- Ad: `yyyy-mm-dd-konu.md` (küçük harf, tire ile), ör. `2026-12-18-varyant-tablosu.md`.
- İçerik: bir ile üç satır, Türkçe, panel sahibi için yazılmış; teknik terim yok, cümle düzeninde, satır başına en çok 90 karakter, orta nokta (" · ") yok.

Derleme (`scripts/release-notes.mjs`) dosyaları `dist/release-notes.json` olarak toplar; kurala uymayan dosya derlemeyi durdurur.

Validate'teki `check:release-note` denetimi, panelin kaynağında (`src/`) test dışı bir `.ts`, `.tsx` ya da `.css` dosyasını değiştiren her `codex/*` dalından yeni bir not dosyası bekler. Yalnız iç yeniden düzenlemeler ve kimsenin görmediği değişiklikler için dalın bir commit mesajına `Release note: none` satırı yazılır.
