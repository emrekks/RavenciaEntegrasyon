import type { ApiAnswer } from '../../shared/api/api-answer'
import { hubApi } from '../../shared/api'
import { newIdempotencyKey } from '../../shared/idempotency'
import { invoiceDueText } from './invoice-due-text'
import { isDeliveredInvoiceInReview } from './invoice-workspace-status'
import { fullyCancelledNoInvoiceStatus, fullyReturnedNoInvoiceStatus, statusLabel } from '../../shared/status-labels'
import { notificationError, notificationLinks, type NotificationContext } from '../../shared/notifications'
import { type InvoiceGlyphKind } from '../../shared/ui/invoice-state-glyph'
import { adjustmentRequiredCode, invoiceFailureReasonFor } from './invoice-failure-reasons'
import { formatDate, fromDateTimeLocal } from '../../shared/format-date'
import { adjustmentRequiredStatus, manualDeliveryResendsLink, type SaleReturnScope } from './invoice-copy'
import { personName } from '../../shared/person-name'

// Platforms whose invoice state is kept by hand (the API server's ManualInvoiceStatusPlatforms): Shopify has no invoice
// of its own; N11, PttAVM and Pazarama report only invoices sent through their API, not ones uploaded in their panel.
export const manualInvoiceStatusPlatforms = new Set(['SHOPIFY', 'N11', 'PTTAVM', 'PAZARAMA'])

type InvoiceWorkspaceAnswer = ApiAnswer<'getInvoiceWorkspacePage'>
// CONTRACT: the API declares saleReturnScope as a string; InvoiceWorkspaceReader.WorkspaceSaleReturn writes FULL or PARTIAL.
export type InvoiceWorkspace = Omit<InvoiceWorkspaceAnswer['items'][number], 'saleReturnScope'> & { saleReturnScope: SaleReturnScope | null }
export type InvoiceWorkspacePage = Omit<InvoiceWorkspaceAnswer, 'items'> & { items: InvoiceWorkspace[] }
export type InvoiceDetail = ApiAnswer<'getInvoicesById'>
export type Connection = ApiAnswer<'getConnections'>['items'][number]
export type InvoiceNoticeKind = 'success' | 'error' | 'info' | 'warning' | 'pending'
// The order an invoice notice is about, with its marketplace and store; a failure keeps the server's code.
export function invoiceOrderContext(item: Pick<InvoiceWorkspace, 'orderNumber' | 'platformCode' | 'marketplaceConnectionId'>, title: string, operation: string, reason?: unknown): NotificationContext {
  return {
    title,
    operation,
    platformCode: item.platformCode,
    connectionId: item.marketplaceConnectionId ?? undefined,
    code: reason === undefined ? undefined : notificationError(reason, '').code,
    subject: { kind: 'order', id: item.orderNumber, label: `#${item.orderNumber}`, href: notificationLinks.order(item.orderNumber) }
  }
}
export const invoiceCreationDisabledHelp = 'Fatura oluşturmak için Entegrasyonlar > bu bağlantı ayarlarından “Fatura oluşturma” seçeneğini açın.'

export function displayInvoiceOrderNumber(value: string) { return `#${value.trim().replace(/^#+/, '') || '—'}` }

export function invoiceCustomerDisplayName(item: Pick<InvoiceWorkspace, 'customerName' | 'cargoTrackingNumber'>) {
  const name = item.customerName.trim()
  const trackingNumber = item.cargoTrackingNumber?.trim()
  if (!trackingNumber || !name.toLocaleLowerCase('tr-TR').endsWith(trackingNumber.toLocaleLowerCase('tr-TR'))) return personName(name) || '—'
  return personName(name.slice(0, -trackingNumber.length).replace(/[\s·,;:-]+$/u, '').trim()) || '—'
}
export function manualInvoiceDeliveryLabel(status: string | null) {
  switch (status) {
    case 'CONFIRMED': return 'Pazaryerinde doğrulandı'
    case 'QUEUED': return 'Platforma iletim sırada'
    case 'STARTED': return 'Platforma iletiliyor'
    case 'UNKNOWN': return 'Sonuç doğrulanıyor'
    case 'MANUAL_REVIEW': return 'İnceleme gerekli'
    case 'RETRYABLE_FAILURE': return 'Güvenli tekrar bekliyor'
    case 'FAILED': return 'İletim başarısız'
    default: return 'Henüz iletilmedi'
  }
}
export function manualInvoiceDeliveryActionLabel(status: string | null, platformCode?: string | null, orderCancelled = false) {
  if (status && manualDeliveryResendsLink(platformCode) && !orderCancelled) return 'Kontrol Et ve Tekrar İlet'
  if (status === 'UNKNOWN' || status === 'STARTED') return 'Sonucu Denetle'
  if (status === 'MANUAL_REVIEW') return 'Pazaryeri Durumunu Denetle'
  if (status) return 'Kontrol Et ve Tekrar İlet'
  return 'Platforma İlet'
}

