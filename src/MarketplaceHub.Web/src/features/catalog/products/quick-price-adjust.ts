import { parseTrEntry, parseTrPercent } from '../../../shared/tr-number'

// Toplu Düzenleme's step 2 for prices (owner, 15 Dec 2026): write the typed value (today's Uygula), or move each selected
// variant's own price by a percent or an amount, so variants with different prices keep their differences. Each result is
// worked out in whole kuruş (integers, never binary fractions) and rounded half away from zero to the kuruş: +5 % on
// 799,00 is 838,95; +25 ₺ on 799,00 is 824,00. Nothing here saves; the results become the cells' drafts.
export type PriceOperation = 'SET' | 'PERCENT_UP' | 'PERCENT_DOWN' | 'AMOUNT_UP' | 'AMOUNT_DOWN'
export const priceOperationOptions: ReadonlyArray<{ value: PriceOperation; label: string }> = [
  { value: 'SET', label: 'Değeri Yaz' },
  { value: 'PERCENT_UP', label: 'Yüzde Artır' },
  { value: 'PERCENT_DOWN', label: 'Yüzde Azalt' },
  { value: 'AMOUNT_UP', label: 'Tutar Artır (₺)' },
  { value: 'AMOUNT_DOWN', label: 'Tutar Azalt (₺)' },
]
export const isPercentOperation = (operation: PriceOperation) => operation === 'PERCENT_UP' || operation === 'PERCENT_DOWN'

// The number typed for an adjustment: a percent ("5", "7,5", "%5") or an amount in lira ("25", "12,50"), above zero.
export function readAdjustment(operation: Exclude<PriceOperation, 'SET'>, text: string): { ok: true; value: number | null } | { ok: false; message: string } {
  if (text.trim() === '') return { ok: true, value: null }
  const percent = isPercentOperation(operation)
  const value = percent ? parseTrPercent(text) : parseTrEntry(text)
  if (value === null) return { ok: false, message: percent ? 'Yüzde okunamadı; 5 ya da 7,5 gibi bir değer girin.' : 'Tutar okunamadı; 25 ya da 12,50 gibi bir değer girin.' }
  if (!(value > 0)) return { ok: false, message: percent ? 'Yüzde sıfırdan büyük olmalıdır.' : 'Tutar sıfırdan büyük olmalıdır.' }
  return { ok: true, value }
}

const kurus = (value: number) => Math.round(value * 100)
// a / b rounded half away from zero, for integers (exact while they stay below 2^53: a price below 100.000.000 ₺ times
// a percent factor below 1.000.000 is).
function divideRounded(numerator: number, denominator: number) {
  const magnitude = Math.floor((Math.abs(numerator) * 2 + denominator) / (2 * denominator))
  return numerator < 0 ? -magnitude : magnitude
}

// One price moved by the operation, to the kuruş. The caller refuses a result at or below zero.
export function adjustPrice(current: number, operation: Exclude<PriceOperation, 'SET'>, by: number): number {
  const base = kurus(current)
  if (isPercentOperation(operation)) {
    // The percent in hundredths (7,5 % is 750 of 10.000), so the factor is an integer too.
    const factor = 10_000 + (operation === 'PERCENT_UP' ? 1 : -1) * kurus(by)
    return divideRounded(base * factor, 10_000) / 100
  }
  return (base + (operation === 'AMOUNT_UP' ? 1 : -1) * kurus(by)) / 100
}

// The new prices of one variant from its prices now (the cell's draft when it has one): each side whose field was filled
// is moved; a side left empty is null (the variant keeps it, by the rule a written value follows). A marketplace that
// takes no list price moves its sale price only and its list price follows it. A variant with no list price moves from
// its sale price, the value its list price is taken as.
export function adjustedPrices(current: { listPrice?: number | null; salePrice?: number | null }, operation: Exclude<PriceOperation, 'SET'>, by: { list: number | null; sale: number | null }, takesListPrice: boolean):
  { ok: true; list: number | null; sale: number | null } | { ok: false; message: string } {
  let sale: number | null = null
  if (by.sale != null) {
    if (current.salePrice == null || !(current.salePrice > 0)) return { ok: false, message: 'satış fiyatı yok; önce bir satış fiyatı yazın.' }
    sale = adjustPrice(current.salePrice, operation, by.sale)
    if (!(sale > 0)) return { ok: false, message: 'yeni satış fiyatı sıfırdan büyük olmalıdır.' }
  }
  if (!takesListPrice) return { ok: true, list: sale, sale }
  let list: number | null = null
  if (by.list != null) {
    const from = current.listPrice ?? current.salePrice
    if (from == null || !(from > 0)) return { ok: false, message: 'liste fiyatı yok; önce bir liste fiyatı yazın.' }
    list = adjustPrice(from, operation, by.list)
    if (!(list > 0)) return { ok: false, message: 'yeni liste fiyatı sıfırdan büyük olmalıdır.' }
  }
  return { ok: true, list, sale }
}

// Before Uygula (owner, 15 Dec 2026): an adjustment that would more than double a selected variant's price, or cut it by
// more than half, is named in step 2 (a percent typed as an amount — "500" left from Değeri Yaz — is caught here). In the
// words of the save's price-jump lines (price-jump.ts); it warns, it never stops Uygula.
const money = (value: number) => value.toLocaleString('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
export function adjustmentWarnings(operation: Exclude<PriceOperation, 'SET'>, by: { list: number | null; sale: number | null }, prices: ReadonlyArray<{ key: string; listPrice?: number | null; salePrice?: number | null }>): string[] {
  const rises: Array<{ key: string; before: number; after: number }> = []
  const drops: Array<{ key: string; before: number; after: number }> = []
  for (const price of prices) {
    for (const [amount, before] of [[by.sale, price.salePrice], [by.list, price.listPrice ?? price.salePrice]] as const) {
      if (amount == null || before == null || !(before > 0)) continue
      const after = adjustPrice(before, operation, amount)
      if (after > before * 2) rises.push({ key: price.key, before, after })
      else if (after < before / 2) drops.push({ key: price.key, before, after })
    }
  }
  const line = (changes: typeof rises, text: string) => changes.length ? `${new Set(changes.map(change => change.key)).size} Varyantın Fiyatı ${text}: ${money(changes[0].before)} → ${money(changes[0].after)}` : null
  return [line(rises, 'İki Katından Fazla Artacak'), line(drops, 'Yarıdan Fazla Düşecek')].filter((text): text is string => text != null)
}

// Step 2's numbers read for an adjustment: null for Değeri Yaz (the values are read as prices), else each side's number
// (null where its field is empty) or the reason one cannot be read.
export function readPriceAdjustment(operation: PriceOperation, saleText: string, listText: string, takesListPrice: boolean):
  { ok: true; operation: Exclude<PriceOperation, 'SET'>; by: { sale: number | null; list: number | null } } | { ok: false; message: string } | null {
  if (operation === 'SET') return null
  const sale = readAdjustment(operation, saleText)
  const list = takesListPrice ? readAdjustment(operation, listText) : { ok: true as const, value: null }
  if (!sale.ok) return sale
  if (!list.ok) return list
  return { ok: true, operation, by: { sale: sale.value, list: list.value } }
}
