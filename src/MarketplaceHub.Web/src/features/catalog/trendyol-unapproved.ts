// A Trendyol product still under review or refused sits on Trendyol's unapproved list (server ImportedApprovalStates:
// a listing APPROVAL_PENDING or REJECTED). It is not on sale, but it is there: an update goes to it through
// unapproved-bulk-update (server ProductUpdateComposer), never as "not in the store" and never as a second create
// (owner, 15 Nov 2026: MZ056 Kahverengi/Mürdüm, rejected for "Hatalı Görsel Linki", were left out as "bu mağazada yok").
const heldStatuses = new Set(['REJECTED', 'APPROVAL_PENDING'])

export function isTrendyolHeld(platformCode: string | null | undefined, status: string | null | undefined) {
  return platformCode?.trim().toUpperCase() === 'TRENDYOL' && heldStatuses.has(status?.trim().toUpperCase() ?? '')
}

// Whether a Trendyol update of this colour card goes to the unapproved list, where any product field sends the whole card with its
// pictures (unapproved-bulk-update). The server's rule (ProductUpdateComposer: no approved content link and no variant link but a held
// listing's) read on what the editor gets: the card is approved there once a variant of it is matched on the connection (a link or a
// LIVE listing) with a listing Trendyol does not hold. A card held as a whole (its publication state APPROVAL_PENDING or REJECTED),
// or with no state there at all, counts as unapproved: for what it takes, the safe side.
type CardVariantStatus = { connectionId?: string | null; status?: string | null; isMatched?: boolean | null; listingStatus?: string | null }
export function trendyolCardAwaitsApproval(variants: ReadonlyArray<{ platformStatuses?: readonly CardVariantStatus[] | null }>, connectionId: string) {
  const statuses = variants.flatMap(variant => variant.platformStatuses?.filter(status => status.connectionId === connectionId) ?? [])
  if (statuses.some(status => isTrendyolHeld('TRENDYOL', status.status))) return true
  return !statuses.some(status => status.isMatched && !isTrendyolHeld('TRENDYOL', status.listingStatus))
}
