import type { PublicationGap } from './publication-server-readiness'

// Yayınla adding to a card already on the marketplace sends the variants that can go and leaves out the others (owner, 11 Nov 2026).
// Said before the send (22 Dec 2026) as after it: a yellow warning with the stock code, the send's own sentence and its fix. Never a gap:
// the card stays selectable.

/** A variant the send goes without: its reason is a warning that names the stock code. */
export const isLeftOutVariant = (gap: PublicationGap) => gap.severity === 'WARN' && gap.variantSku != null

/** How many variants, by their id: two left out for their stock code may both have none, or the same one. */
export const leftOutCount = (gaps: readonly PublicationGap[]) => new Set(gaps.filter(isLeftOutVariant).map(gap => gap.variantId)).size
export const leftOutCountText = (count: number) => `${count.toLocaleString('tr-TR')} varyant gönderilmeyecek`

/** "MZ300-3XL: MAIN stok kaydı yok."; a sentence that names the stock code itself stands alone. */
export function leftOutSentence(sku: string, message: string) {
  const code = sku.trim()
  const said = message.trim()
  return code && said.includes(code) ? said : `${code || 'Stok kodu olmayan varyant'}: ${said}`
}

// One reason (the field to put right) with the variants it keeps back; variants with the same sentence share it.
export type LeftOutReason = { key: string; gap: PublicationGap; skus: string[]; text: string }

export function leftOutReasons(gaps: readonly PublicationGap[]): LeftOutReason[] {
  const reasons = new Map<string, { gap: PublicationGap; bySentence: Map<string, string[]> }>()
  for (const gap of gaps.filter(isLeftOutVariant)) {
    const key = [gap.code, gap.externalAttributeId, gap.localValueId, gap.attributeName, gap.valueName].map(part => part ?? '').join('|')
    const reason = reasons.get(key) ?? { gap, bySentence: new Map<string, string[]>() }
    const skus = reason.bySentence.get(gap.message) ?? []
    if (!skus.includes(gap.variantSku!)) skus.push(gap.variantSku!)
    reason.bySentence.set(gap.message, skus)
    reasons.set(key, reason)
  }
  return [...reasons.entries()].map(([key, { gap, bySentence }]) => ({
    key, gap, skus: [...new Set([...bySentence.values()].flat())],
    text: [...bySentence].map(([message, skus]) => leftOutSentence(skus.join(', '), message)).join(' ')
  }))
}
