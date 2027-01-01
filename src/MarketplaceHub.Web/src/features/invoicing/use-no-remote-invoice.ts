import { useMutation, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { newIdempotencyKey } from '../../shared/idempotency'
import type { NotificationContext } from '../../shared/notifications'
import { invoiceCreationSwitchOffReason } from './invoice-creation-availability'
import { asksForOrderNumberSearch, needsOrderNumberSearch } from './invoice-order-number-search'
import { invoiceOrderContext, type InvoiceWorkspace } from './invoice-workspace-model'
import { messageOf } from '../../shared/message-of'

type Statement = { item: InvoiceWorkspace; orderNumberSearch?: boolean }
type Notice = (text: string, kind: 'success' | 'error', context: NotificationContext) => void

// "Sağlayıcıda Fatura Yok, Yeniden Gönder": the owner's statement. D-2: where E-Faturam keeps its own reference, it also says the portal was
// searched by the order number (the dialog asks for it); the server refuses the resend without that, and the dialog then comes back asking.
// The statement itself sends nothing. The current preview opens right after it, and the invoice goes only once he approves that preview;
// where the connection's switch is off nothing can be sent from the panel, so no preview opens.
export function useNoRemoteInvoice(notice: Notice, askForSearch: (item: InvoiceWorkspace) => void, openPreview: (item: InvoiceWorkspace) => void) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: async ({ item, orderNumberSearch }: Statement) =>
      hubApi<ApiAnswer<'postInvoiceWorkspaceOrdersByOrderIdConfirmNoRemoteInvoice'>>(`/invoice-workspace/orders/${item.orderId}/confirm-no-remote-invoice`, {
        method: 'POST',
        headers: { 'Idempotency-Key': newIdempotencyKey() },
        body: JSON.stringify({ confirmed: true, searchedByOrderNumber: orderNumberSearch === true || needsOrderNumberSearch(item) })
      }),
    onSuccess: async (_result, { item }) => {
      const order = `#${item.orderNumber} nolu siparişin faturası`
      if (item.invoiceCreationEnabled) notice(`${order} yeniden onayınıza açıldı, henüz gönderilmedi. Önizlemeyi onaylayınca gönderilir.`, 'success',
        invoiceOrderContext(item, 'Fatura Yeniden Gönderime Açıldı', 'Fatura yeniden gönderimi'))
      else notice(`${order} için E-Faturam’da fatura olmadığı kaydedildi; hiçbir şey gönderilmedi. ${invoiceCreationSwitchOffReason}`, 'success',
        invoiceOrderContext(item, 'Faturanın Olmadığı Kaydedildi', 'Fatura yeniden gönderimi'))
      if (item.invoiceCreationEnabled) openPreview(item)
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() })])
    },
    onError: (error, { item, orderNumberSearch }) => {
      if (!orderNumberSearch && asksForOrderNumberSearch(error)) askForSearch(item)
      else notice(messageOf(error, 'Yeniden gönderim açılamadı.'), 'error', invoiceOrderContext(item, 'Yeniden Gönderim Açılamadı', 'Fatura yeniden gönderimi', error))
    }
  })
}
