// The price operations of the quick edit bar (split from quick-price-adjust.ts so the arithmetic is loaded only when Uygula is pressed).
export type PriceOperation = 'SET' | 'PERCENT_UP' | 'PERCENT_DOWN' | 'AMOUNT_UP' | 'AMOUNT_DOWN'
export const priceOperationOptions: ReadonlyArray<{ value: PriceOperation; label: string }> = [
  { value: 'SET', label: 'Değeri Yaz' },
  { value: 'PERCENT_UP', label: 'Yüzde Artır' },
  { value: 'PERCENT_DOWN', label: 'Yüzde Azalt' },
  { value: 'AMOUNT_UP', label: 'Tutar Artır (₺)' },
  { value: 'AMOUNT_DOWN', label: 'Tutar Azalt (₺)' },
]
export const isPercentOperation = (operation: PriceOperation) => operation === 'PERCENT_UP' || operation === 'PERCENT_DOWN'
// "Liste Fiyatına da Uygula" (owner, 19 Dec 2026; ticked at first): the list price box left empty takes what the sale price box
// says, so "%10 artır" moves both prices of a 999 / 999 variant instead of leaving its list price below the new sale price.
// A list price typed is used as typed.
export const appliedListText = (sale: string, list: string, mirror: boolean) => mirror && list.trim() === '' ? sale : list
