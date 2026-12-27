import { invoiceStatusLabel, statusLabel } from '../../shared/status-labels'
import { newIdempotencyKey, sendWithVersionedIdempotencyKey } from '../../shared/idempotency'
import { hasInvoiceFailureReason, invoiceFailureReason, invoiceFailureReasonFor } from './invoice-failure-reasons'
import { formatDateTime } from '../../shared/format-date'

// Turkish text for the codes the invoice pages receive from the server; a code without a text is shown readable, never raw.

// E-Faturam took the creation request (2xx) but its answer could not be read: the invoice may exist, so its result is
// awaited from E-Faturam and nothing is resent or confirmed absent meanwhile (InvoiceSubmissionOutcomePolicy).
export const providerAnswerAwaitedCode = 'EFATURAM_SUBMIT_ANSWER_UNREADABLE'
export const providerAnswerAwaitedStatus = 'FATURA_CEVAP_BEKLENIYOR'

export function invoiceAwaitsProviderAnswer(status: string | null | undefined, errorCode: string | null | undefined) {
  return ['FATURA_BELIRSIZ', 'UNKNOWN_RESULT'].includes(status?.trim().toUpperCase() ?? '') && errorCode === providerAnswerAwaitedCode
}

// N11, Pazarama and PttAVM cannot report which invoice an order holds (MarketplaceInvoiceReopenPolicy): their
// "Fatura Durumu Güncelle" sets the status by hand, and "Fatura Bekliyor" reopens a package whose invoice was cancelled.
export const handSetInvoiceStatusPlatforms: ReadonlySet<string> = new Set(['N11', 'PAZARAMA', 'PTTAVM'])

// A manual document whose earlier delivery is uncertain: these three cannot say for certain what they hold, so the panel sends
// the same link again there (ManualOrderInvoiceDelivery); the others are only read.
export function manualDeliveryResendsLink(platformCode: string | null | undefined) {
  return handSetInvoiceStatusPlatforms.has(platformCode?.trim().toUpperCase() ?? '')
}

// A cancelled order's link is never sent again. orderCancelled: as far as the screen knows; the note names the rule itself.
export function uncertainManualDeliveryNote(platformCode: string | null | undefined, orderCancelled = false) {
  return manualDeliveryResendsLink(platformCode) && !orderCancelled
    ? 'Önceki iletimin sonucu belirsiz. Bu pazaryeri faturayı aldığını göstermezse aynı fatura linki yeniden gönderilecek (iptal edilmiş siparişte gönderilmez); yeni fatura kesilmez.'
    : 'Önceki iletimin sonucu belirsiz. Yalnızca pazaryeri durumu okunacak; belge yeniden gönderilmeyecek.'
}

// "Platformdan Bilgileri Güncelle" reads the order's invoice from the marketplace. Pazarama has no service that reads an
// invoice link back, so the button stays visible but disabled there, with the reason.
export function platformInvoiceCheckUnavailableReason(platformCode: string | null | undefined) {
  return platformCode?.trim().toUpperCase() === 'PAZARAMA'
    ? 'Pazarama gönderilen fatura linkini geri okuma servisi sunmuyor; fatura kontrolü yapılamaz. Durumu “Fatura Durumu Güncelle” ile elle değiştirebilirsiniz.'
    : null
}

export function platformInvoiceCheckAvailable(platformCode: string | null | undefined) {
  return platformInvoiceCheckUnavailableReason(platformCode) === null
}

/** What "Fatura Bekliyor" does to an order whose invoice was cancelled, per marketplace; null when none of them is selected. */
export function invoiceReopenNote(platformCodes: readonly string[]) {
  const platforms = new Set(platformCodes.map(code => code.trim().toUpperCase()).filter(code => handSetInvoiceStatusPlatforms.has(code)))
  if (platforms.size === 0) return null
  const notes: string[] = ['İptal edilen bir faturası olan siparişte “Fatura Bekliyor”, o faturanın linkini geçersiz sayar ve yeni fatura kesmeye izin verir.']
  if (platforms.has('N11') || platforms.has('PAZARAMA')) notes.push('N11 ve Pazarama’da yeni faturanın linki gönderildiğinde eskisinin yerine geçer.')
  if (platforms.has('PTTAVM')) notes.push('PttAVM ikinci fatura linkini kabul edip etmediğini bildirmediği için yeni faturanın linkini PttAVM satıcı panelinde eskisinin yerine siz yükleyin, sonra “Pazaryerinde Gördüm, Tamamla”yı seçin.')
  return notes.join(' ')
}