export async function uploadManualInvoiceDocument(item: InvoiceWorkspace, file: File | null, invoiceUrl: string, invoiceNumber: string, issuedAt: string) {
  if (file && file.size > 10 * 1024 * 1024) throw new Error('Fatura dosyası en fazla 10 MB olabilir.')
  if (file && !/\.pdf$/i.test(file.name)) throw new Error('Yalnız PDF dosyası yükleyebilirsiniz.')
  if (Boolean(file) === Boolean(invoiceUrl.trim())) throw new Error('PDF dosyası veya HTTPS fatura bağlantısından yalnızca birini girin.')
  if (!issuedAt) throw new Error('Fatura tarihi gereklidir.')
  const form = new FormData()
  form.append('orderId', item.orderId)
  form.append('invoiceUrl', invoiceUrl.trim())
  form.append('invoiceNumber', invoiceNumber.trim())
  form.append('issuedAt', fromDateTimeLocal(issuedAt))
  if (file) form.append('file', file)
  await hubApi('/invoice-workspace/manual-documents', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(`manual-invoice-document:${item.orderId}`) }, body: form })
}
export const interactiveRowTargets = 'button, a, input, select, textarea, label, .invoice-order-number'
export function isPhoneViewport() { return window.matchMedia('(max-width: 760px)').matches }
export function requiresInvoiceAction(item: InvoiceWorkspace) { return item.canCreateInvoice || item.invoiceStatus === 'FATURA_REDDEDILDI' }
// Detail line under the status rings of the table (proposal M): how long it has waited, which invoice it got. The carrier is not repeated here; the Kargo column shows it.
export function orderRingDetail(item: InvoiceWorkspace, kind: InvoiceGlyphKind) {
  if (kind === 'packing') return 'Paketleniyor'
  if (kind === 'done') return item.deliveredAt ? `Teslim: ${formatDate(item.deliveredAt)}` : undefined
  if (kind === 'cancelled') return 'Sipariş kapandı'
  return undefined
}
/** Why a failed row failed: a row in correction reads the correction reason of its document type, whatever code it carries. */
export function invoiceRowFailureReason(item: Pick<InvoiceWorkspace, 'invoiceStatus' | 'invoiceErrorCode' | 'invoiceType'>) {
  return invoiceFailureReasonFor(item.invoiceStatus === adjustmentRequiredStatus ? adjustmentRequiredCode : item.invoiceErrorCode, item.invoiceType)
}
export function invoiceRingDetail(item: InvoiceWorkspace, kind: InvoiceGlyphKind, failed: boolean) {
  if (failed) return invoiceRowFailureReason(item)
  if (kind === 'waiting') return item.invoiceDueAt ? invoiceDueText(item.invoiceDueAt).text : undefined
  if (kind === 'sending') return 'Yanıt bekleniyor'
  // The invoice exists while it waits for the review, so its number stays in the row.
  if (kind === 'done' || isDeliveredInvoiceInReview(item)) return item.invoiceNumber || item.manualInvoiceNumber || 'Pazaryerinde'
  if (kind === 'cancelled') return item.invoiceStatus === fullyReturnedNoInvoiceStatus ? 'Tüm Ürünler İade Edildi' : item.invoiceStatus === fullyCancelledNoInvoiceStatus ? 'Tüm Ürünler İptal Edildi' : 'İptal Edildi'
  if (!item.invoiceId && item.invoiceStatus === 'FATURA_BILINMIYOR') return 'Pazaryeri bildirmiyor'
  if (!item.invoiceId && item.invoiceStatus === 'FATURA_DOGRULANAMADI') return 'Panelde yüklediyseniz işaretleyin'
  return undefined
}
export function invoiceDeliveryLabel(status: string | null | undefined) {
  if (!status) return 'Platforma aktarım başlatılmadı'
  return (
    {
      STARTED: 'Aktarım başlatıldı',
      SUBMITTED: 'Platforma gönderildi',
      CONFIRMATION_RETRYABLE: 'Platform doğrulaması bekleniyor',
      CONFIRMED: 'Platformda doğrulandı',
      RETRYABLE_FAILURE: 'Yeniden denenecek',
      FAILED: 'Platform aktarımı başarısız',
      UNKNOWN: 'Aktarım sonucu bekleniyor',
      REVOKED: 'Platformdaki fatura kaldırıldı',
      REVIEW_REQUIRED: 'Platformdaki fatura kontrol edilmeli',
      REVOCATION_REQUIRED: 'İptal edilen faturanın bağlantısı pazaryerinden kaldırılmalı',
      REVOCATION_STARTED: 'İptal edilen faturanın bağlantısı kaldırılıyor',
      REVOCATION_UNKNOWN: 'Bağlantı kaldırma sonucu bekleniyor',
      LINK_REMOVED: 'İptal edilen faturanın bağlantısı kaldırıldı'
    } as Record<string,
    string>
  )[
    status
  ] ?? statusLabel(status)
}
export function invoiceDeliveryTone(status: string | null | undefined): 'good' | 'warn' | 'neutral' {
  if (status === 'CONFIRMED') return 'good'
  if (status) return 'warn'
  return 'neutral'
}
function normalizeAddressText(value: string) { return value.toLocaleLowerCase('tr-TR').replace(/\s+/g, ' ').trim() }
export function addressLines(value: string | null | undefined) {
  if (!value) return []
  try {
    const parsed = JSON.parse(value) as unknown
    const labels: Record<string, string> = {
      fulladdress: 'Adres', address: 'Adres', addressline1: 'Adres satırı', addressline2: 'Adres satırı', address1: 'Adres satırı', address2: 'Adres satırı', address_line_1: 'Adres satırı', address_line_2: 'Adres satırı', street: 'Cadde / sokak',
      neighborhood: 'Mahalle', neighbourhood: 'Mahalle', neighborhoodname: 'Mahalle', district: 'İlçe', districtname: 'İlçe',
      city: 'İl', cityname: 'İl', province: 'İl', provincename: 'İl', state: 'İl', postalcode: 'Posta kodu', postal_code: 'Posta kodu', zipcode: 'Posta kodu', zip: 'Posta kodu', postcode: 'Posta kodu',
      country: 'Ülke', countryname: 'Ülke', phone: 'Telefon'
    }
    const values: Array<{ label: string; value: string }> = []
    const visit = (node: unknown) => {
      if (typeof node !== 'object' || node === null) return
      if (Array.isArray(node)) { node.forEach(visit); return }
      const record = node as Record<string, unknown>
      Object.entries(record).forEach(([key, item]) => {
        const label = labels[key.toLocaleLowerCase('en-US')]
        if (!label || typeof item !== 'string' || !item.trim()) return
        const value = item.trim()
        // The same street text often arrives twice, once as a line and once inside the full address; show it once.
        const normalized = normalizeAddressText(value)
        const streetLabel = ['Adres', 'Adres satırı', 'Cadde / sokak'].includes(label)
        if (
          values.some(line => line.value === value || (
            streetLabel && ['Adres', 'Adres satırı', 'Cadde / sokak'].includes(line.label) && (normalizeAddressText(line.value).includes(normalized) || normalized.includes(normalizeAddressText(line.value)))
          ))
        ) return
        values.push({ label, value })
      })
      Object.values(record).forEach(child => { if (typeof child === 'object') visit(child) })
    }
    visit(parsed)
    return values.slice(0, 8)
  } catch { return [] }
}

