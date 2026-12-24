import { workspaceInvoiceStatusFilterLabel } from './invoice-copy'

// Faturalar › İncelenecekler (InvoiceReviewPolicy): the tab's "Fatura Durumu" values are its reasons, and the marked rows.
// Kept out of invoice-copy so the invoice preview's shared chunk does not carry the tab's words.
export const reviewTab = 'REVIEW'
// Faturalar › İptaller and İadeler (InvoiceNoInvoiceDuePolicy.CancelledTab / ReturnsTab, owner 1 Dec 2026 evening).
export const cancelledTab = 'CANCELLED'
export const returnsTab = 'RETURNS'

// The row's return chip (InvoiceNoInvoiceDuePolicy.ReturnChip): with an invoice "Tam İade" / "Kısmi İade" (the order is in
// İadeler); without one "Tam İptal" / "Kısmi İptal" (it stays in Fatura Bekliyor).
const returnChipLabels: Record<string, string> = { TAM_IADE: 'Tam İade', KISMI_IADE: 'Kısmi İade', TAM_IPTAL: 'Tam İptal', KISMI_IPTAL: 'Kısmi İptal' }
// A cancelled line's quantity text, in the Siparişler words ("İptal" whole, "2 → 1 adet · 1 iptal" in part); null otherwise.
export function cancelledLineText(line: { quantity: number; cancelledQuantity?: number | null }) {
  const cancelled = Math.max(0, line.cancelledQuantity ?? 0)
  if (cancelled <= 0) return null
  return line.quantity <= 0 ? `${cancelled} adet, iptal` : `${line.quantity + cancelled} → ${line.quantity} adet, ${cancelled} iptal`
}

export function returnChipLabel(chip: string | null | undefined) {
  return chip ? returnChipLabels[chip] ?? null : null
}
// "Fatura Durumu" options for the return chips (InvoiceNoInvoiceDuePolicy.ReturnChipFilter).
export const returnChipFilterPrefix = 'CHIP:'
export const reviewFilterPrefix = 'REVIEW:'
export const reviewMarkedFilter = 'REVIEW_MARKED'
export const reviewMarkConfirmationText = "Bu yalnız bir işarettir; fatura durumunu değiştirmez, pazaryerine ya da E-Faturam'a bir şey göndermez."

// Owner, 29 Nov 2026 ("nedenini açıkça söylemiyor"): the row's one-line reason, which is also the tab's "Fatura Durumu"
// option. It says what the stored data shows, never the row's status label again; the row's explanation card (the server's
// reviewReasonHelp, InvoiceReviewReasonTexts) says it fully and what to do.
// "Eski Fatura da Kesilmiş": a warning of the row itself, shown on every tab until the old invoice reads cancelled or he marks it.
export const replacedInvoiceFoundReason = 'replaced-invoice-found'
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
  'return-document': { status: 'FATURA_KONTROLDE', reason: 'Faturalı Ürünler İade Edildi' },
  [replacedInvoiceFoundReason]: { status: 'FATURA_KONTROLDE', reason: 'Eski Fatura da Kesilmiş Görünüyor' }
}
export const reviewReasonLabels: Record<string, string> = Object.fromEntries(Object.entries(reviewReasonTable).map(([key, row]) => [key, row.reason]))

// E-Faturam 105 (InvoiceProblemNoticePolicy.BuyerRejectedCode): a "creation-refused" row whose invoice WAS issued and the
// buyer rejected; its bell notice is headed "Fatura Alıcı Tarafından Reddedildi" (BuyerRejectedTitle), never "Hiçbir Fatura Kesilmedi".
export const buyerRejectedCode = 'REMOTE_STATUS_105'
export const buyerRejectedReason = 'Kesildi, Alıcı Reddetti'

/** Why a row is in İncelenecekler, in the words of its "Fatura Durumu" option; with the row's code, a buyer-rejected one says so. */
export function reviewReasonLabel(reason: string | null | undefined, code?: string | null) {
  if (reason === 'creation-refused' && code === buyerRejectedCode) return buyerRejectedReason
  return reviewReasonLabels[reason ?? ''] ?? 'Bakmanız Gereken Bir Durum Var'
}

/** A "Fatura Durumu" option of any tab: İncelenecekler's reasons and marked rows, else the invoice status. */
export function invoiceStatusFilterOptionLabel(value: string) {
  if (value.startsWith(returnChipFilterPrefix)) return returnChipLabel(value.slice(returnChipFilterPrefix.length)) ?? value
  if (value === reviewMarkedFilter) return 'Çözüldü Olarak İşaretlenenler'
  if (value.startsWith(reviewFilterPrefix)) return reviewReasonLabel(value.slice(reviewFilterPrefix.length))
  return workspaceInvoiceStatusFilterLabel(value)
}
