import { useMutation, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { TitleHint } from '../../../shared/components'
import { failureNotice } from '../../../shared/notifications'
import type { Connection, IntegrationFeedback } from '../shared'
import { invoiceTrackingFeedback } from './integration-helpers'

const invoiceTrackingLockedReason = 'Fatura oluşturma açıkken fatura takibi kapatılamaz.'
const invoiceTrackingHint = 'Kapalıyken bu mağazanın faturasız siparişleri bekleyen ve süresi yaklaşan sayılarına girmez. Faturalarınızı panelin dışında kesiyorsanız kapatabilirsiniz.'

// "Fatura Takibi": whether the store's orders without an invoice count as waiting for one (MarketplaceInvoiceTrackingPolicy). The value
// is the server's: on, and not to be switched off, while Fatura Oluşturma is on.
export function InvoiceTrackingPanel({ item, onFeedback }: { item: Connection; onFeedback: (feedback: IntegrationFeedback) => void }) {
  const client = useQueryClient()
  const save = useMutation({
    mutationFn: (enabled: boolean) => hubApi<ApiAnswer<'patchConnectionsById'>>(`/connections/${item.id}`, {
      method: 'PATCH', headers: { 'If-Match': `"v${item.version}"` }, body: JSON.stringify({ displayName: item.displayName, invoiceTrackingEnabled: enabled })
    }),
    onSuccess: async (result, enabled) => {
      client.setQueryData(queryKeys.connection(item.id), result)
      onFeedback(invoiceTrackingFeedback(enabled, result.invoiceTrackingEnabled))
      // Every screen that counts or labels a waiting invoice.
      await Promise.all([queryKeys.connections(), queryKeys.orders(), queryKeys.returns(), queryKeys.invoiceWorkspaceSummary(), queryKeys.invoiceWorkspacePage(), queryKeys.reportsSales()]
        .map(queryKey => client.invalidateQueries({ queryKey })))
    },
    onError: reason => onFeedback(failureNotice(reason, 'Fatura takibi ayarı güncellenemedi.'))
  })
  const tracked = item.invoiceTrackingEnabled !== false
  const state = tracked ? 'Açık' : 'Kapalı'
  return <section className="panel integration-detail-write-panel invoice-tracking-setting-panel" aria-labelledby="invoice-tracking-setting-title">
    <div className="integration-detail-write-heading">
      <div><h2 id="invoice-tracking-setting-title">Fatura Takibi<TitleHint label="Fatura Takibi">{invoiceTrackingHint}</TitleHint></h2></div>
      <span className={`integration-detail-write-status ${tracked ? 'is-enabled' : ''}`}>{state}</span>
    </div>
    <label className="integration-write-toggle"><em className="cs-switch-state">{state}</em>
      <input data-write type="checkbox" role="switch" checked={tracked} disabled={item.invoiceCreationEnabled || save.isPending} onChange={event => save.mutate(event.target.checked)} />
      <span><strong>Bu Bağlantıda Fatura Takibi</strong><small>{item.invoiceCreationEnabled ? invoiceTrackingLockedReason : tracked
        ? 'Faturasız siparişler bekleyen ve süresi yaklaşan sayılarına girer. Faturalarınızı panelin dışında kesiyorsanız kapatabilirsiniz.'
        : 'Faturasız siparişler bekleyen ve süresi yaklaşan sayılarına girmez. Var olan faturalar ve fatura durumunun pazaryerinden okunması etkilenmez.'}</small></span></label>
  </section>
}
