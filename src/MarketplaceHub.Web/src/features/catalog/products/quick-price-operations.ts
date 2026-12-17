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
