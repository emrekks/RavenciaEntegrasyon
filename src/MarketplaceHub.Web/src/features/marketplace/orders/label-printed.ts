import type { QueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { markShippingLabelPrinted, unmarkShippingLabelPrinted, type ShippingLabelFormat } from '../../shipping'
import { queryKeys } from '../../../shared/api/query-keys'
import { appendNotification } from '../../../shared/notifications'
import { inSupportView } from '../../../shared/support-view'

// The server's refusal of a print record: a micro-export (or unknown export) order whose invoice must come first (SK-1).
export const labelBlockedByInvoiceCode = 'LABEL_BLOCKED_BY_INVOICE'
// The most orders one record call carries (LabelsPrintedCommand.Maximum); a larger print is sent in parts.
export const labelPrintedBatchSize = 500

// After the print dialog closed (window.print blocks until then; in the iOS app once the print sheet is open): the local mark, and the server keeps
// the first print per order so every computer sees it, for a single label too (audit 2026-10-20 S8). The whole print is
// recorded in one call (POST /orders/label-printed), whose invoice check reads all its orders at once.
// Once the server answered, the order lists and counters are read again: they carry `labelPrintedAt` and the
// "Etiket Yazdırıldı" filter, which the local mark alone does not move. Other screens hear of the first print through
// the server's "orders" realtime event (MarkLabelsPrintedAsync) and read their order lists again too.
// An order the server refuses to mark (LABEL_BLOCKED_BY_INVOICE) loses its local mark again and its reason is shown; a
// call that failed keeps the local marks (they back up the server's record).
export function recordShippingLabelsPrinted(ids: readonly string[], format: ShippingLabelFormat, onPrinted: () => void, client: Pick<QueryClient, 'invalidateQueries'>) {
  // A label looked at in a firm's panel (support view) leaves no mark on its order.
  if (inSupportView()) return Promise.resolve()
  ids.forEach(id => markShippingLabelPrinted(id, format))
  onPrinted()
  const parts: string[][] = []
  for (let start = 0; start < ids.length; start += labelPrintedBatchSize) parts.push(ids.slice(start, start + labelPrintedBatchSize))
  return Promise.allSettled(parts.map(orderIds => hubApi<ApiAnswer<'postOrdersLabelPrinted'>>('/orders/label-printed', { method: 'POST', body: JSON.stringify({ orderIds }) }))).then(results => {
    const refusals = results.flatMap(result => result.status === 'fulfilled' ? result.value.refused.filter(refusal => refusal.code === labelBlockedByInvoiceCode) : [])
    refusals.forEach(refusal => unmarkShippingLabelPrinted(refusal.orderId, format))
    for (const message of new Set(refusals.map(refusal => refusal.message))) appendNotification(message, 'error')
    onPrinted()
    return client.invalidateQueries({ queryKey: queryKeys.orders() })
  })
}
