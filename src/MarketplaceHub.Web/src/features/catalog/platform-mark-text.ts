import type { ProductPlatformBreakdownCounts } from './product-platform-status'

// The text of a marketplace logo's hover card in the products list (owner, 17 Dec 2026: it repeated itself). Every fact stands once, in the same
// three lines for every marketplace and state:
//   **Hepsiburada** · Kısmen Yayında                       the name (**bold**) and ONE overall state
//   18 varyant: 13 eşleşti, 5 onay bekliyor                 the variants by state, only the parts that hold any
//   Satış Durumu: 13 bilinmiyor                             only when it adds information (8 satışta, 5 kapalı)
// Kept apart from the state words (product-platform-status.ts) and the logo (PlatformSaleMark.tsx) so each can change on its own.

/** The overall state of a label ("Hepsiburada: Kısmen Yayında · Onay Bekliyor (13/18)"): without the name, the (n/m) and what the lines below say. */
export function platformStateWord(platform: string, label: string, counts: ProductPlatformBreakdownCounts | null, rejectionReason?: string | null) {
  let word = label.startsWith(`${platform}: `) ? label.slice(platform.length + 2) : label.startsWith(`${platform} `) ? label.slice(platform.length + 1) : label
  word = word.replace(/\s*\(\d+\/\d+(?: Varyant)?\)/g, '').replace(/^\d+\/\d+ Varyant Eşleşmesi Var · /, '')
  const reason = rejectionReason?.trim()
  if (reason) word = word.replace(` · ${reason}`, '')
  // The closed count of a partly closed state stands in the sale line (a reason after it stays here: only this line has it).
  word = word.replace(/ · \d+\/\d+ Varyant Satışa Kapalı$/, '')
  if (counts && counts.pending > 0) word = word.replace(/ · Onay Bekliyor$/, '')
  return word
}

const pieces = (parts: Array<[number, string]>) => parts.filter(([count]) => count > 0).map(([count, text]) => `${count} ${text}`).join(', ')

/** Line 2: how the variants stand on the marketplace. Matched ones include those on sale, closed or of unknown sale state (line 3 splits those). */
export function platformVariantsLine(counts: ProductPlatformBreakdownCounts, rejectionReason?: string | null) {
  const resubmitted = counts.resubmitted ?? 0; const review = counts.review ?? 0
  const passive = Math.max(0, counts.variantCount - counts.matched - counts.missing - counts.rejected - counts.pending - resubmitted - review)
  const reason = rejectionReason?.trim()
  const parts = pieces([
    [counts.matched, 'eşleşti'], [counts.updating ?? 0, 'güncelleniyor'], [counts.pending, 'onay bekliyor'], [resubmitted, 'yeniden onaya gönderildi'],
    [counts.rejected, reason ? `reddedildi (${reason})` : 'reddedildi'], [review, 'incelemede'], [counts.missing, 'bulunamadı'], [passive, 'eşleşmedi']
  ])
  return `${counts.variantCount} varyant: ${parts}`
}

/** Line 3: the sale state of the matched variants, when some are not simply on sale (a stock of 0 is never a closure). */
export function platformSaleLine(counts: ProductPlatformBreakdownCounts) {
  if (counts.matched <= 0) return null
  const onSale = counts.onSale + counts.offSaleStockZero
  const closed = Math.max(0, counts.offSale - counts.offSaleStockZero)
  const unknown = Math.max(0, counts.matched - counts.onSale - counts.offSale)
  if (closed === 0 && unknown === 0) return null
  return `Satış Durumu: ${pieces([[onSale, 'satışta'], [closed, 'kapalı'], [unknown, 'bilinmiyor']])}`
}

export function platformMarkText(platform: string, label: string, counts: ProductPlatformBreakdownCounts | null, rejectionReason?: string | null) {
  const head = `**${platform}** · ${platformStateWord(platform, label, counts, rejectionReason)}`
  if (!counts || counts.variantCount <= 0) return head
  return [head, platformVariantsLine(counts, rejectionReason), platformSaleLine(counts)].filter(Boolean).join('\n')
}
