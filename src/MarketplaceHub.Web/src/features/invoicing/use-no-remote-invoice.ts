import { useMutation, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { newIdempotencyKey } from '../../shared/idempotency'
import type { NotificationContext } from '../../shared/notifications'
import { asksForOrderNumberSearch, needsOrderNumberSearch } from './invoice-order-number-search'
import { invoiceOrderContext, type InvoiceWorkspace } from './invoice-workspace-model'

type Statement = { item: InvoiceWorkspace; orderNumberSearch?: boolean }
type Notice = (text: string, kind: 'success' | 'error', context: NotificationContext) => void

// "Sağlayıcıda Fatura Yok, Yeniden Gönder": the owner's statement. D-2: where E-Faturam keeps its own reference, it also says the portal was
// searched by the order number (the dialog asks for it); the server refuses the resend without that, and the dialog then comes back asking.
export function useNoRemoteInvoice(notice: Notice, askForSearch: (item: InvoiceWorkspace) => void) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: async ({ item, orderNumberSearch }: Statement) =>
      hubApi<ApiAnswer<'postInvoiceWorkspaceOrdersByOrderIdConfirmNoRemoteInvoice'>>(`/invoice-workspace/orders/${item.orderId}/confirm-no-remote-invoice`, {
        method: 'POST',
        headers: { 'Idempotency-Key': newIdempotencyKey() },
        body: JSON.stringify({ confirmed: true, searchedByOrderNumber: orderNumberSearch === true || needsOrderNumberSearch(item) })
      }),
    onSuccess: async (_result, { item }) => {
      notice(`#${item.orderNumber} nolu siparişin faturası için yeniden gönderim açıldı. Tekrar Dene ile güncel önizlemeyi açıp onaylayın.`, 'success',
        invoiceOrderContext(item, 'Fatura Yeniden Gönderime Açıldı', 'Fatura yeniden gönderimi'))
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() })])
    },
    onError: (error, { item, orderNumberSearch }) => {
      if (!orderNumberSearch && asksForOrderNumberSearch(error)) askForSearch(item)
      else notice(error instanceof Error ? error.message : 'Yeniden gönderim açılamadı.', 'error', invoiceOrderContext(item, 'Yeniden Gönderim Açılamadı', 'Fatura yeniden gönderimi', error))
    }
  })
}
