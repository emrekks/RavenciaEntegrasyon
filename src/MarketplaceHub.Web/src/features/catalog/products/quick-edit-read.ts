import { hubApi } from '../../../shared/api'
import { productViewsReader } from '../product-views'
import type { Product } from '../shared'
import { productFamilyKey } from './product-family-key'
import { loadQuickEditProducts } from './quick-edit-products'

// Models per request and requests at once: the server reads a request's models one after another, so small requests side by side end soonest.
const modelsPerRequest = 6
const requestsAtOnce = 6

/** The quick edit window's cards as the server has them now. One model is read by its id; several go together (33 models were 33 requests, at
 * the opening and again after every Kaydet). A model the shared read did not answer is asked for by its own id, so one failure never costs the others. */
export function readQuickEditCards(ids: readonly string[], signal: AbortSignal, pageCopyOf: (id: string) => Product | undefined): Promise<Product[]> {
  const familyOf = (id: string) => productFamilyKey(pageCopyOf(id), id)
  const alone = (id: string) => hubApi<Product>(`/products/${id}`, { cache: 'no-store', signal })
  if (new Set(ids.map(familyOf)).size < 2) return loadQuickEditProducts(ids, alone, pageCopyOf, familyOf)
  const together = productViewsReader(modelsPerRequest, requestsAtOnce)
  signal.addEventListener('abort', together.stop, { once: true })
  return loadQuickEditProducts(ids, id => together(id).catch(error => { if (signal.aborted) throw error; return alone(id) }), pageCopyOf, familyOf, ids.length)
}
