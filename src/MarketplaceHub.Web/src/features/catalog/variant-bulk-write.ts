import { ApiRequestError, hubApi } from '../../shared/api'
import { newIdempotencyKey } from '../../shared/idempotency'

// POST /variants/bulk-writes (VariantBulkWriteCommand, owner report 19 Dec 2026: one model's 511 panel prices over six
// marketplaces took 70 s in 11 requests): many variants' panel prices, stock counts and offer prices in one request, which
// the server writes in a few transactions. A row names a variant and what to write to it; every write keeps the rules,
// answers and marketplace sends of its single request (PATCH /variants/{id}/default-prices, PUT /inventory/{id}/on-hand,
// PATCH /channel-offers/{id}). Shared by Toplu Düzenleme's Kaydet and the filter-wide bulk price and stock actions.
export const variantBulkWritesPath = '/variants/bulk-writes'
// Rows and writes a request, the server's own limits (VariantBulkWriteService.MaxRows, MaxWrites): the longest answer (every
// write refused with its message) stays under the 1 MiB the server keeps for a resend under the same key. 500 variants with
// six marketplaces each (3.500 writes) are one request, about a second on a test database.
export const variantBulkRowLimit = 1000
export const variantBulkWriteLimit = 3500

export type BulkOfferWrite = { offerId: string; expectedVersion: number; command: unknown }
export type VariantBulkRow = {
  variantId: string
  // The panel's own Liste / Satış Fiyatı at the variant's version as loaded; a refused one skips the row's offers.
  panelPrice?: { expectedVersion: number; listPrice: number; salePrice: number } | null
  // The MAIN on-hand set against the on-hand the screen read (refused as STOCK_CHANGED when it moved meanwhile).
  stock?: { onHand: number; expectedOnHand: number; relative?: true } | null
  offers?: BulkOfferWrite[]
}
export type BulkWriteResult = { id: string; status: number; code?: string | null; message?: string | null; version?: number | null }
export type VariantBulkRowResult = { variantId: string; panelPrice?: BulkWriteResult | null; stock?: BulkWriteResult | null; offers?: BulkWriteResult[] | null }
// A row's answer, or the error its request failed with (every row of a request that failed as a whole gets it).
export type VariantBulkRowOutcome = { ok: true; result: VariantBulkRowResult } | { ok: false; error: unknown }

const writesOf = (row: VariantBulkRow) => (row.panelPrice ? 1 : 0) + (row.stock ? 1 : 0) + (row.offers?.length ?? 0)

// The rows in their order, cut into requests of at most variantBulkRowLimit rows and variantBulkWriteLimit writes.
export function variantBulkChunks<T extends VariantBulkRow>(rows: readonly T[]): T[][] {
  const chunks: T[][] = []
  let chunk: T[] = []
  let writes = 0
  for (const row of rows) {
    const size = writesOf(row)
    if (chunk.length && (chunk.length >= variantBulkRowLimit || writes + size > variantBulkWriteLimit)) { chunks.push(chunk); chunk = []; writes = 0 }
    chunk.push(row); writes += size
  }
  if (chunk.length) chunks.push(chunk)
  return chunks
}

// Sends the rows, one request after the other, and answers each row in its order. Each request has a key of its own, made
// here (review 15 Dec 2026): the client's own resends of that request after a proxy restart or a lost answer reuse it and
// get the first answer; the next save is a new request that really runs again what did not succeed (each write carries the
// version or on-hand it read, so one already applied is refused, never applied twice). An answer that is not the expected
// one (no body, no rows list, a shorter one) fails the rows it does not answer, in plain words.
export async function sendVariantBulkRows(rows: readonly VariantBulkRow[], reason: string, onProgress?: (done: number, total: number) => void): Promise<VariantBulkRowOutcome[]> {
  const outcomes: VariantBulkRowOutcome[] = []
  for (const chunk of variantBulkChunks(rows)) {
    try {
      const request = { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('variant-bulk-writes') }, body: JSON.stringify({ reason, rows: chunk }) }
      const answer = await hubApi<{ rows?: Array<VariantBulkRowResult | null> | null } | null | undefined>(variantBulkWritesPath, request)
      const answered = Array.isArray(answer?.rows) ? answer.rows : []
      chunk.forEach((_, index) => { const result = answered[index]; outcomes.push(result && typeof result === 'object' ? { ok: true, result } : { ok: false, error: undefined }) })
    } catch (error) {
      chunk.forEach(() => outcomes.push({ ok: false, error }))
    }
    onProgress?.(outcomes.length, rows.length)
  }
  return outcomes
}

// A refused write as the error its single request threw: the same message, status and code.
export function bulkWriteError(result: BulkWriteResult) {
  return new ApiRequestError(result.message || `İşlem tamamlanamadı (${result.code ?? result.status}).`, result.status, result.code ?? undefined)
}
