// The categories of Ayarlar › Veri as the server lists them (PanelFactoryResetInventory.Groups, same order): the page draws them
// from this list at once and the server's answer (which adds the counts) replaces it, so the sections do not appear one
// after another and push the page down. data-reset-inventory.test.ts keeps it equal to the server's list.
export const staticResetGroups: ReadonlyArray<{ key: string; label: string; description: string; section: string }> = [
  { key: 'INVOICES', label: 'Faturalar ve Belgeleri', description: 'Faturalar, fatura PDF\'leri, pazaryerine gönderimleri ve elle yüklenen fatura belgeleri.', section: 'Satış ve Faturalar' },
  { key: 'ORDERS', label: 'Siparişler, Paketler ve İadeler', description: 'Siparişler, kargo paketleri ve etiketleri, iadeler ve iade kararları. Faturaları da seçer.', section: 'Satış ve Faturalar' },
  { key: 'QUESTIONS', label: 'Müşteri Soruları', description: 'Pazaryerlerinden gelen müşteri soruları ve cevapları.', section: 'Satış ve Faturalar' },
  { key: 'QUESTION_TEMPLATES', label: 'Soru Cevap Şablonları', description: 'Sorulara cevap yazarken kullanılan hazır cevap şablonları.', section: 'Satış ve Faturalar' },
  { key: 'FINANCE', label: 'Finans, Hakediş ve Kargo Faturaları', description: 'Pazaryeri finans hareketleri, hakediş siparişleri ve kargo faturası kalemleri.', section: 'Satış ve Faturalar' },
  { key: 'STOCK', label: 'Stok ve Fiyatlar', description: 'Stok kalemleri, stok hareketleri, rezervasyonlar, kanal fiyatları ve fiyat geçmişi.', section: 'Katalog' },
  { key: 'OPTIONS', label: 'Ürün Seçenekleri', description: 'Ürün seçenek grupları, seçenek değerleri ve varyantlarla olan seçenek bağlantıları.', section: 'Katalog' },
  { key: 'PRODUCTS', label: 'Ürünler', description: 'Ürünler, varyantlar, görseller, pazaryeri bağları ve ürün çekim kayıtları. Stok ve fiyatları da seçer.', section: 'Katalog' },
  { key: 'CATEGORY_ATTRIBUTES', label: 'Kategori Özellikleri', description: 'Özellik başlıkları ve değerleri, kategori atamaları, ürünlerin özellik değerleri ve pazaryeri özellik eşleştirmeleri (eşleme şablonları dahil).', section: 'Katalog' },
  { key: 'ATTRIBUTE_DEFAULTS', label: 'Varsayılan Özellik Değerleri', description: 'Bağlantıların, ürünün değeri olmadığında pazaryerine gönderdiği sabit özellik değerleri (ör. Menşei).', section: 'Katalog' },
  { key: 'CATEGORIES', label: 'Kategori Listesi', description: 'Kategori ağacı ve pazaryeri kategori eşleştirmeleri; ürünlerin kategori bağı boşalır.', section: 'Katalog' },
  { key: 'BRANDS', label: 'Marka Listesi', description: 'Markalar ve pazaryeri marka eşleştirmeleri; ürünlerin marka bağı boşalır.', section: 'Katalog' },
  { key: 'REFERENCES', label: 'Pazaryeri Referans Listeleri', description: 'Pazaryerlerinden indirilen kategori, özellik ve marka listeleri.', section: 'Pazaryeri Kayıtları' },
  { key: 'PROMOTIONS', label: 'Promosyon, Komisyon ve Reklam Dosyaları', description: 'Yüklenen komisyon tarifeleri, promosyon teklif dosyaları ve reklam raporları.', section: 'Pazaryeri Kayıtları' },
  { key: 'JOBS', label: 'İşlem Takibi', description: 'Bütün işler ve denemeleri (çalışan sıfırlama hariç), eşitleme imleçleri, mutabakat ve dış işlem kayıtları, iç değişiklik olayları; eşitleme baştan başlar.', section: 'Sistem Kayıtları' },
  {
    key: 'LOGS',
    label: 'Loglar',
    description: 'API istek kayıtları, yapay zekâ kullanım logu, ürün etkinlik logu (Ürün Hareketleri), fiyat/stok gönderim logu ve gelen webhook kayıtları. Denetim kaydı (kim, ne zaman, ne yaptı) silinmez. Yalnız hesap sahibi silebilir.',
    section: 'Sistem Kayıtları'
  },
  { key: 'NOTIFICATIONS', label: 'Bildirimler', description: 'Sorun bildirimleri ve alarmlar, bildirim merkezi ve bu tarayıcıdaki bildirim geçmişi.', section: 'Sistem Kayıtları' },
  { key: 'DASHBOARD', label: 'Raporlar ve Özet Tabloları', description: 'Pano özeti, günlük ciro, düşük stok ve eşitleme durumu tabloları; yeniden hesaplanır.', section: 'Sistem Kayıtları' },
  {
    key: 'LEGACY_CONNECTIONS',
    label: 'Eski Bağlantı Kayıtları ve İptal Edilmiş Anahtarlar',
    description: 'Silinmiş bağlantıların kalan kayıtları ve yerine yenisi girilmiş eski giriş bilgileri; açık bağlantılar ve geçerli anahtarları kalır.',
    section: 'Sistem Kayıtları'
  }
]
