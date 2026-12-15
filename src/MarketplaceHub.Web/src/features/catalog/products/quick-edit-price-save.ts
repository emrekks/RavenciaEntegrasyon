import { useRef } from 'react'
import { ApiRequestError, hubApi } from '../../../shared/api'
import { newIdempotencyKey, sendWithVersionedIdempotencyKey } from '../../../shared/idempotency'
import { isStaleStockError } from '../variant-stock-set'
import { inlinePrices, PANEL_PRICE_CHOICE, panelFollowerWrites, panelPriceTarget, quickPriceBody, quickPriceTarget, type QuickPriceColumn } from '../quick-price-edit'
import type { Variant } from '../shared'

// The price drafts of one Toplu Düzenleme Kaydet, written in one request (owner report 15 Dec 2026: 24 sale prices over
// six marketplaces were 162 requests one after another, about 16 s on live). Each draft is a cell: the panel price and
// the offers of the marketplaces that follow it, or one marketplace's own offer. The server runs every write as its
// single request did (POST /variants/price-writes), in this order, and answers each; a new offer (no offer yet on that
// marketplace) is still created by its own request, in its place in the order. What is written, the checks made here
// first and the messages of a refused cell are the ones the window had when each write was its own request.
export const priceWritesPath = '/variants/price-writes'
// Cells per request: a request stays well inside the 90-second write limit of the panel's client.
export const priceWritesCellLimit = 50
export const quickPriceReason = 'Hızlı varyant fiyat düzenleme'

type PriceTexts = { list: string; sale: string }
export type PriceCellResult = { ok: true } | { ok: false; message: string; stale: boolean }
export type PriceCellDraft = {
  column: QuickPriceColumn; channels: ReadonlyArray<QuickPriceColumn>; switched: Readonly<Record<string, boolean>>; variant: Variant; connectionCount: number
  list: string; sale: string; loaded?: PriceTexts; offerCreateKey: string
}

type VariantPriceWrite = { variantId: string; expectedVersion: number; listPrice: number; salePrice: number; reason: string }
type OfferPriceWrite = { offerId: string; expectedVersion: number; command: ReturnType<typeof quickPriceBody> }
export type PriceWriteCell = { variantPrice: VariantPriceWrite | null; offers: OfferPriceWrite[] }
type WriteResult = { id: string; status: number; code?: string | null; message?: string | null; version?: number | null }
type CellResult = { variantPrice?: WriteResult | null; offers?: WriteResult[] | null }

// A panel cell's followers in their order: each either sent (its place among the cell's offers) or refused here.
type Follower = { label: string; sent: true } | { label: string; sent: false; reason: string }
type PlannedCell =
  | { kind: 'done'; result: PriceCellResult }
  | { kind: 'panel'; cell: PriceWriteCell; followers: Follower[] }
  | { kind: 'offer'; cell: PriceWriteCell }
  | { kind: 'create'; send: () => Promise<unknown> }

// What one draft writes, decided before anything is sent, by the rules the window has always used.
export function planPriceCell({ column, channels, switched, variant, connectionCount, list, sale, loaded, offerCreateKey }: PriceCellDraft): PlannedCell {
  const isPanel = column.id === PANEL_PRICE_CHOICE
  const target = isPanel ? panelPriceTarget(variant) : quickPriceTarget(variant, column.id, connectionCount)
  if (target.kind === 'blocked') return { kind: 'done', result: { ok: false, message: target.reason, stale: false } }
  const prices = inlinePrices(column.takesListPrice ? list : sale, sale, loaded && (column.takesListPrice ? loaded : { list: loaded.sale, sale: loaded.sale }))
  if (!prices.ok) return { kind: 'done', result: { ok: false, message: prices.message, stale: false } }
  if (target.kind === 'panel') {
    const offers: OfferPriceWrite[] = []
    const followers: Follower[] = []
    // The panel price goes to the marketplaces that follow it (no "Özel Fiyat"): each existing offer of the variant there,
    // at the version loaded, through the same channel offer update as a marketplace's own cell.
    for (const write of panelFollowerWrites(variant, channels, prices, switched)) {
      if (write.kind === 'blocked') { followers.push({ label: write.column.label, sent: false, reason: write.reason }); continue }
      const command = quickPriceBody({ kind: 'update', offerId: write.offerId, offerVersion: write.offerVersion, offer: write.offer }, variant, { listPrice: write.listPrice, salePrice: write.salePrice }, quickPriceReason, true)
      offers.push({ offerId: write.offerId, expectedVersion: write.offerVersion, command })
      followers.push({ label: write.column.label, sent: true })
    }
    return { kind: 'panel', followers, cell: { variantPrice: { variantId: target.variantId, expectedVersion: target.version, listPrice: prices.listPrice, salePrice: prices.salePrice, reason: quickPriceReason }, offers } }
  }
  // A marketplace cell is editable only while its "Özel Fiyat" is ticked: the price is stored as its own.
  const body = quickPriceBody(target, variant, prices, quickPriceReason, false)
  if (target.kind === 'update') return { kind: 'offer', cell: { variantPrice: null, offers: [{ offerId: target.offerId, expectedVersion: target.offerVersion, command: body }] } }
  return { kind: 'create', send: () => sendWithVersionedIdempotencyKey(offerCreateKey, key => hubApi('/channel-offers', { method: 'POST', headers: { 'Idempotency-Key': key }, body: JSON.stringify(body) })) }
}