/**
 * An address card of the row's details (owner, 18 Dec 2026: an address block, not "Adres satırı: / İl: / İlçe:" lines): the
 * street lines (a neighbourhood the street text does not already hold first), then "İlçe / İl", then the postal code and
 * the country; the phone apart. The same fields addressLines reads, nothing else.
 */
export function addressBlock(value: string | null | undefined) {
  const lines = addressLines(value)
  const pick = (...labels: string[]) => lines.filter(line => labels.includes(line.label)).map(line => line.value)
  const streets = pick('Adres', 'Adres satırı', 'Cadde / sokak')
  const neighbourhoods = pick('Mahalle').filter(value => !streets.some(street => normalizeAddressText(street).includes(normalizeAddressText(value))))
  const place = [pick('İlçe')[0], pick('İl')[0]].filter(Boolean).join(' / ')
  const postal = [pick('Posta kodu')[0], pick('Ülke')[0]].filter(Boolean).join(' ')
  return { lines: [...neighbourhoods, ...streets, place, postal].filter(Boolean), phone: pick('Telefon')[0] ?? null }
}

export type ManualConfirmationKind = 'delivered' | 'reviewDelivered' | 'replace' | 'replaceRejected' | 'noRemote' | 'retryDelivery'
// A delivery the marketplace read sent to review (REVIEW_REQUIRED): the operator checked the seller panel. Only the
// panel record changes; nothing is sent to the marketplace or to E-Faturam.
export function deliveryUnderReview(item: Pick<InvoiceWorkspace, 'deliveryStatus' | 'invoiceDeliveryStatus'>) { return (item.deliveryStatus ?? item.invoiceDeliveryStatus) === 'REVIEW_REQUIRED' }
// B14A-05 (audit 6 Dec 2026): E-Faturam read the invoice as a document error (29) or faulty (405), so no valid document
// exists. The owner may close the record and invoice the order anew; the server reads the status again first and refuses
// anything else (InvoiceProviderRejectionPolicy).
// Third review: an e-Archive is never re-issued here (every documented gibStatus keeps it with the tax authority); the
// action stays visible but closed, with the way that works.
export const eArchiveReissueClosedReason = 'e-Arşivde yeni fatura kesimi buradan açılmaz: E-Faturam belgeyi GİB raporlamasında gösteriyor. Faturayı E-Faturam portalında iptal edip “Portalda İptal Ettim, Yeni Fatura Kes”i kullanın.'
// The provider read the invoice and refused it (REMOTE_STATUS_*), or reads it as valid while the order holds a manual
// invoice document (MANUAL_INVOICE_DOCUMENT_ALREADY_EXISTS, a surplus invoice the owner may cancel on the portal): it has
// a provider id, so "Portalda İptal Ettim" applies (the server reads the status first and replaces it only if cancelled).
export function hasProviderRefusal(item: Pick<InvoiceWorkspace, 'invoiceStatus' | 'invoiceErrorCode'>) {
  return item.invoiceStatus === 'FATURA_REDDEDILDI'
    && (Boolean(item.invoiceErrorCode?.startsWith('REMOTE_STATUS_')) || item.invoiceErrorCode === 'MANUAL_INVOICE_DOCUMENT_ALREADY_EXISTS')
}
// The provider holds a record of this invoice: "Sağlayıcıda Fatura Yok" is always refused there, so it is not offered.
export function providerHoldsInvoiceRecord(item: Pick<InvoiceWorkspace, 'invoiceStatus' | 'invoiceErrorCode'>) {
  return hasProviderRefusal(item) || item.invoiceErrorCode === 'INVOICE_ISSUE_DATE_UNVERIFIED'
    // The order's earlier invoice is at the provider (InvoiceReplacedDraftRead): "no invoice there" is not a way out of it.
    || item.invoiceErrorCode === 'INVOICE_REPLACED_DRAFT_AT_PROVIDER'
}
// E-Faturam 105 (Reddedildi, "Yanıt verilenler için"): the buyer rejected the commercial invoice (InvoiceProblemNoticePolicy.
// BuyerRejectedCode). The provider holds it and only an e-Archive is cancelled on the portal: no retry, no portal cancellation.
export function isBuyerRejectedInvoice(item: Pick<InvoiceWorkspace, 'invoiceStatus' | 'invoiceErrorCode'>) {
  return item.invoiceStatus === 'FATURA_REDDEDILDI' && item.invoiceErrorCode === 'REMOTE_STATUS_105'
}
// The server sets such a record aside only for the owner and the administrators (BuyerRejectedInvoices.ElevatedRequiredCode).
export const buyerRejectedManualDeniedReason = 'Alıcının reddettiği faturanın yerine manuel belge eklemek yalnız sahip ve yöneticiler içindir.'
export const buyerRejectedActionTitle = 'Alıcı faturayı reddetti; panel yeni fatura kesmez. Yeni fatura gerekiyorsa E-Faturam portalında düzenleyip Manuel Fatura Ekle ile ekleyin.'
export function isProviderRejectedInvoice(item: Pick<InvoiceWorkspace, 'invoiceStatus' | 'invoiceErrorCode'>) {
  return item.invoiceStatus === 'FATURA_REDDEDILDI' && (item.invoiceErrorCode === 'REMOTE_STATUS_29' || item.invoiceErrorCode === 'REMOTE_STATUS_405')
}
// Issuing, cancelling and sending to the marketplace: owner and administrators only (RoleAuthorizationMiddleware).
export const invoiceSendActions = new Set(['SUBMIT', 'CANCEL', 'DELIVER', 'RETRY_DELIVERY'])
