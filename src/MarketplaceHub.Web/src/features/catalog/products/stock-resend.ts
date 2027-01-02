// Ürünler › "Stok ve Fiyatı Gönder" (owner, 30 Nov 2026; renamed and given three choices 18 Dec 2026): what the
// confirmation window shows before anything is sent (POST /products/stock-resend/preview) and how each marketplace's job
// reads afterwards (GET /jobs/{id} and its send-log summary). Text and arithmetic only; the window (StockResendDialog) reads
// no state of its own here.
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { knownPlatformName } from '../../../shared/platform-names'

export type StockResendPreview = ApiAnswer<'postProductsStockResendPreview'>
export type StockResendConnection = StockResendPreview['connections'][number]
export type StockResendRow = StockResendConnection['variants'][number]
export type StockResendQueued = ApiAnswer<'postProductsStockResend'>

export const stockResendMenuLabel = 'Stok ve Fiyatı Gönder'

const count = (value: number) => value.toLocaleString('tr-TR')

// "Ne Gönderilsin?" (owner, 18 Dec 2026: "İster tek stok, ister fiyat, ister ikisi de"): the stock, the price in force, or
// both. Only Trendyol takes a price without its stock; elsewhere "Fiyat" sends the panel stock with it and the window says so.
export type StockResendMode = 'stock' | 'price' | 'both'
export const stockResendModes: ReadonlyArray<[StockResendMode, string]> = [['stock', 'Stok'], ['price', 'Fiyat'], ['both', 'Stok ve Fiyat']]
export const stockResendModeLabel = (mode: StockResendMode) => mode === 'both' ? 'Stok ve Fiyat' : mode === 'price' ? 'Fiyat' : 'Stok'
/** The kind the request names (StockResendKinds on the server). */
export const stockResendKind = (mode: StockResendMode) => mode === 'both' ? 'STOCK_AND_PRICE' : mode === 'price' ? 'PRICE' : 'STOCK'

/** Which pairs of columns a marketplace's table shows: what its lines carry for the chosen kind (the server says so). */
export function connectionPairs(connection: Pick<StockResendConnection, 'writesStock' | 'writesPrice'>): { stock: boolean; price: boolean } {
  return { stock: connection.writesStock !== false, price: connection.writesPrice === true }
}

// ---- "Pazaryerinde Şu An → Gönderilecek" (owner, 18 Dec 2026: "panelden gidecek → pazaryerindeki rakam değişimi") ----

// One pair of a row: what the marketplace is last known to hold against what goes. none: nothing of this kind goes on the
// row (it does not go, or goes without it); unknown: the marketplace's value was never read or confirmed, never assumed.
export type PairKind = 'none' | 'unknown' | 'same' | 'changed'
export type PairChange = { kind: PairKind; known: number | null; next: number | null; percent: number }
const none: PairChange = { kind: 'none', known: null, next: null, percent: 0 }

function pair(next: number | null | undefined, known: number | null | undefined): PairChange {
  if (next == null) return none
  if (known == null) return { kind: 'unknown', known: null, next, percent: 0 }
  if (known === next) return { kind: 'same', known, next, percent: 0 }
  return { kind: 'changed', known, next, percent: known > 0 ? (next - known) / known * 100 : 0 }
}

export function rowStockChange(row: Pick<StockResendRow, 'state' | 'quantity' | 'marketQuantity'>): PairChange {
  return row.state === 'SEND' ? pair(row.quantity, row.marketQuantity) : none
}

export function rowPriceChange(row: Pick<StockResendRow, 'state' | 'salePrice' | 'marketSalePrice'>): PairChange {
  return row.state === 'SEND' ? pair(row.salePrice, row.marketSalePrice) : none
}

// One formatter each, not one a row: the window goes over thousands of rows at every tick.
const lira = new Intl.NumberFormat('tr-TR', { style: 'currency', currency: 'TRY' })
const readAt = new Intl.DateTimeFormat('tr-TR', { timeZone: 'Europe/Istanbul', day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })

