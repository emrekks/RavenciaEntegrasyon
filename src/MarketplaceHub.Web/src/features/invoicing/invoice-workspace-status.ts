import { buyerRejectedInvoiceStatus } from '../../shared/status-labels'
import { adjustmentRequiredStatus, invoiceAwaitsProviderAnswer, providerAnswerAwaitedStatus } from './invoice-copy'

export type InvoiceWorkspaceStatusInput = {
  invoiceStatus: string
  canCreateInvoice: boolean
  platformInvoiceStatus?: string | null
  invoiceErrorCode?: string | null
  fiscalStatus?: string | null
  // The server's one problem state of the invoice (InvoiceProblemNoticePolicy.Classify), null when none.
  invoiceProblem?: string | null
  manualInvoiceStatus?: string | null
}

// Delivered, but waiting for the owner's review: "İnceleme Gerekli", as the orders page says (the server's filter reads the same,
// InvoiceWorkspaceLabels.WorkspaceInvoiceDisplayStatus). A status set by hand still decides.
export function isDeliveredInvoiceInReview(item: Pick<InvoiceWorkspaceStatusInput, 'invoiceStatus' | 'fiscalStatus' | 'manualInvoiceStatus'>) {
  return item.invoiceStatus === 'FATURA_KONTROLDE' && item.fiscalStatus?.replace('_', '').toUpperCase() === 'MANUALREVIEW' && !item.manualInvoiceStatus?.trim()
}

// "Fatura İşleniyor (Otomatik Yeniden Denenecek)": a submission a job retries by itself (sign-in, rate limit).
export const selfRetriedSubmissionStatus = 'FATURA_YENIDEN_DENENECEK'

export type InvoiceWorkspaceStatusTone = 'success' | 'warning' | 'danger' | 'info'

// "Fatura İnceleme Gerekiyor" (the notice's title): an issued invoice that waits for the owner's review.
export const reviewRequiredDisplayStatus = 'FATURA_INCELEME_GEREKIYOR'
const refusedLabels = ['FATURA_REDDEDILDI', 'MANUAL_REVIEW', 'REJECTED', 'VALIDATION_FAILED']
// What a refused/review label shows for each problem state that is not a refusal (display only).
export const problemDisplayStatus: Record<string, { value: string; tone: InvoiceWorkspaceStatusTone }> = {
  'result-unknown': { value: 'FATURA_BELIRSIZ', tone: 'warning' },
  'review-required': { value: reviewRequiredDisplayStatus, tone: 'warning' },
  'delivery-failed': { value: 'FATURA_PLATFORMA_AKTARILMADI', tone: 'danger' },
  'retries-stopped': { value: 'FATURA_PLATFORMA_AKTARILMADI', tone: 'danger' }
}

export function isInvoiceFailureStatus(value: string | null | undefined) {
  return ['FATURA_REDDEDILDI', 'FATURA_PLATFORMA_AKTARILMADI', 'REJECTED', 'VALIDATION_FAILED', 'MANUAL_REVIEW', 'MARKETPLACE_FAILED'].includes(value?.trim().toUpperCase() ?? '')
}

/**
 * The one invoice status the workspace list and the detail window both show. An invoice that needs correcting (its
 * order was cancelled or returned) or that failed comes first: the marketplace still reporting "invoiced" must not
 * paint such a row green.
 */
export function invoiceWorkspaceStatus(item: InvoiceWorkspaceStatusInput): { value: string; tone: InvoiceWorkspaceStatusTone } {
  if (item.invoiceStatus === adjustmentRequiredStatus) return { value: item.invoiceStatus, tone: 'warning' }
  // Display only: the row's actions still read the label itself.
  if (isDeliveredInvoiceInReview(item)) return { value: 'FATURA_INCELEME_GEREKLI', tone: 'warning' }
  // Display only, as the server's status filter (InvoiceWorkspaceLabels.IsAcceptedInTransit): an accepted invoice with no
  // error is on its way, not "İletilemedi"; the row's actions still read the label itself.
  if (item.invoiceStatus === 'FATURA_PLATFORMA_AKTARILMADI' && item.fiscalStatus?.toUpperCase() === 'ACCEPTED' && !item.invoiceErrorCode) return { value: 'FATURA_ISLENIYOR', tone: 'info' }
  // Display only, as the server's filter (InvoiceWorkspaceLabels.WorkspaceInvoiceDisplayStatus): a "refused" row whose
  // outcome is unknown reads as its notice does, and a submission a job retries by itself is not "Oluşturulamadı".
  // Review 29 Nov 2026: a "refused"/review label never contradicts the row's problem state (an issued invoice in review is not
  // "Oluşturulamadı"); the server's filter reads the same rule (InvoiceWorkspaceLabels.ProblemDisplayLabel).
  // E-Faturam 105: issued, then rejected by the buyer; never "Oluşturulamadı". Display only: the server's value (and so its
  // filter group and the row's actions) stays FATURA_REDDEDILDI.
  if (item.invoiceStatus === 'FATURA_REDDEDILDI' && item.invoiceErrorCode === 'REMOTE_STATUS_105') return { value: buyerRejectedInvoiceStatus, tone: 'danger' }
  const problemShown = refusedLabels.includes(item.invoiceStatus) && item.invoiceProblem ? problemDisplayStatus[item.invoiceProblem] : undefined
  if (problemShown) return problemShown
  if (item.invoiceStatus === 'FATURA_REDDEDILDI' && item.fiscalStatus?.toUpperCase() === 'SUBMITTING' && !item.invoiceProblem) return { value: selfRetriedSubmissionStatus, tone: 'info' }
  // A failed invoice the operator can create again keeps reading "Fatura Bekliyor", as before.
  if (isInvoiceFailureStatus(item.invoiceStatus) && !item.canCreateInvoice) return { value: item.invoiceStatus, tone: 'danger' }
  if (['INVOICED', 'RECEIVED'].includes(item.platformInvoiceStatus?.trim().toUpperCase() ?? '')) return { value: 'FATURA_KONTROLDE', tone: 'success' }
  if (item.invoiceStatus === 'FATURA_INCELENECEK') return { value: 'FATURA_INCELENECEK', tone: 'warning' }
  if (item.canCreateInvoice || item.invoiceStatus === 'FATURA_BEKLIYOR') return { value: 'FATURA_BEKLIYOR', tone: 'warning' }
  if (isInvoiceFailureStatus(item.invoiceStatus)) return { value: item.invoiceStatus, tone: 'danger' }
  if (invoiceAwaitsProviderAnswer(item.invoiceStatus, item.invoiceErrorCode)) return { value: providerAnswerAwaitedStatus, tone: 'warning' }
  if (item.invoiceStatus === 'FATURA_BELIRSIZ') return { value: item.invoiceStatus, tone: 'warning' }
  if (item.invoiceStatus === 'FATURA_PLATFORMA_BEKLIYOR' || item.invoiceStatus === 'FATURA_DOGRULANAMADI') return { value: item.invoiceStatus, tone: 'warning' }
  if (['FATURA_YUKLENDI', 'FATURA_KESILDI', 'COMPLETED'].includes(item.invoiceStatus)) return { value: item.invoiceStatus, tone: 'success' }
  return { value: item.invoiceStatus || 'FATURA_BILINMIYOR', tone: 'info' }
}
