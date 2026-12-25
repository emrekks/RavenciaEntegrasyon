import type { Product } from './shared'
import type { ProductPlatformBreakdownCounts } from './product-platform-status'

// The text of a marketplace logo's hover card in the products list (owner, 17 Dec 2026: it repeated itself; no middle dot " · " between parts, commas in a line instead). Every fact stands once:
//   **Hepsiburada** {{part|Kısmen Yayında}}        the name (bold) and ONE overall state as a small coloured badge (RowTip draws the marks)
//   18 varyant: 13 eşleşti, 5 onay bekliyor          the variants by state, only the parts that hold any
//   Satış Durumu: 13 bilinmiyor                      only when it adds information (8 satışta, 5 kapalı)
// Kept apart from the state words (product-platform-status.ts) and the logo (PlatformSaleMark.tsx) so each can change on its own.

/** The overall state of a label ("Hepsiburada: Kısmen Yayında, Onay Bekliyor (13/18)"): without the name, the (n/m) and what the lines below say. */
export function platformStateWord(platform: string, label: string, rejectionReason?: string | null) {
  let word = label.startsWith(`${platform}: `) ? label.slice(platform.length + 2) : label.startsWith(`${platform} `) ? label.slice(platform.length + 1) : label
  word = word.replace(/\s*\(\d+\/\d+(?: Varyant)?\)/g, '').replace(/^\d+\/\d+ Varyant Eşleşmesi Var, /, '')
  const reason = rejectionReason?.trim()
  if (reason) word = word.replace(`, ${reason}`, '')
  // The closed count of a partly closed state stands in the sale line (a reason after it stays here: only this line has it).
  word = word.replace(/, \d+\/\d+ Varyant Satışa Kapalı$/, '')
  // "Onay Bekliyor" is a count of the variants line, not part of the state.
  const waiting = /, Onay Bekliyor$/.test(word)
  return { state: word.replace(/, Onay Bekliyor$/, ''), waiting }
}

const pieces = (parts: Array<[number, string]>) => parts.filter(([count]) => count > 0).map(([count, text]) => `${count} ${text}`).join(', ')

/** The variants with no link and no other state there ("eşleşmedi"). */
export const unmatchedVariants = (counts: Pick<ProductPlatformBreakdownCounts, 'variantCount' | 'matched' | 'missing' | 'rejected' | 'pending' | 'resubmitted' | 'review' | 'unlinked'>) =>
  Math.max(0, counts.variantCount - counts.matched - counts.missing - counts.rejected - counts.pending - (counts.resubmitted ?? 0) - (counts.review ?? 0) - (counts.unlinked ?? 0))

/** The same on the model's cards on sale alone (Eşleştirmeyi Dene looks for no other); null when none is on sale. */
export function unmatchedOnSale(products: readonly Product[], platform: string) {
  const cards = products.filter(card => card.status === 'ACTIVE')
  return cards.length ? cards.flatMap(card => card.platformStatuses ?? []).filter(item => (item.platform?.trim() || 'Platform') === platform).reduce((sum, item) => sum + unmatchedVariants({
    variantCount: item.variantCount ?? 0, matched: item.matchedVariantCount ?? 0, missing: item.missingVariantCount ?? 0, rejected: item.rejectedVariantCount ?? 0,
    pending: item.pendingVariantCount ?? 0, resubmitted: item.resubmittedVariantCount, review: item.reviewVariantCount ?? 0, unlinked: item.unlinkedVariantCount ?? 0
  }), 0) : null
}

/** Line 2: how the variants stand on the marketplace. Matched ones include those on sale, closed or of unknown sale state (line 3 splits those). */
export function platformVariantsLine(counts: ProductPlatformBreakdownCounts, rejectionReason?: string | null, waitingUncounted = false) {
  const resubmitted = counts.resubmitted ?? 0; const review = counts.review ?? 0; const unlinked = counts.unlinked ?? 0
  const passive = unmatchedVariants(counts)
  const reason = rejectionReason?.trim()
  const parts = pieces([
    [counts.matched, 'eşleşti'], [counts.updating ?? 0, 'güncelleniyor'], [counts.pending, 'onay bekliyor'], [resubmitted, 'yeniden onaya gönderildi'],
    [counts.rejected, reason ? `reddedildi (${reason})` : 'reddedildi'], [review, 'incelemede'], [counts.missing, 'bulunamadı'], [unlinked, 'bağlantısı koparıldı'], [passive, 'eşleşmedi']
  ])
  return `${counts.variantCount} varyant: ${parts}${waitingUncounted && counts.pending === 0 ? ', onay bekliyor' : ''}`
}

/** What an unknown sale state says when its marketplace named why: Shopify lists the product ACTIVE, its Online Store does not show it. */
export const listedActiveText = 'aktif (Online Store\'da yayında değil)'

/** Line 3: the sale state of the matched variants, when some are not simply on sale (a stock of 0 is never a closure). */
export function platformSaleLine(counts: ProductPlatformBreakdownCounts) {
  if (counts.matched <= 0) return null
  const onSale = counts.onSale + counts.offSaleStockZero
  const closed = Math.max(0, counts.offSale - counts.offSaleStockZero)
  const unknown = Math.max(0, counts.matched - counts.onSale - counts.offSale)
  if (closed === 0 && unknown === 0) return null
  // Of the unknown ones, those the marketplace named why (Shopify ACTIVE, not on its Online Store): said so, still not on sale.
  const listedActive = Math.min(unknown, counts.listedActive ?? 0)
  return `Satış Durumu: ${pieces([[onSale, 'satışta'], [closed, 'kapalı'], [listedActive, listedActiveText], [unknown - listedActive, 'bilinmiyor']])}`
}

/** `tone`: the mark's colour (on, part, busy, err, off, none), which colours the state badge. */
export function platformMarkText(platform: string, label: string, counts: ProductPlatformBreakdownCounts | null, rejectionReason?: string | null, tone = 'none') {
  const { state, waiting } = platformStateWord(platform, label, rejectionReason)
  const head = `**${platform}** {{${tone}|${state}}}`
  if (!counts || counts.variantCount <= 0) return head
  return [head, platformVariantsLine(counts, rejectionReason, waiting), platformSaleLine(counts)].filter(Boolean).join('\n')
}
