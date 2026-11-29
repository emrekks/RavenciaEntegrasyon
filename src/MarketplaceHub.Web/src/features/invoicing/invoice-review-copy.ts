import { workspaceInvoiceStatusFilterLabel } from './invoice-copy'

// Faturalar › İncelenecekler (InvoiceReviewPolicy): the tab's "Fatura Durumu" values are its reasons, and the marked rows.
// Kept out of invoice-copy so the invoice preview's shared chunk does not carry the tab's words.
export const reviewTab = 'REVIEW'
export const reviewFilterPrefix = 'REVIEW:'
export const reviewMarkedFilter = 'REVIEW_MARKED'
export const reviewMarkConfirmationText = "Bu yalnız bir işarettir; fatura durumunu değiştirmez, pazaryerine ya da E-Faturam'a bir şey göndermez."

const reviewReasonLabels: Record<string, string> = {
  'delivery-failed': 'Fatura İletilemedi',
  'retries-stopped': 'İletim Denemeleri Durdu',
  'result-unknown': 'Fatura Sonucu Belirsiz',
  'review-required': 'Fatura İnceleme Gerekiyor',
  'adjustment-required': 'Düzeltme Gerekiyor',
  'creation-refused': 'Fatura Oluşturulamadı',
  'shopify-unconfirmed': 'İncelenecek',
  'fully-returned': 'İade Edildi, Fatura Kesilmez',
  'return-document': 'İade Belgesi Gerekli'
}

/** Why a row is in İncelenecekler, in the words of its "Fatura Durumu" option. */
export function reviewReasonLabel(reason: string | null | undefined) {
  return reviewReasonLabels[reason ?? ''] ?? 'İnceleme Gerekiyor'
}

/** A "Fatura Durumu" option of any tab: İncelenecekler's reasons and marked rows, else the invoice status. */
export function invoiceStatusFilterOptionLabel(value: string) {
  if (value === reviewMarkedFilter) return 'Çözüldü Olarak İşaretlenenler'
  if (value.startsWith(reviewFilterPrefix)) return reviewReasonLabel(value.slice(reviewFilterPrefix.length))
  return workspaceInvoiceStatusFilterLabel(value)
}
