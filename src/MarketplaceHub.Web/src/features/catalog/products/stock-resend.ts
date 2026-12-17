// Ürünler › "Stoğu Pazaryerlerine Yeniden Gönder" (owner, 30 Nov 2026): what the confirmation window shows before
// anything is sent (POST /products/stock-resend/preview) and how each marketplace's job reads afterwards (GET /jobs/{id}
// and its send-log summary). Text and arithmetic only; the window (StockResendDialog) reads no state of its own here.
import type { ApiAnswer } from '../../../shared/api/api-answer'

export type StockResendPreview = ApiAnswer<'postProductsStockResendPreview'>
export type StockResendConnection = StockResendPreview['connections'][number]
export type StockResendRow = StockResendConnection['variants'][number]
export type StockResendQueued = ApiAnswer<'postProductsStockResend'>

export const stockResendMenuLabel = 'Zorla Yeniden Gönder'

const count = (value: number) => value.toLocaleString('tr-TR')

/** The rows of one marketplace, or only those whose panel stock (after safety stock) is 0. */
export function stockResendRows(connection: StockResendConnection, zeroOnly: boolean): StockResendRow[] {
  return zeroOnly ? connection.variants.filter(row => row.available === 0) : connection.variants
}

/** "3 adet · 30.11.2026 14:05", or "hiç gönderilmedi" when the marketplace never confirmed a stock for it. */
export function lastSentText(row: Pick<StockResendRow, 'lastSentQuantity' | 'lastSentAt'>): string {
  if (!row.lastSentAt) return 'hiç gönderilmedi'
  const at = new Date(row.lastSentAt).toLocaleString('tr-TR', { timeZone: 'Europe/Istanbul', day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })
  return row.lastSentQuantity == null ? at : `${count(row.lastSentQuantity)} adet · ${at}`
}

/** What the row's state column says. */
export function rowStateText(row: Pick<StockResendRow, 'state' | 'reason' | 'quantity'>): string {
  // A sent line without a quantity: the marketplace keeps that stock itself (n11depom), the price alone goes.
  if (row.state === 'SEND' && row.quantity == null) return 'Yalnız fiyat gönderilecek'
  if (row.state === 'SEND') return `${count(row.quantity ?? 0)} adet gönderilecek`
  if (row.state === 'NOT_LINKED') return 'Bağlı değil'
  return 'Gönderilmez'
}

/** A price as the window shows it: "1.250,00 ₺", or "—" when none goes or none is known. */
export function priceText(value: number | null | undefined): string {
  return value == null ? '—' : value.toLocaleString('tr-TR', { style: 'currency', currency: 'TRY' })
}

/** The block above a PTT AVM table that names the cards the owner did not select but that go with the PTT AVM product. */
export function rideAlongTitle(storeName: string): string {
  return `Seçmediğiniz şu kartlar da aynı ${storeName} ürününde olduğu için gönderilecek:`
}

/** "MZ-DS 6 adet · 450,00 ₺, MZ-DM 6 adet · 450,00 ₺" */
export function rideAlongVariantsText(rows: ReadonlyArray<Pick<StockResendRow, 'sku' | 'quantity' | 'salePrice'>>): string {
  return rows.map(row => `${row.sku} ${count(row.quantity ?? 0)} adet${row.salePrice == null ? '' : ` · ${priceText(row.salePrice)}`}`).join(', ')
}

export const sendableConnections = (preview: StockResendPreview) => preview.connections.filter(connection => connection.eligible && connection.sendCount > 0)

/** The primary button: how many marketplaces and lines go. */
// "Ne Gönderilsin?" (owner, 15 Dec 2026): the stock alone, or the stock with the price in force. There is no price alone:
// n11, Pazarama and PTT AVM take price and stock together, and Trendyol cannot be forced with the price only.
export type StockResendMode = 'stock' | 'price'
export const stockResendModes: ReadonlyArray<[StockResendMode, string]> = [['stock', 'Stok'], ['price', 'Stok ve Fiyat']]
export const stockResendModeLabel = (mode: StockResendMode) => mode === 'price' ? 'Stok ve Fiyat' : 'Stok'

