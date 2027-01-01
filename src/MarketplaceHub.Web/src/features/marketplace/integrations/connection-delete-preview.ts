const number = (value: number) => value.toLocaleString('tr-TR')

// Bağlantıyı Sil: how many products go and how many stay, from GET /connections/{id}/deep-delete.
export function deletePreviewText(counting: boolean, preview: { removedProducts: number; keptProducts: number } | undefined) {
  if (counting) return 'Silinecek ürünler sayılıyor…'
  if (!preview) return 'Silinecek ürünler sayılamadı; sayılmadan silinemez.'
  const { removedProducts, keptProducts } = preview
  if (removedProducts + keptProducts === 0) return 'Bu bağlantıya bağlı ürün yok.'
  return `Bağlı ${number(removedProducts + keptProducts)} üründen ${number(removedProducts)} tanesi silinecek, ${number(keptProducts)} tanesi kalacak.`
}
