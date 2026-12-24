// Owner's rule of 1 Dec 2026 (InvoiceNoInvoiceDuePolicy on the server): "Faturayı da kestirmeden önce uyarsın: iptale
// keseceksiniz, kesilmesi gerekmez vs. diye." The preview names every order whose units were all cancelled or returned
// and that has no invoice (noInvoiceDue); the panel asks before anything else (InvoiceNoInvoiceDueWarning, loaded on
// demand). Either kind can still be invoiced with the owner's "Yine de Kes" (sent as acknowledgeNoInvoiceDue, the
// server refuses it otherwise): a cancelled one too, for its whole original sale. Owner, 23 Dec 2026: with every package
// cancelled (noInvoiceDueForGood) there is no invoice at all and no such choice; the server refuses it on every path.
// noInvoiceDueMayBeTemporary: a split package's new package is not read yet, so "cancelled" may be temporary.
export type NoInvoiceDueRow = { orderId: string; orderNumber: string; noInvoiceDue?: string | null; noInvoiceDueAcknowledged?: boolean | null; noInvoiceDueMayBeTemporary?: boolean | null; noInvoiceDueForGood?: boolean | null }

/** The rows the warning is about: no invoice due and not acknowledged yet. */
export function pendingNoInvoiceDue<T extends NoInvoiceDueRow>(rows: readonly T[]): T[] {
  return rows.filter(row => (row.noInvoiceDue === 'RETURNED' || row.noInvoiceDue === 'CANCELLED') && !row.noInvoiceDueAcknowledged)
}

/** The line a preview card shows once the owner chose "Yine de Kes" for a fully returned order. */
export const noInvoiceDueAcknowledgedText = 'Sipariş iptal edildi ya da bütün ürünleri iade edildi. Onayınızla fatura siparişin ilk hâlindeki bütün ürünler için kesilecek.'
