import { hubApi } from '../../shared/api'
import { newIdempotencyKey } from '../../shared/idempotency'

export type VariantMediaAssignmentDrafts = Record<string, string[]>

export function variantMediaAssignmentKey(groupId: string, valueId: string) {
  return `${groupId}:${valueId}`
}

export function readVariantMediaAssignmentDraft(
  drafts: VariantMediaAssignmentDrafts,
  key: string,
  fallback: readonly string[] = []
) {
  return [...(drafts[key] ?? fallback)]
}

export function updateVariantMediaAssignmentDraft(
  drafts: VariantMediaAssignmentDrafts,
  key: string,
  refs: readonly string[]
): VariantMediaAssignmentDrafts {
  return { ...drafts, [key]: [...refs] }
}

// The edit page lists every colour card of the model; a variant's pictures are saved on its own card (the API refuses a
// variant of another card: "Ürün varyantı bulunamadı").
export function variantOwnerProductId(variants: ReadonlyArray<{ id: string; productId?: string | null }>, variantId: string, fallbackProductId: string) {
  return variants.find(variant => variant.id === variantId)?.productId || fallbackProductId
}

export type VariantMediaReconcileRequest ={ variantId: string; optionSignature: string; items: Array<{ url: string; sortOrder: number }> }

/**
 * The variant image assignments that can be saved on their own, without the rest of the form: one request per row
 * whose pictures changed. Null when any changed row is a variant not saved yet or uses a picture still waiting to be
 * uploaded (`file|` reference); those assignments wait for the product save.
 */
export function variantMediaReconcileRequests(
  rows: ReadonlyArray<{ key: string; optionSignature: string; mediaRefs: readonly string[] }>,
  savedRefsByVariantId: Readonly<Record<string, readonly string[] | undefined>>
): VariantMediaReconcileRequest[] | null {
  const requests: VariantMediaReconcileRequest[] = []
  for (const row of rows) {
    const saved = savedRefsByVariantId[row.key]
    if (!saved) return null
    if (saved.length === row.mediaRefs.length && saved.every((reference, index) => reference === row.mediaRefs[index])) continue
    if (row.mediaRefs.some(reference => !reference.startsWith('url|'))) return null
    requests.push({ variantId: row.key, optionSignature: row.optionSignature, items: row.mediaRefs.map((reference, sortOrder) => ({ url: reference.slice(4), sortOrder })) })
  }
  return requests
}

// One variant's pictures saved on their own, without the rest of the form (the edit page's picture assignments, "Eksikleri Gider"'s
// Görsel Ata), on the colour card the variant is saved on. The alt text names the opened card and the variant.
export function saveVariantMedia(product: { id: string; title: string; variants: ReadonlyArray<{ id: string; productId?: string | null }> }, request: VariantMediaReconcileRequest) {
  return hubApi('/files/product-media-reconcile', {
    method: 'PUT',
    headers: { 'Idempotency-Key': newIdempotencyKey() },
    body: JSON.stringify({ productId: variantOwnerProductId(product.variants, request.variantId, product.id), variantId: request.variantId, items: request.items, altText: `${product.title} · ${request.optionSignature}` })
  })
}
