import type { QueryClient } from '@tanstack/react-query'
import { ApiRequestError, hubApi } from '../../../shared/api'
import { markShippingLabelPrinted, unmarkShippingLabelPrinted, type ShippingLabelFormat } from '../../shipping'
import { queryKeys } from '../../../shared/api/query-keys'
import { appendNotification } from '../../../shared/notifications'

// The server's refusal of a print record: a micro-export (or unknown export) order whose invoice must come first (SK-1).
export const labelBlockedByInvoiceCode = 'LABEL_BLOCKED_BY_INVOICE'

// After the print dialog closed (window.print blocks until then): the local mark, and the server keeps
// the first print per order so every computer sees it, for a single label too (audit 2026-10-20 S8).
// Once the server answered, the order lists and counters are read again: they carry `labelPrintedAt` and the
// "Etiket Yazdırıldı" filter, which the local mark alone does not move. Other screens hear of the first print through
// the server's "orders" realtime event (MarkLabelPrintedAsync) and read their order lists again too.
// An order the server refuses to mark (LABEL_BLOCKED_BY_INVOICE) loses its local mark again and its reason is shown.
export function recordShippingLabelsPrinted(ids: readonly string[], format: ShippingLabelFormat, onPrinted: () => void, client: Pick<QueryClient, 'invalidateQueries'>) {
  ids.forEach(id => markShippingLabelPrinted(id, format))
  onPrinted()
  return Promise.allSettled(ids.map(id => hubApi<void>(`/orders/${id}/label-printed`, { method: 'POST' }))).then(results => {
    const refusals = results.flatMap((result, index) => result.status === 'rejected' && result.reason instanceof ApiRequestError && result.reason.code === labelBlockedByInvoiceCode
      ? [{ id: ids[index], message: result.reason.message }] : [])
    refusals.forEach(refusal => unmarkShippingLabelPrinted(refusal.id, format))
    for (const message of new Set(refusals.map(refusal => refusal.message))) appendNotification(message, 'error')
    onPrinted()
    return client.invalidateQueries({ queryKey: queryKeys.orders() })
  })
}
