// Owner's rule of 1 Dec 2026 (InvoiceNoInvoiceDuePolicy on the server): "Faturayı da kestirmeden önce uyarsın: iptale
// keseceksiniz, kesilmesi gerekmez vs. diye." The preview names every order whose units were all cancelled or returned
// and that has no invoice (noInvoiceDue); the panel asks before anything else. A returned one can still be invoiced with the
// owner's "Yine de Kes" (sent as acknowledgeNoInvoiceDue, the server refuses it otherwise); a cancelled one cannot, nothing
// is left to invoice.
export type NoInvoiceDueRow = { orderId: string; orderNumber: string; noInvoiceDue?: string | null; noInvoiceDueAcknowledged?: boolean | null }

export const noInvoiceDueTitle = 'Bu Sipariş İçin Fatura Gerekmiyor'
export const noInvoiceDueBulkTitle = 'Bazı Siparişler İçin Fatura Gerekmiyor'

/** The rows the warning is about: no invoice due and not acknowledged yet. */
export function pendingNoInvoiceDue<T extends NoInvoiceDueRow>(rows: readonly T[]): T[] {
  return rows.filter(row => (row.noInvoiceDue === 'RETURNED' || row.noInvoiceDue === 'CANCELLED') && !row.noInvoiceDueAcknowledged)
}

export type NoInvoiceDueWarning = {
  title: string
  text: string
  // The orders named, by number (a bulk warning lists them).
  orders: string[]
  // Fully returned ones the owner may still invoice ("Yine de Kes" / "Hepsini Kes").
  returnedIds: string[]
  // Selected orders that need an invoice: "Bunları Atla ve Diğerlerini Kes" is offered only when there are some.
  others: number
}

/** The warning's words for the pending rows of a preview of `total` orders. */
export function noInvoiceDueWarning(pending: readonly NoInvoiceDueRow[], total: number): NoInvoiceDueWarning {
  const returned = pending.filter(row => row.noInvoiceDue === 'RETURNED')
  const cancelled = pending.filter(row => row.noInvoiceDue === 'CANCELLED')
  const orders = pending.map(row => `#${row.orderNumber}`)
  const returnedIds = returned.map(row => row.orderId)
  const others = Math.max(0, total - pending.length)
  if (total === 1 && pending.length === 1) {
    const text = returned.length
      ? `${orders[0]} siparişinin bütün ürünleri iade edildi; satış faturası kesilmesi gerekmez. Yine de kesmek istiyor musunuz?`
      : `${orders[0]} siparişinin bütün ürünleri iptal edildi; satış faturası kesilmez. Faturalanacak ürün kalmadığı için fatura kesilemez.`
    return { title: noInvoiceDueTitle, text, orders, returnedIds, others }
  }
  const parts = [
    returned.length ? `${returned.length} siparişin bütün ürünleri iade edildi` : '',
    cancelled.length ? `${cancelled.length} siparişin bütün ürünleri iptal edildi` : ''
  ].filter(Boolean).join(', ')
  const text = `Seçilen ${total} siparişten ${pending.length} tanesi için satış faturası kesilmesi gerekmez: ${parts}.${cancelled.length ? ' İptal edilenlere fatura kesilemez.' : ''}`
  return { title: noInvoiceDueBulkTitle, text, orders, returnedIds, others }
}

/** The line a preview card shows once the owner chose "Yine de Kes" for a fully returned order. */
export const noInvoiceDueAcknowledgedText = 'Siparişin bütün ürünleri iade edildi; onayınızla yine de bütün satış için fatura kesilecek.'