/** The scheduler's retry of an issued invoice's document fetch and marketplace delivery (InvoiceDeliveryAutoRetryPolicy). */
export type InvoiceDeliveryRetry = { state: 'SCHEDULED' | 'IN_PROGRESS' | 'EXHAUSTED' | 'MANUAL_ONLY' | string; attempts: number; maxAttempts: number; nextAttemptAt: string | null; lastErrorCode: string | null; need: string }

/** What the retry does next, in Istanbul time; null when nothing is retried. */
export function invoiceDeliveryRetryText(retry: InvoiceDeliveryRetry | null | undefined) {
  if (!retry) return null
  if (retry.state === 'IN_PROGRESS') return 'Yeniden deneniyor…'
  if (retry.state === 'SCHEDULED') return retry.nextAttemptAt ? `Yeniden denenecek: ${formatDateTime(retry.nextAttemptAt)}` : 'Yeniden denenecek'
  // A delivery the marketplace refused (or one stopped before sending) is sent again only by the owner.
  if (retry.state === 'MANUAL_ONLY') return 'Pazaryerine iletilmedi — Tekrar Gönder ile gönderin'
  return 'Denemeler bitti — Tekrar Gönder ile elle gönderin'
}

/** "2/5 deneme" with the last error, for the line under the retry state. */
export function invoiceDeliveryRetryDetail(retry: InvoiceDeliveryRetry | null | undefined) {
  if (!retry) return null
  const attempts = `${Math.min(retry.attempts, retry.maxAttempts)}/${retry.maxAttempts} otomatik deneme`
  return retry.lastErrorCode ? `${attempts}, son hata: ${invoiceFailureReason(retry.lastErrorCode)}` : attempts
}

/** The invoice detail's actions (InvoiceDetailView.AllowedActions). Delivery goes to the order's own marketplace. */
export function invoiceDetailActionLabel(action: string, status?: string) {
  // A refused cancellation, or a pending one whose job ended, is requested again from the same button.
  if (action === 'CANCEL' && (status === 'CANCELLATION_REJECTED' || status === 'CANCELLATION_PENDING')) return 'E-Arşiv İptalini Yeniden İste'
  return ({
    SUBMIT: 'E-Faturam’a Gönder',
    STAGE_CAPABILITY_PROBE: 'Test Ortamında Mali Deneme Yap',
    RECONCILE: 'Durumu Uzlaştır',
    DELIVER: 'Pazaryerine Fatura Linkini İlet',
    RETRY_DELIVERY: 'Tekrar Gönder',
    CANCEL: 'E-Arşiv İptal İsteği Gönder',
    VALIDATE: 'Yerel Doğrula',
  } as Record<string, string>)[action] ?? readable(action)
}

// The record page's codes in words; a code this list does not know stays as it is.
const sequencePurposeLabels: Record<string, string> = { SALE: 'Satış Faturası', ADJUSTMENT: 'Düzeltme Faturası', REPLACED: 'Yenisiyle Değiştirilen Kayıt', SHOPIFY_MANUAL: 'Elle Takip Edilen Shopify Faturası' }
const deliveryTypeLabels: Record<string, string> = { LINK: 'Fatura Bağlantısı' }
const documentTypeLabels: Record<string, string> = { PDF: 'PDF Belgesi', URL: 'Fatura Bağlantısı' }

export function invoiceSequencePurposeLabel(purpose: string) {
  return sequencePurposeLabels[purpose] ?? purpose
}

export function invoiceDeliveryTypeLabel(deliveryType: string) {
  return deliveryTypeLabels[deliveryType] ?? deliveryType
}

/** A document type the panel names elsewhere (MANUAL_UPLOAD, MARKETPLACE_DELIVERY) keeps that name. */
export function invoiceDocumentTypeLabel(documentType: string) {
  return documentTypeLabels[documentType] ?? statusLabel(documentType)
}

export function invoiceEnvironmentLabel(environment: string | null | undefined) {
  const code = environment?.trim().toUpperCase()
  return code === 'PRODUCTION' || code === 'LIVE' ? 'Canlı' : code === 'STAGE' || code === 'TEST' ? 'Test' : 'Ortam bilinmiyor'
}

export function invoiceTypeLabel(invoiceType: string | null | undefined) {
  return ({ EARSIVFATURA: 'e-Arşiv Fatura', TEMELFATURA: 'e-Fatura (Temel)', TICARIFATURA: 'e-Fatura (Ticari)' } as Record<string, string>)[invoiceType?.trim().toUpperCase() ?? ''] ?? readable(invoiceType ?? '')
}

