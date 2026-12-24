import { ApiRequestError, hubApi } from '../../shared/api'
import { newIdempotencyKey } from '../../shared/idempotency'
import { parseTrCount } from '../../shared/tr-number'
import { bulkWriteError, sendVariantBulkRows } from './variant-bulk-write'

// Stock edits never send a difference computed against a number the screen loaded earlier: the new on-hand value
// goes out as an absolute value together with the value it replaces, and the server refuses it (409 STOCK_CHANGED)
// when an order, a return or another tab changed the stock in the meantime.
// relative: onHand was counted as an amount added to or taken from expectedOnHand. The server then refuses it whenever the stock
// moved, also when it moved to that very number (5, take 1, an order sold 1: 4 is not "already done").
export type VariantStockSet = { variantId: string; sku: string; onHand: number; expectedOnHand: number; relative?: true }
// unanswered: no clear answer came back (a lost connection, a server error), so the stock may have been written all the same.
export type VariantStockFailure = { variantId: string; sku: string; message: string; stale: boolean; unanswered?: true }

export function setVariantOnHand(update: VariantStockSet, reason: string) {
  const sourceEventId = newIdempotencyKey()
  return hubApi(`/inventory/${update.variantId}/on-hand`, {
    method: 'PUT',
    headers: { 'Idempotency-Key': newIdempotencyKey() },
    body: JSON.stringify({ onHand: update.onHand, expectedOnHand: update.expectedOnHand, relative: update.relative, reason, sourceEventId })
  })
}

// '' and '  ' are "no value", not zero; anything else must be a whole, non-negative number.
export function parseStockInput(value: string | number): { kind: 'empty' } | { kind: 'invalid' } | { kind: 'value'; value: number } {
  // Read as Turkish (parseTrCount): "1.000" is 1000; "1e3", "0x10", "2,5" and "-1" are refused, never read as JavaScript
  // reads them (Number("1.000") is 1, Number("0x10") is 16).
  const text = String(value).trim()
  if (!text) return { kind: 'empty' }
  const count = parseTrCount(text)
  return count.ok ? { kind: 'value', value: count.value } : { kind: 'invalid' }
}

export function stockTarget(action: 'SET' | 'ADD' | 'SUBTRACT', amount: number, current: number) {
  return action === 'SET' ? amount : action === 'ADD' ? current + amount : current - amount
}

export function isStaleStockError(error: unknown) {
  return error instanceof ApiRequestError && (error.code === 'STOCK_CHANGED' || error.status === 409 || error.status === 412)
}

export function stockErrorMessage(error: unknown) {
  if (isStaleStockError(error)) return error instanceof Error && error.message ? error.message : 'Stok başka bir işlemle değişti; güncel değeri kontrol edip yeniden deneyin.'
  return error instanceof Error && error.message ? error.message : 'Stok kaydedilemedi.'
}

// The whole request was refused before anything ran (signed out, no permission, too many requests, a bad body): nothing was written.
// A timeout, a key whose first request is still running or whose answer was not kept, or a refusal of the client's own resend
// (the first attempt may have been written) tells nothing about the stock.
function requestRefused(error: unknown) {
  return error instanceof ApiRequestError && !error.resent && error.status >= 400 && error.status < 500 && error.status !== 408
    && !['IDEMPOTENCY_IN_PROGRESS', 'IDEMPOTENCY_RESULT_UNKNOWN', 'IDEMPOTENCY_RESPONSE_WITHHELD'].includes(error.code ?? '')
}

// The same writes as rows of the bulk write (POST /variants/bulk-writes): a thousand variants a request instead of one
// request each (owner report 19 Dec 2026), each row still the compare-and-set above, answered on its own.
export async function saveVariantStockSets(updates: VariantStockSet[], reason: string, onProgress?: (done: number, total: number) => void) {
  const changed = updates.filter(update => update.onHand !== update.expectedOnHand)
  const outcomes = await sendVariantBulkRows(changed.map(update => ({ variantId: update.variantId, stock: { onHand: update.onHand, expectedOnHand: update.expectedOnHand, relative: update.relative } })), reason, onProgress)
  const saved: VariantStockSet[] = []
  const failed: VariantStockFailure[] = []
  changed.forEach((update, index) => {
    const outcome = outcomes[index]
    const answer = outcome?.ok ? outcome.result.stock : undefined
    if (answer?.status === 200) { saved.push(update); return }
    const error = answer ? bulkWriteError(answer) : outcome && !outcome.ok ? outcome.error : undefined
    const unanswered = answer ? answer.status >= 500 : !requestRefused(error)
    failed.push({ variantId: update.variantId, sku: update.sku, message: stockErrorMessage(error), stale: !unanswered && isStaleStockError(error), ...(unanswered ? { unanswered } : {}) })
  })
  return { saved, failed }
}

// Runs every update even when some fail, so one stale or invalid row does not leave the rest unsaved.
export async function applyVariantStockSets(updates: VariantStockSet[], send: (update: VariantStockSet) => Promise<unknown>) {
  const saved: VariantStockSet[] = []
  const failed: VariantStockFailure[] = []
  for (const update of updates) {
    if (update.onHand === update.expectedOnHand) continue
    try {
      await send(update)
      saved.push(update)
    } catch (error) {
      failed.push({ variantId: update.variantId, sku: update.sku, message: stockErrorMessage(error), stale: isStaleStockError(error) })
    }
  }
  return { saved, failed }
}

// The confirmation's "how many units": the sum of the rises and of the falls over the drafts. A draft that is empty or not a
// number has no known difference and adds nothing; no difference at all gives ''.
export function stockDeltaText(drafts: Iterable<{ value: string; original: string }>) {
  let added = 0
  let removed = 0
  for (const draft of drafts) {
    const next = parseStockInput(draft.value)
    const before = parseStockInput(draft.original)
    if (next.kind !== 'value' || before.kind !== 'value') continue
    const diff = next.value - before.value
    if (diff > 0) added += diff; else removed -= diff
  }
  const units = (count: number) => count.toLocaleString('tr-TR')
  if (added && removed) return `${units(added)} adet eklenecek, ${units(removed)} adet azalacak`
  if (added) return `toplam ${units(added)} adet eklenecek`
  if (removed) return `toplam ${units(removed)} adet azalacak`
  return ''
}

// The tail of the confirmation line ("...değişecek" + this): only when stock is the sole kind of draft.
export function stockDeltaSuffix(drafts: Iterable<{ value: string; original: string }>, otherDraftCount: number) {
  const text = otherDraftCount ? '' : stockDeltaText(drafts)
  return text ? `: ${text}` : ''
}

export function bulkEditSummary(total: number, failures: Array<{ sku: string; message: string }>) {
  const succeeded = total - failures.length
  if (!failures.length) return `${total} varyant başarıyla güncellendi.`
  const details = failures.slice(0, 3).map(failure => `${failure.sku}: ${failure.message}`).join('; ')
  const more = failures.length > 3 ? ` (+${failures.length - 3} varyant daha)` : ''
  return `${succeeded} varyant güncellendi, ${failures.length} varyant güncellenemedi. ${details}${more}`
}