// Review of 15 Dec 2026 (deploy overlap): an API that does not know "Stok ve Fiyat" and the marketplace choice ignores
// both fields and would send the stock to every eligible marketplace. Gönder opens only when the preview answer proves
// the server read the request: it echoes the choice (an older API sends no includePrice at all; the marketplace choice
// came with the same API), and every ticked marketplace is one the answer holds as open.
export const serverBehindMessage = 'Sunucu güncelleniyor, birazdan yeniden deneyin.'
export function previewAnswersChoice(preview: StockResendPreview, mode: StockResendMode, tickedIds: readonly string[]): boolean {
  const echoed: unknown = preview.includePrice
  if (echoed !== (mode === 'price')) return false
  const open = new Set(sendableConnections(preview).map(connection => connection.connectionId))
  return tickedIds.every(id => open.has(id))
}

// "Stok ve Fiyat" writes prices on live marketplaces: before Gönder the window says how the prices that go differ from the
// ones each marketplace last confirmed. A line counts per marketplace; a line with no confirmed price is a first price.
// A line carries two prices, the sale and the list price; both are written and confirmed together
// (PriceInventorySendPolicy.RecordSent), so the line changes when either differs from its confirmed one, as the send's
// own comparison reads it (MatchesLastSent). A list price never confirmed beside a confirmed sale price is not known to
// differ and is not counted as a change.
export type PriceFieldChange = { kind: 'none' | 'first' | 'same' | 'changed'; percent: number }
export type PriceChange = { kind: PriceFieldChange['kind']; sale: PriceFieldChange; list: PriceFieldChange }
export type PricedRow = Pick<StockResendRow, 'state' | 'salePrice' | 'lastSentSalePrice'> & Partial<Pick<StockResendRow, 'listPrice' | 'lastSentListPrice'>>
const noPriceChange: PriceFieldChange = { kind: 'none', percent: 0 }
function priceFieldChange(next: number | null | undefined, last: number | null | undefined): PriceFieldChange {
  if (next == null) return noPriceChange
  if (last == null || last <= 0) return { kind: 'first', percent: 0 }
  return next === last ? { kind: 'same', percent: 0 } : { kind: 'changed', percent: (next - last) / last * 100 }
}
export function rowPriceChange(row: PricedRow): PriceChange {
  if (row.state !== 'SEND' || row.salePrice == null) return { kind: 'none', sale: noPriceChange, list: noPriceChange }
  const sale = priceFieldChange(row.salePrice, row.lastSentSalePrice)
  const list = priceFieldChange(row.listPrice, row.lastSentListPrice)
  return { kind: sale.kind === 'first' ? 'first' : sale.kind === 'changed' || list.kind === 'changed' ? 'changed' : 'same', sale, list }
}

/** Whether the row's price cells name the list price under the sale price: it is another amount, or it changes. */
export function rowShowsListPrice(row: PricedRow): boolean {
  if (row.state !== 'SEND' || row.salePrice == null || row.listPrice == null) return false
  return row.listPrice !== row.salePrice || rowPriceChange(row).list.kind === 'changed'
}
export const listPriceText = (value: number | null | undefined) => `Liste ${priceText(value)}`

export type PriceChangeSummary = { priced: number; changed: number; first: number; maxUp: number; maxDown: number; big: boolean }
export const bigPriceChangeMessage = 'Büyük fiyat değişikliği var: göndermeden önce satırları kontrol edin.'
// A drop of more than half or a rise of more than double is called out (a warning, the send stays open).
const bigDropPercent = 50
const bigRisePercent = 100

export function priceChangeSummary(connections: readonly StockResendConnection[]): PriceChangeSummary {
  const summary = { priced: 0, changed: 0, first: 0, maxUp: 0, maxDown: 0, big: false }
  const rows = connections.flatMap(connection => [...connection.variants, ...(connection.rideAlong ?? []).flatMap(card => card.variants)])
  for (const row of rows) {
    const change = rowPriceChange(row)
    if (change.kind === 'none') continue
    summary.priced += 1
    if (change.kind === 'first') summary.first += 1
    if (change.kind !== 'changed') continue
    summary.changed += 1
    for (const field of [change.sale, change.list]) {
      if (field.kind !== 'changed') continue
      summary.maxUp = Math.max(summary.maxUp, field.percent)
      summary.maxDown = Math.max(summary.maxDown, -field.percent)
    }
  }
  summary.big = summary.maxDown > bigDropPercent || summary.maxUp > bigRisePercent
  return summary
}

