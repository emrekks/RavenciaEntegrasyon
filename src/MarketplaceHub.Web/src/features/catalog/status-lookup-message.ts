// Apart from product-import-options.ts: the publish card needs only this sentence, not the texts of the Products page's import window.
// What Durumu Yenile on a marketplace card starts: a single product import. Trendyol's also takes the listing's content
// (OverwriteLocalChanges: a single lookup), the others only link and read the status (VG4-1).
const statusLookupContentEffect: Readonly<Record<string, string>> = {
  TRENDYOL: "Paneldeki özellik, seçenek, varyant kodu ve görseller Trendyol'dakiyle değişebilir, henüz göndermedikleriniz de; Trendyol'da olup panelde olmayan beden ve renkler eklenebilir. Dolu olan ürün adı ve açıklama değişmez."
}
export function statusLookupMessage(platformCode: string, platformName: string, lookup: string | null): string {
  const effect = statusLookupContentEffect[platformCode.toUpperCase()] ?? 'Ürün bilgileri değiştirilmez.'
  return `${platformName} mağazasında ${lookup} aranıyor; bulunursa varyantlar eşleştirilir ve durum güncellenir. ${effect}`
}