/** A price as the window shows it: "1.250,00 ₺", or "—" when none goes or none is known. */
export function priceText(value: number | null | undefined): string {
  return value == null ? '—' : lira.format(value)
}
export const stockText = (value: number | null | undefined) => value == null ? '—' : `${count(value)} adet`

/** The Durum of one pair: "Değişecek: 3 → 1", "Aynı (1)", "Bilinmiyor → 1"; empty when nothing of it goes. */
export function pairStateText(change: PairChange, format: (value: number) => string = count): string {
  if (change.kind === 'none' || change.next == null) return ''
  if (change.kind === 'unknown') return `Bilinmiyor → ${format(change.next)}`
  if (change.kind === 'same') return `Aynı (${format(change.next)})`
  return `Değişecek: ${format(change.known!)} → ${format(change.next)}`
}

/** The date under a "Pazaryerinde Şu An" value: "18.12.2026 00:23". */
export function knownAtText(at: string | null | undefined): string {
  return at ? readAt.format(new Date(at)) : ''
}

const sourceNames: Record<string, string> = { SEND: 'Pazaryerinin onayladığı son gönderim', READ: 'Gece okuması', COMPARISON: 'Pazaryeri Karşılaştırması' }
/** Where a "Pazaryerinde Şu An" value comes from, for its tooltip. */
export function knownSourceText(source: string | null | undefined, at: string | null | undefined): string {
  if (!source || !at) return 'Pazaryerindeki değer hiç okunmadı ya da onaylanmadı; bilinmiyor.'
  return `${sourceNames[source] ?? 'Okunan değer'}, ${knownAtText(at)}`
}

/** What the row says when it does not go. */
export function rowOffText(row: Pick<StockResendRow, 'state'>): string {
  return row.state === 'NOT_LINKED' ? 'Bağlı Değil' : 'Gönderilmez'
}

/** Whether the row changes (or may change: unknown) on a shown pair: the "Yalnız Değişecekler" filter. */
export function rowChanges(row: StockResendRow, pairs: { stock: boolean; price: boolean }): boolean {
  const kinds = [pairs.stock ? rowStockChange(row).kind : 'none', pairs.price ? rowPriceChange(row).kind : 'none']
  return kinds.some(kind => kind === 'changed' || kind === 'unknown')
}

/** One row's single Durum badge (owner, 18 Dec 2026): what changes on it, "Aynı", "Bilinmiyor" or why it does not go. */
export type RowVerdictKind = 'changed' | 'unknown' | 'same' | 'off'
export type RowVerdict = { kind: RowVerdictKind; label: string }
export function rowVerdict(row: StockResendRow, pairs: { stock: boolean; price: boolean }): RowVerdict {
  if (row.state !== 'SEND') return { kind: 'off', label: rowOffText(row) }
  const kinds = [pairs.stock ? rowStockChange(row).kind : 'none', pairs.price ? rowPriceChange(row).kind : 'none']
  if (kinds.every(kind => kind === 'none')) return { kind: 'off', label: 'Gönderilmez' }
  const stock = kinds[0] === 'changed'
  const price = kinds[1] === 'changed'
  if (stock || price) return { kind: 'changed', label: stock && price ? 'Stok ve Fiyat Değişecek' : stock ? 'Stok Değişecek' : 'Fiyat Değişecek' }
  if (kinds.includes('unknown')) return { kind: 'unknown', label: 'Bilinmiyor' }
  return { kind: 'same', label: 'Aynı' }
}

const verdictOrder: Record<RowVerdictKind, number> = { changed: 0, unknown: 1, same: 2, off: 3 }

const bySku = new Intl.Collator('tr', { numeric: true })
/** The rows of one marketplace: all, only those that change, and/or only those whose panel stock (after safety stock) is 0.
 *  Order: changing rows, unknown ones, same ones, the ones that do not go; by SKU inside each group. */
