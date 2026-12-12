// "Platformlarda Güncelle" on Shopify and PttAVM goes through the publication record (listing profile) of the opened
// card: the server refuses the update without one (ShopifyProductPublicationComposer, PttAvmProductUpdateComposer). The
// update window shows that store as not selectable, with why, before Gönder (owner, 12 Dec 2026: the publish card said
// "Zaten yayında" while the update said "kayıt yok").
const recordRequiredPlatforms = new Set(['SHOPIFY', 'PTTAVM'])

export function updateRecordRequired(platformCode: string | null | undefined) {
  return recordRequiredPlatforms.has(platformCode?.trim().toUpperCase() ?? '')
}

/** The card's short reason in the update window: why the store cannot be picked. */
export function missingUpdateRecordReason(platformCode: string | null | undefined) {
  return platformCode?.trim().toUpperCase() === 'SHOPIFY'
    ? 'Shopify’dan eşleştirildi, panelden yayınlanmadı; panel güncellemez'
    : 'PttAVM yayın kaydı yok; tarama kaydı kurunca güncellenebilir'
}

/** Shopify and PttAVM build one marketplace product from the whole family on any card's update (family-update-plan.ts). */
export function updatesFamilyFromOneCard(platformCode: string | null | undefined) {
  return updateRecordRequired(platformCode)
}
