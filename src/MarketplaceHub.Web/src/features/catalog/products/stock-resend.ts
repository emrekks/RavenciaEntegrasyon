// Ürünler › "Stoğu Pazaryerlerine Yeniden Gönder" (owner, 30 Nov 2026): what the confirmation window shows before
// anything is sent (POST /products/stock-resend/preview) and how each marketplace's job reads afterwards (GET /jobs/{id}
// and its send-log summary). Text and arithmetic only; the window (StockResendDialog) reads no state of its own here.
import type { ApiAnswer } from '../../../shared/api/api-answer'

export type StockResendPreview = ApiAnswer<'postProductsStockResendPreview'>
export type StockResendConnection = StockResendPreview['connections'][number]
export type StockResendRow = StockResendConnection['variants'][number]
export type StockResendQueued = ApiAnswer<'postProductsStockResend'>

export const stockResendMenuLabel = 'Pazaryerine Gönder'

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
const modeKey = 'ravencia.stockResend.mode'
export function rememberedStockResendMode(): StockResendMode {
  try { return localStorage.getItem(modeKey) === 'price' ? 'price' : 'stock' } catch { return 'stock' }
}
export function rememberStockResendMode(mode: StockResendMode) {
  try { localStorage.setItem(modeKey, mode) } catch { /* no storage: the choice is not kept */ }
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