export function stockResendRows(connection: StockResendConnection, filter: { changesOnly?: boolean; zeroOnly?: boolean } = {}): StockResendRow[] {
  const pairs = connectionPairs(connection)
  return connection.variants
    .filter(row => (!filter.zeroOnly || row.available === 0) && (!filter.changesOnly || rowChanges(row, pairs)))
    .map(row => ({ row, rank: verdictOrder[rowVerdict(row, pairs).kind] }))
    .sort((a, b) => a.rank - b.rank || bySku.compare(a.row.sku, b.row.sku))
    .map(item => item.row)
}

/** The reading time the table states once: the time most of its known values share ("Gece okuması, 18.12.2026 00:51"). A cell read at another time carries a clock. */
export function readingBasis(rows: readonly StockResendRow[], pairs: { stock: boolean; price: boolean }): { key: string; text: string } | null {
  const seen = new Map<string, { n: number; source: string | null | undefined }>()
  const add = (value: number | null | undefined, at: string | null | undefined, source: string | null | undefined) => {
    if (value == null || !at) return
    const key = knownAtText(at)
    const entry = seen.get(key) ?? { n: 0, source }
    entry.n += 1
    seen.set(key, entry)
  }
  for (const row of rows) {
    if (pairs.stock) add(row.marketQuantity, row.marketQuantityAt, row.marketQuantitySource)
    if (pairs.price) add(row.marketSalePrice, row.marketPriceAt, row.marketPriceSource)
  }
  let best: [string, { n: number; source: string | null | undefined }] | null = null
  for (const entry of seen) if (!best || entry[1].n > best[1].n) best = entry
  if (!best) return null
  return { key: best[0], text: `${best[1].source ? sourceNames[best[1].source] ?? 'Okunan değer' : 'Okunan değer'}, ${best[0]}` }
}

/** The block above a PTT AVM table that names the cards the owner did not select but that go with the PTT AVM product. */
export function rideAlongTitle(storeName: string): string {
  return `Seçmediğiniz şu kartlar da aynı ${storeName} ürününde olduğu için gönderilecek:`
}

/** "MZ-DS: 6 adet, 450,00 ₺; MZ-DM: 6 adet, 450,00 ₺" */
export function rideAlongVariantsText(rows: ReadonlyArray<Pick<StockResendRow, 'sku' | 'quantity' | 'salePrice'>>): string {
  return rows.map(row => `${row.sku}: ${[row.quantity == null ? null : stockText(row.quantity), row.salePrice == null ? null : priceText(row.salePrice)].filter(Boolean).join(', ')}`).join('; ')
}

export const sendableConnections = (preview: StockResendPreview) => preview.connections.filter(connection => connection.eligible && connection.sendCount > 0)

// The marketplaces the window sends to: the eligible ones with something to send that the owner left ticked.
export const chosenConnections = (preview: StockResendPreview, excluded: ReadonlySet<string>) => sendableConnections(preview).filter(connection => !excluded.has(connection.connectionId))

/** "Fiyat": the line under "Ne Gönderilsin?" naming the ticked stores that take the price only with the panel stock; '' when none. */
export function priceWithStockText(connections: readonly StockResendConnection[]): string {
  const names = [...new Set(connections.filter(connection => connection.writesStock !== false).map(connection => knownPlatformName(connection.platformCode) ?? connection.displayName))]
  if (!names.length) return ''
  const list = names.length < 2 ? names[0] : `${names.slice(0, -1).join(', ')} ve ${names[names.length - 1]}`
  return `${list} fiyatı stokla birlikte alır; ${names.length < 2 ? 'bu mağazaya' : 'bu mağazalara'} paneldeki güncel stok da gider.`
}

// Review of 15 Dec 2026 (deploy overlap): an API that does not know the choice ignores it and would send the stock to every
// eligible marketplace. Gönder opens only when the preview answer proves the server read the request: it echoes the kind
// (an older API sends none), and every ticked marketplace is one the answer holds as open.
export const serverBehindMessage = 'Sunucu güncelleniyor, birazdan yeniden deneyin.'
export function previewAnswersChoice(preview: StockResendPreview, mode: StockResendMode, tickedIds: readonly string[]): boolean {
  const echoed: unknown = preview.kind
  if (echoed !== stockResendKind(mode)) return false
  const open = new Set(sendableConnections(preview).map(connection => connection.connectionId))
  return tickedIds.every(id => open.has(id))
}

