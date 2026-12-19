import { useRef } from 'react'
import { hubApi } from '../../../shared/api'
import { sendWithVersionedIdempotencyKey } from '../../../shared/idempotency'
import { isStaleStockError } from '../variant-stock-set'
import { bulkWriteError, sendVariantBulkRows, type BulkWriteResult, type VariantBulkRow } from '../variant-bulk-write'
import { inlinePrices, PANEL_PRICE_CHOICE, panelFollowerWrites, panelPriceTarget, quickPriceBody, quickPriceTarget, type QuickPriceColumn } from '../quick-price-edit'
import type { Variant } from '../shared'

// The price drafts of one Toplu Düzenleme Kaydet. Each draft is a cell: the panel price and the offers of the marketplaces
// that follow it, or one marketplace's own offer. Owner report 15 Dec 2026: 24 sale prices over six marketplaces were 162
// requests one after another (16 s), then 50 cells a request; owner report 19 Dec 2026: 511 panel prices were still 11
// requests and 70 s, every write its own transaction on the server. Now the cells go as rows of the bulk write
// (POST /variants/bulk-writes, variant-bulk-write.ts), up to a thousand a request, which the server writes in a few
// transactions with every write's own rules and answer, in this order; a new offer (no offer yet on that marketplace) is
// still created by its own request, in its place in the order. What is written, the checks made here first and the
// messages of a refused cell are the ones the window had when each write was its own request.
export const quickPriceReason = 'Hızlı varyant fiyat düzenleme'

type PriceTexts = { list: string; sale: string }
export type PriceCellResult = { ok: true } | { ok: false; message: string; stale: boolean }
export type PriceCellDraft = {
  column: QuickPriceColumn; channels: ReadonlyArray<QuickPriceColumn>; switched: Readonly<Record<string, boolean>>; variant: Variant; connectionCount: number
  list: string; sale: string; loaded?: PriceTexts; offerCreateKey: string
}

type OfferPriceWrite = { offerId: string; expectedVersion: number; command: ReturnType<typeof quickPriceBody> }
// A cell as a row of the bulk write: the variant, its panel price (none for a marketplace's own cell) and the offers it writes.
export type PriceWriteCell = VariantBulkRow & { offers: OfferPriceWrite[] }
type CellResult = { panelPrice?: BulkWriteResult | null; offers?: BulkWriteResult[] | null }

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
    return { kind: 'panel', followers, cell: { variantId: target.variantId, panelPrice: { expectedVersion: target.version, listPrice: prices.listPrice, salePrice: prices.salePrice }, offers } }
  }
  // A marketplace cell is editable only while its "Özel Fiyat" is ticked: the price is stored as its own.
  const body = quickPriceBody(target, variant, prices, quickPriceReason, false)
  if (target.kind === 'update') return { kind: 'offer', cell: { variantId: variant.id, panelPrice: null, offers: [{ offerId: target.offerId, expectedVersion: target.offerVersion, command: body }] } }
  return { kind: 'create', send: () => sendWithVersionedIdempotencyKey(offerCreateKey, key => hubApi('/channel-offers', { method: 'POST', headers: { 'Idempotency-Key': key }, body: JSON.stringify(body) })) }
}

const refused = (error: unknown): PriceCellResult => ({ ok: false, message: `kaydedilmedi: ${error instanceof Error ? error.message : 'beklenmeyen hata.'}`, stale: isStaleStockError(error) })

function cellOutcome(planned: Extract<PlannedCell, { kind: 'panel' | 'offer' }>, answer: CellResult): PriceCellResult {
  if (planned.kind === 'offer') {
    const offer = answer.offers?.[0]
    return offer && offer.status === 200 ? { ok: true } : refused(offer ? bulkWriteError(offer) : undefined)
  }
  if (answer.panelPrice && answer.panelPrice.status !== 200) return refused(bulkWriteError(answer.panelPrice))
  const failures: Array<{ message: string; stale: boolean }> = []
  let sent = 0
  for (const follower of planned.followers) {
    if (!follower.sent) { failures.push({ message: `${follower.label} fiyatı: ${follower.reason}`, stale: false }); continue }
    const result = answer.offers?.[sent++]
    if (result && result.status === 200) continue
    const error = result ? bulkWriteError(result) : undefined
    failures.push({ message: `${follower.label} fiyatı: ${error?.message ?? 'kaydedilmedi'}`, stale: isStaleStockError(error) })
  }
  return failures.length ? { ok: false, message: `panel fiyatı kaydedildi; ${failures.map(failure => failure.message).join('; ')}`, stale: failures.some(failure => failure.stale) } : { ok: true }
}

// Sends the cells' writes as rows of the bulk write (sendVariantBulkRows: a key of its own a request, made for this Kaydet,
// so a resend of a lost answer replays it and the next Kaydet really runs again what did not succeed). A request that fails
// as a whole fails each of its cells; an answer that is not the expected one (no body, no rows list, a shorter one) fails
// the cells it does not answer in the same plain words, never with the browser's own error text.
async function sendCells(planned: ReadonlyArray<Extract<PlannedCell, { kind: 'panel' | 'offer' }>>, onProgress?: (done: number, total: number) => void): Promise<PriceCellResult[]> {
  const outcomes = await sendVariantBulkRows(planned.map(item => item.cell), quickPriceReason, onProgress)
  return planned.map((item, index) => { const outcome = outcomes[index]; return outcome?.ok ? cellOutcome(item, outcome.result) : refused(outcome?.error) })
}

// Writes every draft in its order and answers each, as the window answered them one request at a time. onProgress: the cells
// of the bulk requests written so far (the filter-wide price change shows it).
export async function savePriceCells(drafts: ReadonlyArray<PriceCellDraft>, onProgress?: (done: number, total: number) => void): Promise<PriceCellResult[]> {
  const planned = drafts.map(planPriceCell)
  const results: PriceCellResult[] = new Array(planned.length)
  let pending: number[] = []
  const flush = async () => {
    if (!pending.length) return
    const indexes = pending; pending = []
    const outcomes = await sendCells(indexes.map(index => planned[index] as Extract<PlannedCell, { kind: 'panel' | 'offer' }>), onProgress)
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
