// The two requests of opening and closing for sale on one marketplace (SaleStatusEndpoints).
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { sendWindowRequest } from '../../../shared/idempotency'
import type { SalePreview, SaleStore } from './sale-request'

export type QueuedSale = { jobId: string; store: SaleStore; label: string }

export const readSalePreview = (productIds: readonly string[], signal?: AbortSignal) =>
  hubApi<SalePreview>('/products/sale-status/preview', { method: 'POST', body: JSON.stringify({ productIds }), signal })

/** One store's request. windowId: one opening of the question, so a second press of the same button is the same request. */
export function requestSale(productIds: readonly string[], store: SaleStore, close: boolean, windowId: string) {
  const body = JSON.stringify({ productIds, connectionId: store.connectionId, close })
  return sendWindowRequest('sale-status', windowId, body, key => hubApi<ApiAnswer<'postProductsSaleStatus'>>('/products/sale-status', { method: 'POST', headers: { 'Idempotency-Key': key }, body }))
}
