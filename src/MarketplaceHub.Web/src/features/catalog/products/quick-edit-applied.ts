// What the quick edit window says for ~3 s after Uygula (owner, 17 Dec 2026): which variants changed and how, and that Kaydet stores it.
// A pure text builder; the window keeps the cells' own drafts.
export type AppliedInput =
  | { kind: 'stock'; action: 'SET' | 'ADD' | 'SUBTRACT'; amount: number }
  | { kind: 'price'; label: string; operation: 'SET' | 'PERCENT_UP' | 'PERCENT_DOWN' | 'AMOUNT_UP' | 'AMOUNT_DOWN'; text: string }

const tr = (value: number) => value.toLocaleString('tr-TR', { maximumFractionDigits: 2 })
export const appliedSame = 'Değer zaten aynı; değişiklik yok'
const saveHint = '\nKaydet’e basınca kaydedilir.'

/** `who`: the selection's head ("Siyah", "3 renk"); `count`: the variants that really changed (0: the values were the same already). */
export function appliedText(who: string, count: number, input: AppliedInput) {
  if (count === 0) return appliedSame
  const prefix = who ? `${who}: ` : ''
  if (input.kind === 'stock') {
    const body = input.action === 'ADD' ? `${count} varyanta +${tr(input.amount)} adet eklendi` : input.action === 'SUBTRACT' ? `${count} varyanttan ${tr(input.amount)} adet düşüldü` : `${count} varyantın stoğu ${tr(input.amount)} yapıldı`
    return `${prefix}${body}.${saveHint}`
  }
  const what = `${count} varyantın ${input.label}`
  const body = input.operation === 'SET' ? `${what} ${input.text} yapıldı`
    : input.operation === 'PERCENT_UP' ? `${what} %${input.text} artırıldı` : input.operation === 'PERCENT_DOWN' ? `${what} %${input.text} azaltıldı`
      : input.operation === 'AMOUNT_UP' ? `${what} ₺${input.text} artırıldı` : `${what} ₺${input.text} azaltıldı`
  return `${prefix}${body}.${saveHint}`
}

/** The window's line after Uygula: `summary` is the selection's "Bordo · 6 varyant" (its head leads the line). */
export const appliedAfter = (summary: string, count: number, input: AppliedInput) => appliedText(summary.replace(/, \d+ varyant$/, ''), count, input)
export const priceLabelOf = (kind: string, takesList: boolean) => kind === 'both' && takesList ? 'satış ve liste fiyatı' : kind === 'list' ? 'liste fiyatı' : 'satış fiyatı'