/** An invoice error code as text: the known codes by their reason, the rest as a labelled code. */
export function invoiceErrorText(code: string | null | undefined, invoiceType?: string | null) {
  if (!code?.trim()) return 'Yok'
  return hasInvoiceFailureReason(code) ? invoiceFailureReasonFor(code, invoiceType) : `Hata kodu: ${code}`
}

/** The notice of "Yerel Doğrula": the invoice the server returns says whether the check passed (ValidationFailed, sent
 * as VALIDATIONFAILED) and why; a failed check is red with its reason, never "tamamlandı" in green. */
export function localValidationNotice(result: { status?: string | null; lastErrorCode?: string | null } | null | undefined): [string, 'success' | 'error'] {
  const status = result?.status?.trim().toUpperCase().replace(/_/g, '') ?? ''
  if (status === 'VALIDATIONFAILED') return [result?.lastErrorCode?.trim() ? `Yerel doğrulama başarısız: ${invoiceErrorText(result.lastErrorCode)}` : 'Yerel doğrulama başarısız.', 'error']
  return ['Yerel doğrulama tamamlandı.', 'success']
}

export const adjustmentRequiredStatus = 'FATURA_DUZELTME_GEREKLI'

/** The invoice status filter of the workspace; an issued invoice whose order was cancelled or returned reads "Düzeltme Gerekiyor". */
// The "Fatura Durumu" option of the server's FATURA_REDDEDILDI group (Faturalar, Siparişler, İadeler alike).
export const refusedFilterLabel = 'Fatura Oluşturulamadı ya da Alıcı Reddetti'
export function workspaceInvoiceStatusFilterLabel(status: string) {
  // The refused group also holds the commercial invoices the buyer rejected (E-Faturam 105, shown "Alıcı Reddetti" on the row).
  if (status === 'FATURA_REDDEDILDI') return refusedFilterLabel
  return status === adjustmentRequiredStatus ? 'Düzeltme Gerekiyor' : invoiceStatusLabel(status)
}

/** How much of an order came back before it was invoiced (owner's rule of 6 Nov 2026). */
export type SaleReturnScope = 'FULL' | 'PARTIAL'

export function saleReturnTitle(scope: SaleReturnScope) {
  return scope === 'FULL' ? 'Fatura Kesilmez' : 'Kısmi İade'
}

/** A line's returned units, which a sale invoice not issued yet leaves out unless he includes them in the preview; null when none came back. */
export function returnedLineText(line: { quantity: number; returnedQuantity?: number }) {
  const returned = line.returnedQuantity ?? 0
  if (returned <= 0) return null
  return returned >= line.quantity ? 'Tümü iade edildi; dahil etmezsen faturaya girmez' : `${returned} adet iade edildi; dahil etmezsen faturaya ${line.quantity - returned} adet girer`
}

/**
 * A fresh key for every delivery attempt. A key built from the document and its delivery state came again unchanged
 * after a second failure (FAILED -> FAILED), so the server replayed the old 202 and queued nothing. A double click is
 * stopped by the button (pending / queued), and a resend after a lost answer finds the still active job on the server.
 */
export function manualDeliveryIdempotencyKey(documentId: string) {
  return newIdempotencyKey(`manual-invoice-delivery:${documentId}`)
}

function readable(code: string) {
  const text = code.trim().replace(/[_-]+/g, ' ').toLowerCase()
  return text ? text.charAt(0).toUpperCase() + text.slice(1) : '—'
}

/**
 * Sends one press of "Belgeyi Yükle" (the invoice's private archive only; nothing is issued or delivered). The same file
 * keeps its key while no answer came (a resend after a lost answer replays the first upload); after a refusal or a
 * server error the next press gets a fresh key, so the old refusal is not replayed for 24 hours.
 */
export function sendInvoiceDocumentUpload<T>(invoiceId: string, file: Pick<File, 'name' | 'size' | 'lastModified'>, send: (key: string) => Promise<T>) {
  return sendWithVersionedIdempotencyKey(`invoice-document:${invoiceId}:${file.name}:${file.size}:${file.lastModified}`, send)
}

/** The one sentence every e-Arşiv cancellation shows next to its button or its confirmation (scan A-2). */
export const invoiceCancellationWarning = 'Bu e-Arşiv fatura sağlayıcıda iptal edilecek. İşlem geri alınamaz.'
