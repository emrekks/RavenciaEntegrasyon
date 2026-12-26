import type { Product } from '../features/catalog/shared'

// The send's check (POST /products/publication-readiness) in tests that are about something else: every asked card can go on every
// asked store. A card without an answer is "Durum Okunamadı" (publication-server-readiness.ts), so an empty list is no neutral answer.
export function everyCardReady(init?: { body?: unknown }) {
  const { productIds, connectionIds } = JSON.parse(String(init?.body ?? '{}')) as { productIds?: string[]; connectionIds?: string[] }
  const asked: Array<string | null> = productIds?.length ? productIds : [null]
  return { items: (connectionIds ?? []).flatMap(connectionId => asked.map(productId => ({ productId, connectionId, state: 'READY', gaps: [] }))) }
}

// The api is read when asked: test worlds behind a mocked api module import this file.
/** The bulk check's run with a send that takes every card. */
export const readyRun = (connectionIds: readonly string[]) => ({
  missingLists: new Map<string, unknown>(),
  product: Object.assign(async (productId: string) => (await import('../shared/api')).hubApi<Product>(`/products/${productId}`), noBatch),
  server: Object.assign(async (productId: string) => connectionIds.map(connectionId => ({ productId, connectionId, state: 'READY', gaps: [] })), noBatch)
})
const noBatch = { prefetch: () => undefined, stop: () => undefined }

/** POST /products/views out of a test world's GET /products/{id}: each asked card with its own variants, its siblings' apart. */
export async function productViews(init: { body?: unknown } | undefined, card: (productId: string) => unknown) {
  const { productIds } = JSON.parse(String(init?.body ?? '{}')) as { productIds: string[] }
  // A card that cannot be read is left out of the answer, as the server leaves out one it does not have.
  const cards = (await Promise.all(productIds.map(async id => { try { return await card(id) as Product } catch { return null } }))).filter(product => product !== null)
  const own = (product: Product, id: string) => product.variants.filter(variant => (variant.productId || product.id) === id)
  const siblings = new Map(cards.flatMap(product => (product.familyProductIds ?? []).filter(id => !productIds.includes(id)).map(id => [id, own(product, id)] as const)))
  return { items: cards.map(product => ({ ...product, variants: own(product, product.id) })), siblings: [...siblings].map(([productId, variants]) => ({ productId, variants })) }
}