// ---- The line above Gönder: how many rows actually change (owner, 16 and 18 Dec 2026) ----

export type ChangeSummary = { sent: number; changed: number; unknown: number; maxUp: number; maxDown: number; big: boolean }
export const bigPriceChangeMessage = 'Büyük fiyat değişikliği var: göndermeden önce satırları kontrol edin.'
// A drop of more than half or a rise of more than double is called out (a warning, the send stays open).
const bigDropPercent = 50
const bigRisePercent = 100

const rowsOf = (connections: readonly StockResendConnection[]) => connections.flatMap(connection => [...connection.variants, ...(connection.rideAlong ?? []).flatMap(card => card.variants)])

function summarize(changes: PairChange[]): ChangeSummary {
  const summary = { sent: 0, changed: 0, unknown: 0, maxUp: 0, maxDown: 0, big: false }
  for (const change of changes) {
    if (change.kind === 'none') continue
    summary.sent += 1
    if (change.kind === 'unknown') summary.unknown += 1
    if (change.kind !== 'changed') continue
    summary.changed += 1
    summary.maxUp = Math.max(summary.maxUp, change.percent)
    summary.maxDown = Math.max(summary.maxDown, -change.percent)
  }
  summary.big = summary.maxDown > bigDropPercent || summary.maxUp > bigRisePercent
  return summary
}

/** The stock rows of the given marketplaces (those that write the stock), counted once per marketplace. */
export const stockChangeSummary = (connections: readonly StockResendConnection[]) =>
  summarize(rowsOf(connections.filter(connection => connectionPairs(connection).stock)).map(rowStockChange))
/** The price rows of the given marketplaces (those that write the price). */
export const priceChangeSummary = (connections: readonly StockResendConnection[]) =>
  summarize(rowsOf(connections.filter(connection => connectionPairs(connection).price)).map(rowPriceChange))

const percentText = (value: number) => value < 0.1 ? '%0,1’den az' : `%${value.toLocaleString('tr-TR', { maximumFractionDigits: value < 10 ? 1 : 0 })}`

/** ["3 satırda stok değişecek", "2 satırın stoğu bilinmiyor"]; empty when no line carries a stock. */
export function stockChangeParts(summary: ChangeSummary): string[] {
  if (!summary.sent) return []
  const parts = [summary.changed ? `${count(summary.changed)} satırda stok değişecek` : 'Değişecek stok yok']
  if (summary.unknown) parts.push(`${count(summary.unknown)} satırın stoğu bilinmiyor`)
  return parts
}

/** ["5 satırda fiyat değişecek", "en büyük artış %12", "en büyük düşüş %90", "2 satırın fiyatı bilinmiyor"]. */
export function priceChangeParts(summary: ChangeSummary): string[] {
  if (!summary.sent) return ['Fiyat gönderilecek satır yok.']
  const parts = [summary.changed ? `${count(summary.changed)} satırda fiyat değişecek` : 'Değişecek fiyat yok']
  if (summary.maxUp > 0) parts.push(`en büyük artış ${percentText(summary.maxUp)}`)
  if (summary.maxDown > 0) parts.push(`en büyük düşüş ${percentText(summary.maxDown)}`)
  if (summary.unknown) parts.push(`${count(summary.unknown)} satırın fiyatı bilinmiyor`)
  return parts
}

/** The facts above Gönder: the stock part, then the price part when a price goes (prices null when none does). */
export function sendChangeParts(stock: ChangeSummary, prices: ChangeSummary | null): string[] {
  return [...stockChangeParts(stock), ...(prices ? priceChangeParts(prices) : [])]
}

