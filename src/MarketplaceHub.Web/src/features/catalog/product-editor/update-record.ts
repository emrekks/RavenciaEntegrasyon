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

/**
 * PttAVM and a model family with variants (more than one variant across its cards, as PttAvmProductPublicationComposer
 * sends a family): the update must carry every variant PttAVM holds, and PttAVM gives a family's variants only as single
 * colour or size values, so the server stops every such update (PTTAVM_REMOTE_VARIANT_UNREADABLE). The window says so
 * instead of opening a job that cannot go.
 * familyVariants: every variant of the model family, the other colour cards' too: the editor's product carries them
 * (GET /products/{id}: Variants = the family's, CatalogService.ProductEditor.cs). The server counts the non-archived
 * variants of the family's active cards; an archived or draft variant is left out here the same way. Without the
 * family's variants nothing is locked (never guessed).
 */
export function pttAvmFamilyUpdateBlockReason(platformCode: string | null | undefined, familyVariants: readonly { status: string; productId?: string | null }[] | undefined) {
  if (platformCode?.trim().toUpperCase() !== 'PTTAVM' || !familyVariants) return undefined
  const active = familyVariants.filter(variant => !['ARCHIVED', 'DRAFT'].includes(variant.status.trim().toUpperCase())).length
  return active > 1 ? 'Varyantlı ürün: PttAVM varyantları tek tek vermiyor; PttAVM satıcı panelinden güncelleyin' : undefined
}

/** Shopify and PttAVM build one marketplace product from the whole family on any card's update (family-update-plan.ts). */
export function updatesFamilyFromOneCard(platformCode: string | null | undefined) {
  return updateRecordRequired(platformCode)
}
