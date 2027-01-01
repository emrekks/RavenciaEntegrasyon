const number = (value: number) => value.toLocaleString('tr-TR')

// Bağlantıyı Sil: how many products go and how many stay, from GET /connections/{id}/deep-delete.
export function deletePreviewText(counting: boolean, preview: { removedProducts: number; keptProducts: number } | undefined) {
  if (counting) return 'Silinecek ürünler sayılıyor…'
  if (!preview) return 'Silinecek ürünler sayılamadı; sayılmadan silinemez.'
  const { removedProducts, keptProducts } = preview
  if (removedProducts + keptProducts === 0) return 'Bu bağlantıya bağlı ürün yok.'
  return `Bağlı ${number(removedProducts + keptProducts)} üründen ${number(removedProducts)} tanesi silinecek, ${number(keptProducts)} tanesi kalacak.`
}

// Bağlantıyı Sil penceresinin açıklaması.
export const deleteDescription = [
  'Bağlantı; sipariş, iade, fatura, ürün sorusu, eşleştirme, komisyon tarifesi, promosyon dosyası, reklam raporu, fiyat-stok gönderim kaydı ve ayarlarıyla kalıcı olarak silinir.',
  'Yalnız bu mağazada olan ürünler stok ve fiyatlarıyla silinir; başka mağazada da satılan ürün, stoğu ve oradaki eşleştirmesiyle kalır.',
  'Başka mağazada eşleştirilmemiş ürün yalnız bu mağazada sayılır.',
  'Finans ve hakediş hareketleri silinmez.',
  'Silinen siparişlerin stoğu geri eklenmez; mağazayı yeniden eklersen henüz kargolanmamış siparişleri stoktan bir kez daha düşülür, stoğu kontrol et.',
  'Kesilmiş mali fatura varsa bağlantı silinmez.',
  'Pazaryerine kaydedilmiş webhook da kapatılır.',
].join(' ')