/** The primary button: what goes, to how many marketplaces, how many lines. */
export function sendButtonText(preview: StockResendPreview, excluded: ReadonlySet<string> = new Set(), mode: StockResendMode = 'stock'): string {
  const targets = chosenConnections(preview, excluded)
  const lines = targets.reduce((sum, connection) => sum + connection.sendCount, 0)
  if (!sendableConnections(preview).length) return 'Gönderilecek Satır Yok'
  const what = mode === 'both' ? 'Stok ve Fiyatı' : mode === 'price' ? 'Fiyatı' : 'Stoğu'
  return targets.length ? `${what} Gönder (${count(targets.length)} pazaryeri, ${count(lines)} satır)` : 'Pazaryeri Seçin'
}

// The plain line before Gönder: "12 renk kartı, 96 varyant, Stok ve Fiyat, 6 pazaryeri".
export function sendSummary(preview: Pick<StockResendPreview, 'cardCount' | 'variantCount'>, mode: StockResendMode, marketplaces: number): string {
  return `${count(preview.cardCount)} renk kartı, ${count(preview.variantCount)} varyant, ${stockResendModeLabel(mode)}, ${count(marketplaces)} pazaryeri`
}

export function previewSummary(preview: Pick<StockResendPreview, 'modelCount' | 'cardCount' | 'variantCount'>): string {
  return `${count(preview.modelCount)} model, ${count(preview.cardCount)} renk kartı, ${count(preview.variantCount)} varyant`
}

export type StockResendJobCounts = { applied?: number | null; unchanged?: number | null; rejected?: number | null; uncertain?: number | null; pending?: number | null; superseded?: number | null }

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
 * applied (a value it already held counts as applied), refused, or left unknown (no answer for the line). A line the
 * marketplace took while its stock or price changed again in the panel is applied too; the newer value goes by itself only where the automatic price and stock writes are on, and the label says so.
 */
export function stockResendJobResult(status: string, errorCode: string | null | undefined, errorSummary: string | null | undefined, counts: StockResendJobCounts | null | undefined): StockResendJobResult {
  const applied = (counts?.applied ?? 0) + (counts?.unchanged ?? 0) + (counts?.superseded ?? 0)
  const rejected = counts?.rejected ?? 0
  const unknown = counts?.uncertain ?? 0
  const base = { applied, rejected, unknown }
  const normalized = status.trim().toUpperCase()
  const why = errorSummary?.trim().replace(/\.$/u, '')
  const newer = counts?.superseded ? `; ${count(counts.superseded)} satırda stok ya da fiyat yeniden değişti; yeni değer, otomatik gönderim açıksa kendiliğinden gider` : ''
  if (normalized === 'SUCCEEDED') return { ...base, state: rejected || unknown ? 'partial' : 'done', label: `${rejected || unknown ? 'Kısmen uygulandı' : 'Uygulandı'}${newer}`, settled: true }
  if (normalized === 'MANUAL_REVIEW') return { ...base, state: 'review', label: why ? `İnceleme bekliyor — ${why}` : 'İnceleme bekliyor', settled: true }
  if (normalized === 'BLOCKED' || normalized === 'DEAD') return { ...base, state: 'failed', label: why ? `Gönderilemedi — ${why}` : 'Gönderilemedi', settled: true }
  if (normalized === 'CANCELLED') return { ...base, state: 'failed', label: 'Durduruldu; gönderilmedi', settled: true }
  if ((errorCode ?? '').toUpperCase() === 'ORDER_READ_PENDING') return { ...base, state: 'waiting', label: 'Sipariş okuması bekleniyor; araya düşen sipariş önce stoktan düşülecek', settled: false }
  if ((errorCode ?? '').toUpperCase() === 'PRICE_INVENTORY_BATCH_PENDING') return { ...base, state: 'running', label: 'Gönderildi; pazaryerinin cevabı bekleniyor', settled: false }
  return { ...base, state: 'running', label: normalized === 'PENDING' ? 'Sırada' : 'Gönderiliyor', settled: false }
}

/** The toast after every job settled: one line per marketplace. */
export function stockResendOutcomeLines(results: ReadonlyArray<{ name: string; result: StockResendJobResult }>): string[] {
  return results.map(({ name, result }) => `${name}: ${result.label}; uygulandı ${count(result.applied)}, reddedildi ${count(result.rejected)}, belirsiz ${count(result.unknown)}.`)
}
