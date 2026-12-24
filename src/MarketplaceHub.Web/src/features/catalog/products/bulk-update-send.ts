// Ürünler › Ürün Bilgilerini Güncelle's send in bulk (POST /products/bulk-update-jobs, owner 19 Dec 2026): the window's jobs go
// up to bulkUpdateChunkSize a request instead of one request a card and store (a filter of a thousand cards on six stores was some
// twelve thousand requests, past the 1,800 a minute the server takes from one network). Each item is answered as its single request
// was (POST /products/{id}/update-jobs, /products/{id}/connections/{connectionId}/price-inventory-sync-jobs): its job, or its refusal.
import { hubApi } from '../../../shared/api'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { mapWithConcurrency } from '../product-editor/product-media-save'
import type { ProductUpdateSkippedVariant } from '../product-publication-submit'
import type { BulkUpdateRequest } from './bulk-platform-update'

export const bulkUpdateChunkSize = 50
// Two requests at a time: each runs its items one after another on the server.
const chunkConcurrency = 2
export const bulkUpdatePath = '/products/bulk-update-jobs'

type ItemAnswer = { status?: number; code?: string | null; message?: string | null; jobId?: string | null; skippedVariants?: ProductUpdateSkippedVariant[] | null; leftOutValues?: string[] | null; held?: { message: string; fields: string[] } | null }
export type BulkUpdateOutcome =
  | { request: BulkUpdateRequest; ok: true; jobId: string | null; skippedVariants: ProductUpdateSkippedVariant[]; leftOutValues: string[]; held?: { message: string; fields: string[] } }
  | { request: BulkUpdateRequest; ok: false; message: string }

const failedText = 'Güncelleme işi oluşturulamadı.'

// One job as the bulk request names it.
export function bulkUpdateItem(request: BulkUpdateRequest) {
  return request.kind === 'product'
    ? { productId: request.productId, connectionId: request.connectionId, kind: 'PRODUCT', fields: request.fields, sendGroupId: request.sendGroupId }
    : { productId: request.productId, connectionId: request.connectionId, kind: 'PRICE_INVENTORY', price: request.price, stock: request.stock }
}

// Sends every job in its order and answers each, as the window answered them one request at a time. A request that fails as a
// whole fails each of its jobs; an answer that is not the expected one fails the jobs it does not answer, in the same plain words.
// headers: the send's correlation id (X-Correlation-ID), the same on every request, so İşlem Takibi lists the send as one.
export async function sendBulkUpdates(requests: readonly BulkUpdateRequest[], headers: Record<string, string>, onProgress?: (done: number, total: number) => void): Promise<BulkUpdateOutcome[]> {
  const outcomes: BulkUpdateOutcome[] = new Array(requests.length)
  const starts = Array.from({ length: Math.ceil(requests.length / bulkUpdateChunkSize) }, (_, index) => index * bulkUpdateChunkSize)
  let done = 0
  await mapWithConcurrency(starts, chunkConcurrency, async start => {
    const chunk = requests.slice(start, start + bulkUpdateChunkSize)
    try {
      const answer = await hubApi<{ items?: ItemAnswer[] | null } | null | undefined>(bulkUpdatePath, {
        method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('bulk-update'), ...headers }, body: JSON.stringify({ items: chunk.map(bulkUpdateItem) })
      })
      const items = Array.isArray(answer?.items) ? answer.items : []
      chunk.forEach((request, at) => {
        const item = items[at]
        outcomes[start + at] = item && typeof item === 'object' && typeof item.status === 'number' && item.status >= 200 && item.status < 300
          ? { request, ok: true, jobId: item.jobId ?? null, skippedVariants: item.skippedVariants ?? [], leftOutValues: item.leftOutValues ?? [], ...(item.held ? { held: item.held } : {}) }
          : { request, ok: false, message: item?.message?.trim() || failedText }
      })
    } catch (error) {
      chunk.forEach((request, at) => { outcomes[start + at] = { request, ok: false, message: error instanceof Error && error.message ? error.message : failedText } })
    }
    done += chunk.length
    onProgress?.(done, requests.length)
  })
  return outcomes
}
