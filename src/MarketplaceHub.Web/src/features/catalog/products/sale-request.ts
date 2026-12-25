// Ürünler › "Satışa Aç / Satışa Kapat" on one marketplace (owner, 16 Dec 2026): what the platform marks of the table say and offer.
// The question, the bulk window and the result are in sale-flow-text.ts, loaded with ProductSaleFlow when the owner presses one. The
// panel product's own Satışa Aç / Satışa Kapat (bulk-status-run.ts) is another action: it changes the card for every marketplace.
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { dative, locative } from '../../../shared/job-outcome'
import { formatDate, formatIstanbul } from '../../../shared/format-date'
import type { ProductPlatformStatus } from '../shared'

export type SalePreview = ApiAnswer<'postProductsSaleStatusPreview'>
export type SaleStore = SalePreview['connections'][number]
export type SaleRequest = NonNullable<ProductPlatformStatus['saleRequest']>

// A model's colour cards each carry the request; the row says the one that still needs saying (the list disagrees, then being
// checked, then not reported), the latest of them.
const outcomeOrder = ['DIFFERENT', 'CHECKING', 'UNREPORTED']
export function openSaleRequest(statuses: readonly ProductPlatformStatus[], platformCode: string): SaleRequest | null {
  const open = statuses.filter(status => status.platformCode?.trim().toUpperCase() === platformCode).flatMap(status => status.saleRequest ? [status.saleRequest] : [])
  return open.sort((left, right) => outcomeOrder.indexOf(left.outcome) - outcomeOrder.indexOf(right.outcome) || right.requestedAt.localeCompare(left.requestedAt))[0] ?? null
}

/** "Satışa açma istendi (16.12.2026 12:05), kontrol ediliyor": beside the state the marketplace lists, never in place of it. */
export function saleRequestLine(platform: string, request: SaleRequest): string {
  const at = `${formatDate(request.requestedAt)} ${formatIstanbul(request.requestedAt, { hour: '2-digit', minute: '2-digit' })}`
  const opening = request.request === 'ON_SALE'
  const asked = `Satışa ${opening ? 'açma' : 'kapatma'} istendi (${at})`
  if (request.outcome === 'CHECKING') return `${asked}, kontrol ediliyor`
  return request.outcome === 'DIFFERENT' ? `${asked}; ${platform} hâlâ ${opening ? 'satışa kapalı' : 'satışta'} gösteriyor` : `${asked}; ${platform} yeni durumu bildirmedi`
}

export type SaleChoices = { open: boolean; close: boolean; reason?: string }
export type SaleCounts = { matched: number; onSale: number; offSale: number; offSaleStockZero?: number; missing?: number; unlinked?: number; /** Of the unlinked ones, those Eşleştirmeyi Dene cut. */ notHeld?: number }
// Who cut the links: the owner's own Bağlantıyı Kopar, or Eşleştirmeyi Dene because the marketplace did not hold them.
function cutReason(platform: string, unlinked: number, notHeld: number) {
  if (notHeld >= unlinked) return 'Pazaryerinde bulunamadı, bağlantı koparıldı.'
  return notHeld ? `Bazı varyantların ${platform} bağlantısını sen kopardın; ötekiler orada bulunamadı.` : `Bu ürünün ${platform} bağlantısını sen kopardın.`
}

/**
 * What the menu offers: only what can change something, both while some variants differ or are unknown. A variant closed only for a
 * stock of 0 is open as far as the switch goes (the owner's rule of 6 Nov 2026, the server's SaleStatusPlatform.SwitchState): opening
 * it changes nothing, closing it does.
 */
export function saleChoices(platform: string, counts: SaleCounts, sellable: boolean): SaleChoices {
  if (counts.matched <= 0) return { open: false, close: false, reason: counts.missing ? `Varyantlar ${locative(platform)} bulunamadığı için satış durumu değiştirilemez.`
    : counts.unlinked ? cutReason(platform, counts.unlinked, counts.notHeld ?? 0) : `Bu ürün ${dative(platform)} bağlı değil.` }
  const stockZero = Math.min(counts.offSaleStockZero ?? 0, counts.offSale)
  const open = counts.onSale + stockZero < counts.matched
  return { open: open && sellable, close: counts.offSale - stockZero < counts.matched, reason: open && !sellable ? 'Panelde satışta değil; burada açmak için önce panelde satışa açın.' : undefined }
}