const percentText = (value: number) => value < 0.1 ? '%0,1’den az' : `%${value.toLocaleString('tr-TR', { maximumFractionDigits: value < 10 ? 1 : 0 })}`

/** The price part of the line above Gönder, one entry per fact: ["128 fiyat değişiyor", "en büyük artış %12", "en büyük düşüş %90", "3 ilk fiyat"]. */
export function priceChangeParts(summary: PriceChangeSummary): string[] {
  if (!summary.priced) return ['Fiyat gönderilecek satır yok.']
  const parts = [summary.changed ? `${count(summary.changed)} fiyat değişiyor` : 'Değişen fiyat yok']
  if (summary.maxUp > 0) parts.push(`en büyük artış ${percentText(summary.maxUp)}`)
  if (summary.maxDown > 0) parts.push(`en büyük düşüş ${percentText(summary.maxDown)}`)
  if (summary.first) parts.push(`${count(summary.first)} ilk fiyat`)
  return parts
}

// The same line counts the stock (owner, 16 Dec 2026): a row's "Gönderilecek" against its "Son Gönderilen". A line counts
// per marketplace, as a price does. A stock the marketplace never confirmed ("hiç gönderilmedi") is a first stock, as a
// price never confirmed is a first price; a line sent before whose quantity is not on record is unknown: it is neither a
// change nor a first stock and is left out of the text. A line that does not go, or goes with its price alone
// (quantity null), has no stock to compare. Text only: nothing here decides what is sent.
export type StockChange = 'none' | 'first' | 'unknown' | 'same' | 'changed'
export type StockedRow = Pick<StockResendRow, 'state' | 'quantity' | 'lastSentQuantity' | 'lastSentAt'>
export function rowStockChange(row: StockedRow): StockChange {
  if (row.state !== 'SEND' || row.quantity == null) return 'none'
  if (row.lastSentQuantity == null) return row.lastSentAt ? 'unknown' : 'first'
  return row.quantity === row.lastSentQuantity ? 'same' : 'changed'
}

export type StockChangeSummary = { stocked: number; changed: number; first: number }
export function stockChangeSummary(connections: readonly StockResendConnection[]): StockChangeSummary {
  const summary = { stocked: 0, changed: 0, first: 0 }
  const rows = connections.flatMap(connection => [...connection.variants, ...(connection.rideAlong ?? []).flatMap(card => card.variants)])
  for (const row of rows) {
    const change = rowStockChange(row)
    if (change === 'none') continue
    summary.stocked += 1
    if (change === 'changed') summary.changed += 1
    if (change === 'first') summary.first += 1
  }
  return summary
}

/** The stock part, one entry per fact: ["12 satırda stok değişiyor", "3 ilk stok"]; empty when no line carries a stock. */
export function stockChangeParts(summary: StockChangeSummary): string[] {
  if (!summary.stocked) return []
  const parts = [summary.changed ? `${count(summary.changed)} satırda stok değişiyor` : 'Değişen stok yok']
  if (summary.first) parts.push(`${count(summary.first)} ilk stok`)
  return parts
}

/** The facts above Gönder: the stock part, then the price part when the price goes too (prices null on Stok). The window lays them side by side. */
export function sendChangeParts(stock: StockChangeSummary, prices: PriceChangeSummary | null): string[] {
  return [...stockChangeParts(stock), ...(prices ? priceChangeParts(prices) : [])]
}

// The marketplaces the window sends to: the eligible ones with something to send that the owner left ticked.
export const chosenConnections = (preview: StockResendPreview, excluded: ReadonlySet<string>) => sendableConnections(preview).filter(connection => !excluded.has(connection.connectionId))

