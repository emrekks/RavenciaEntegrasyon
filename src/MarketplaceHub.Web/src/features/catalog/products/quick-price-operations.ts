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
// "Liste Fiyatına da Uygula" (19 Dec 2026; ticked at first), with the list price box left empty (a list price typed is used as
// typed). A percent or an amount moves the list price as it moves the sale price: "%10 artır" moves both prices of a 999 / 999
// variant (instead of leaving its list price below the new sale price) and keeps a 1.500 / 999 variant's discount. Değeri Yaz
// never overwrites a list price: one below the new sale price is raised to it, one above stays (1.500 / 999 at 1.200 is
// 1.500 / 1.200, 999 / 999 is 1.200 / 1.200), so no discount is lost on the quiet.
export const appliedListText = (sale: string, list: string, operation: PriceOperation, mirror: boolean) => mirror && operation !== 'SET' && list.trim() === '' ? sale : list
/** Değeri Yaz with the box ticked and the list price box empty: the list price a variant keeps, raised to the new sale price. */
export const raisedListPrice = (list: number | null | undefined, sale: number) => Math.max(list ?? sale, sale)
/** What the empty list price box says while the box is ticked. */
export const mirroredListHint = (operation: PriceOperation) => operation === 'SET' ? 'Gerekirse Yükselir' : 'Satışla Aynı'
