import { workspaceInvoiceStatusFilterLabel } from './invoice-copy'

// Faturalar › İncelenecekler (InvoiceReviewPolicy): the tab's "Fatura Durumu" values are its reasons, and the marked rows.
// Kept out of invoice-copy so the invoice preview's shared chunk does not carry the tab's words.
export const reviewTab = 'REVIEW'
// Faturalar › İptal ve İade (InvoiceNoInvoiceDuePolicy.Tab, owner 1 Dec 2026).
export const noInvoiceDueTab = 'CANCELLED_RETURNED'
export const reviewFilterPrefix = 'REVIEW:'
export const reviewMarkedFilter = 'REVIEW_MARKED'
export const reviewMarkConfirmationText = "Bu yalnız bir işarettir; fatura durumunu değiştirmez, pazaryerine ya da E-Faturam'a bir şey göndermez."

// Owner, 29 Nov 2026 ("nedenini açıkça söylemiyor"): the row's one-line reason, which is also the tab's "Fatura Durumu"
// option. It says what the stored data shows, never the row's status label again; the row's explanation card (the server's
// reviewReasonHelp, InvoiceReviewReasonTexts) says it fully and what to do.
// One table of what such a row shows: its status (invoice-workspace-status.ts shows it; the server's filter reads the same
// rule) and its one-line reason, so the two never contradict ("Oluşturulamadı" beside "Kesildi").
export const reviewReasonTable: Record<string, { status: string; reason: string }> = {
  'delivery-failed': { status: 'FATURA_PLATFORMA_AKTARILMADI', reason: 'Kesildi, Pazaryerine Ulaşmadı' },
  'retries-stopped': { status: 'FATURA_PLATFORMA_AKTARILMADI', reason: 'Otomatik Gönderim Denemeleri Bitti' },
  'result-unknown': { status: 'FATURA_BELIRSIZ', reason: 'Kesilip Kesilmediği Netleşmedi' },
  'review-required': { status: 'FATURA_INCELEME_GEREKIYOR', reason: 'Kesildi, İncelemeniz Bekleniyor' },
  'adjustment-required': { status: 'FATURA_DUZELTME_GEREKLI', reason: 'Faturadan Sonra İptal ya da İade' },
  'creation-refused': { status: 'FATURA_REDDEDILDI', reason: 'Hiçbir Fatura Kesilmedi' },
  'shopify-unconfirmed': { status: 'FATURA_INCELENECEK', reason: 'Faturalandığı Bilinmiyor' },
  'return-document': { status: 'FATURA_KONTROLDE', reason: 'Faturalı Ürünler İade Edildi' }
}
export const reviewReasonLabels: Record<string, string> = Object.fromEntries(Object.entries(reviewReasonTable).map(([key, row]) => [key, row.reason]))

/** Why a row is in İncelenecekler, in the words of its "Fatura Durumu" option. */
export function reviewReasonLabel(reason: string | null | undefined) {
  return reviewReasonLabels[reason ?? ''] ?? 'Bakmanız Gereken Bir Durum Var'
}

/** A "Fatura Durumu" option of any tab: İncelenecekler's reasons and marked rows, else the invoice status. */
export function invoiceStatusFilterOptionLabel(value: string) {
  if (value === reviewMarkedFilter) return 'Çözüldü Olarak İşaretlenenler'
  if (value.startsWith(reviewFilterPrefix)) return reviewReasonLabel(value.slice(reviewFilterPrefix.length))
  return workspaceInvoiceStatusFilterLabel(value)
}