export function sendButtonText(preview: StockResendPreview, excluded: ReadonlySet<string> = new Set(), mode: StockResendMode = 'stock'): string {
  const targets = chosenConnections(preview, excluded)
  const lines = targets.reduce((sum, connection) => sum + connection.sendCount, 0)
  if (!sendableConnections(preview).length) return 'Gönderilecek Stok Yok'
  return targets.length ? `${mode === 'price' ? 'Stok ve Fiyatı' : 'Stoğu'} Gönder (${count(targets.length)} pazaryeri, ${count(lines)} satır)` : 'Pazaryeri Seçin'
}

// The plain line before Gönder: "12 ürün · 96 varyant · Stok ve Fiyat · 6 pazaryeri".
export function sendSummary(preview: Pick<StockResendPreview, 'cardCount' | 'variantCount'>, mode: StockResendMode, marketplaces: number): string {
  return `${count(preview.cardCount)} ürün · ${count(preview.variantCount)} varyant · ${stockResendModeLabel(mode)} · ${count(marketplaces)} pazaryeri`
}

export function previewSummary(preview: Pick<StockResendPreview, 'modelCount' | 'cardCount' | 'variantCount'>): string {
  return `${count(preview.modelCount)} model · ${count(preview.cardCount)} renk kartı · ${count(preview.variantCount)} varyant`
}

export type StockResendJobCounts = { applied?: number | null; unchanged?: number | null; rejected?: number | null; uncertain?: number | null; pending?: number | null }

export type StockResendJobResult = {
  state: 'running' | 'waiting' | 'done' | 'partial' | 'failed' | 'review'
  label: string
  applied: number
  rejected: number
  unknown: number
  settled: boolean
}

/**
 * One marketplace's job as the window shows it once Gönder was pressed: its state and how many lines the marketplace
 * applied (a value it already held counts as applied), refused, or left unknown (no answer for the line).
 */
export function stockResendJobResult(status: string, errorCode: string | null | undefined, errorSummary: string | null | undefined, counts: StockResendJobCounts | null | undefined): StockResendJobResult {
  const applied = (counts?.applied ?? 0) + (counts?.unchanged ?? 0)
  const rejected = counts?.rejected ?? 0
  const unknown = counts?.uncertain ?? 0
  const base = { applied, rejected, unknown }
  const normalized = status.trim().toUpperCase()
  const why = errorSummary?.trim().replace(/\.$/u, '')
  if (normalized === 'SUCCEEDED') return { ...base, state: rejected || unknown ? 'partial' : 'done', label: rejected || unknown ? 'Kısmen uygulandı' : 'Uygulandı', settled: true }
  if (normalized === 'MANUAL_REVIEW') return { ...base, state: 'review', label: why ? `İnceleme bekliyor — ${why}` : 'İnceleme bekliyor', settled: true }
  if (normalized === 'BLOCKED' || normalized === 'DEAD') return { ...base, state: 'failed', label: why ? `Gönderilemedi — ${why}` : 'Gönderilemedi', settled: true }
  if (normalized === 'CANCELLED') return { ...base, state: 'failed', label: 'Durduruldu; gönderilmedi', settled: true }
  if ((errorCode ?? '').toUpperCase() === 'ORDER_READ_PENDING') return { ...base, state: 'waiting', label: 'Sipariş okuması bekleniyor; araya düşen sipariş önce stoktan düşülecek', settled: false }
  if ((errorCode ?? '').toUpperCase() === 'PRICE_INVENTORY_BATCH_PENDING') return { ...base, state: 'running', label: 'Gönderildi; pazaryerinin cevabı bekleniyor', settled: false }
  return { ...base, state: 'running', label: normalized === 'PENDING' ? 'Sırada' : 'Gönderiliyor', settled: false }
}

/** The toast after every job settled: one line per marketplace. */
export function stockResendOutcomeLines(results: ReadonlyArray<{ name: string; result: StockResendJobResult }>): string[] {
  return results.map(({ name, result }) => `${name}: ${result.label} · uygulandı ${count(result.applied)}, reddedildi ${count(result.rejected)}, belirsiz ${count(result.unknown)}.`)
}