// A refused write as the error its single request threw: the same message, status and code.
function writeError(result: WriteResult) {
  return new ApiRequestError(result.message || `İşlem tamamlanamadı (${result.code ?? result.status}).`, result.status, result.code ?? undefined)
}

const refused = (error: unknown): PriceCellResult => ({ ok: false, message: `kaydedilmedi: ${error instanceof Error ? error.message : 'beklenmeyen hata.'}`, stale: isStaleStockError(error) })

function cellOutcome(planned: Extract<PlannedCell, { kind: 'panel' | 'offer' }>, answer: CellResult): PriceCellResult {
  if (planned.kind === 'offer') {
    const offer = answer.offers?.[0]
    return offer && offer.status === 200 ? { ok: true } : refused(offer ? writeError(offer) : undefined)
  }
  if (answer.variantPrice && answer.variantPrice.status !== 200) return refused(writeError(answer.variantPrice))
  const failures: Array<{ message: string; stale: boolean }> = []
  let sent = 0
  for (const follower of planned.followers) {
    if (!follower.sent) { failures.push({ message: `${follower.label} fiyatı: ${follower.reason}`, stale: false }); continue }
    const result = answer.offers?.[sent++]
    if (result && result.status === 200) continue
    const error = result ? writeError(result) : undefined
    failures.push({ message: `${follower.label} fiyatı: ${error?.message ?? 'kaydedilmedi'}`, stale: isStaleStockError(error) })
  }
  return failures.length ? { ok: false, message: `panel fiyatı kaydedildi; ${failures.map(failure => failure.message).join('; ')}`, stale: failures.some(failure => failure.stale) } : { ok: true }
}

// Sends the cells' writes in one request per priceWritesCellLimit cells. Each request has a key of its own, made for this
// Kaydet (review 15 Dec 2026): the client's own resends of that request after a proxy restart or a lost answer reuse it
// (fetchThroughRestart) and get the first answer; the next Kaydet is a new request that really runs again what did not
// succeed. A key kept across presses would replay an answer holding a failed write (an unexpected 500 inside a batch
// answered 200) for a day. Running a write again is safe: each carries the version it read, so one already applied is
// refused as changed meanwhile (412/409), never applied twice. A request that fails as a whole fails each of its cells.
// An answer that is not the expected one (200 with no body, no `cells` list, or a shorter one) is a failed request for the
// cells it does not answer, in the same plain words: never the browser's own error text ("Cannot read properties of undefined").
async function sendCells(planned: ReadonlyArray<Extract<PlannedCell, { kind: 'panel' | 'offer' }>>): Promise<PriceCellResult[]> {
  const outcomes: PriceCellResult[] = []
  for (let start = 0; start < planned.length; start += priceWritesCellLimit) {
    const chunk = planned.slice(start, start + priceWritesCellLimit)
    const body = JSON.stringify({ cells: chunk.map(item => item.cell) })
    try {
      const answer = await hubApi<{ cells?: Array<CellResult | null> | null } | null | undefined>(priceWritesPath, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('quick-edit-prices') }, body })
      const cells = Array.isArray(answer?.cells) ? answer.cells : []
      outcomes.push(...chunk.map((item, index) => { const cell = cells[index]; return cell && typeof cell === 'object' ? cellOutcome(item, cell) : refused(undefined) }))
    } catch (error) {
      chunk.forEach(() => outcomes.push(refused(error)))
    }
  }
  return outcomes
}

// Writes every draft in its order and answers each, as the window answered them one request at a time.
export async function savePriceCells(drafts: ReadonlyArray<PriceCellDraft>): Promise<PriceCellResult[]> {
  const planned = drafts.map(planPriceCell)
  const results: PriceCellResult[] = new Array(planned.length)
  let pending: number[] = []
  const flush = async () => {
    if (!pending.length) return
    const indexes = pending; pending = []
    const outcomes = await sendCells(indexes.map(index => planned[index] as Extract<PlannedCell, { kind: 'panel' | 'offer' }>))
    indexes.forEach((index, at) => { results[index] = outcomes[at] })
  }
  for (const [index, item] of planned.entries()) {
    if (item.kind === 'done') { results[index] = item.result; continue }
    if (item.kind !== 'create') { pending.push(index); continue }
    await flush()
    try { await item.send(); results[index] = { ok: true } } catch (error) { results[index] = refused(error) }
  }
  await flush()
  return results
}

// The window's cells saved in their order, each handed back with its answer.
export async function savePriceCellsFor<T extends { draft: PriceCellDraft }>(cells: ReadonlyArray<T>): Promise<Array<T & { result: PriceCellResult }>> {
  const results = await savePriceCells(cells.map(cell => cell.draft))
  return cells.map((cell, index) => ({ ...cell, result: results[index] }))
}

// One Kaydet at a time: a second click before the first one's state is drawn starts nothing (its price request has a key of its own).
export function useSaveOnce() {
  const busy = useRef(false)
  return { start: () => busy.current ? false : (busy.current = true), end: () => { busy.current = false } }
}
