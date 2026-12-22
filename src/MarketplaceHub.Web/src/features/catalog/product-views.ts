import { hubApi } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { recordBatcher } from './record-batcher'
import type { Product } from './shared'

// Products as GET /products/{id} answers them, many in one request (POST /products/views): the bulk publish window reads its whole
// selection so instead of one request a record.
export const productViewsBatchSize = 25
export const productViewsRequestsAtOnce = 3

// Each card comes with its own variants; the model's are its cards' in the card's own order, a sibling's without their attributes.
export function wholeProducts({ items, siblings }: ApiAnswer<'postProductsViews'>): Map<string, Product> {
  const variants = new Map([...items.map(item => [item.id, item.variants] as const), ...siblings.map(item => [item.productId, item.variants] as const)])
  return new Map(items.map(item => [item.id, {
    ...item,
    variants: (item.familyProductIds ?? [item.id]).flatMap(id => (variants.get(id) ?? []).map(variant => id === item.id ? variant : { ...variant, attributes: null }))
  } as Product]))
}

export type ProductReader = ((productId: string) => Promise<Product>) & { prefetch: (productIds: readonly string[]) => void; stop: () => void; stopped: () => boolean }

/** One run's reads: each record once, whoever asks for it. */
export function productViewsReader(): ProductReader {
  const batcher = recordBatcher(async productIds => {
    const products = wholeProducts(await hubApi<ApiAnswer<'postProductsViews'>>('/products/views', { method: 'POST', read: true, body: JSON.stringify({ productIds }) }))
    return productId => products.get(productId) ?? null
  }, productViewsBatchSize, productViewsRequestsAtOnce)
  const known = new Map<string, Promise<Product>>()
  let stopped = false
  const read = (productId: string) => {
    const reading = known.get(productId) ?? batcher.ask(productId).then(product => { if (!product) throw new Error('Ürün bulunamadı.'); return product })
    known.set(productId, reading)
    return reading
  }
  return Object.assign(read, { prefetch: (productIds: readonly string[]) => { for (const id of productIds) void read(id).catch(() => undefined) }, stop: () => { stopped = true; batcher.stop() }, stopped: () => stopped })
}
