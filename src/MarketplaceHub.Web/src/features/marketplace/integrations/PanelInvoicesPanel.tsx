import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { hubApi, settingsIfMatch } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { TitleHint } from '../../../shared/components'
import { failureNotice } from '../../../shared/notifications'
import { useLacksElevatedRole } from '../../elevated-role'
import type { IntegrationFeedback } from '../shared'
import { IntegrationFeedbackToast } from './IntegrationFeedbackToast'

const title = 'Trendyol Siparişine Panelden Fatura'

// Whether a Trendyol order's invoice is issued in the panel at all. Off until the seller turns it on: Trendyol, or the program the seller
// came from, may be issuing them already.
export function PanelInvoicesPanel({ connection }: { connection: { id: string; displayName: string; version: number; panelInvoices?: boolean | null; invoiceCreationEnabled: boolean } }) {
  const client = useQueryClient()
  const lacksRole = useLacksElevatedRole()
  const [feedback, setFeedback] = useState<IntegrationFeedback | null>(null)
  const on = connection.panelInvoices === true
  const save = useMutation({
    mutationFn: (enabled: boolean) => hubApi<ApiAnswer<'patchConnectionsById'>>(`/connections/${connection.id}`, {
      method: 'PATCH', headers: settingsIfMatch(connection.version), body: JSON.stringify({ displayName: connection.displayName, panelInvoices: enabled })
    }),
    onSuccess: result => {
      client.setQueryData(queryKeys.connection(connection.id), result)
      setFeedback({ kind: 'success', message: result.panelInvoices ? 'Trendyol siparişlerine panelden fatura kesme açıldı.' : 'Trendyol siparişlerine panelden fatura kesme kapatıldı; hazırlanmış ve kesilmiş faturalar etkilenmez.' })
      for (const queryKey of [queryKeys.connections(), queryKeys.orders(), queryKeys.invoiceWorkspaceSummary(), queryKeys.invoiceWorkspacePage()]) void client.invalidateQueries({ queryKey })
    },
    onError: reason => setFeedback(failureNotice(reason, 'Ayar kaydedilemedi.'))
  })
  return <section className="panel integration-detail-write-panel invoice-creation-setting-panel" aria-label={title}>
    <div className="integration-detail-write-heading">
      <div><h2>{title}<TitleHint label={title}>Açıkken Trendyol siparişlerinde de Fatura Oluştur çıkar. Fatura yine yalnız önizlemeyi onaylayınca kesilir.</TitleHint></h2></div>
      <span className={`integration-detail-write-status ${on ? 'is-enabled' : ''}`}>{on ? 'Açık' : 'Kapalı'}</span>
    </div>
    <label className="integration-write-toggle"><em className="cs-switch-state">{on ? 'Açık' : 'Kapalı'}</em>
      <input type="checkbox" role="switch" checked={on} disabled={save.isPending || lacksRole || (!on && !connection.invoiceCreationEnabled)} title={lacksRole ? 'Yalnız sahip ve yönetici değiştirebilir.' : undefined}
        onChange={event => save.mutate(event.target.checked)} />
      <span><strong>Trendyol Faturalarını Panelden Kes</strong><small>{!on && !connection.invoiceCreationEnabled
        ? 'Önce yukarıdaki Bu Bağlantıda Fatura Oluşturma açılmalı.'
        : 'Faturalarınızı Trendyol ya da başka bir program kesiyorsa kapalı bırakın; yoksa aynı siparişe iki fatura çıkabilir.'}</small></span></label>
    <IntegrationFeedbackToast feedback={feedback} connectionId={connection.id} onClose={() => setFeedback(null)} />
  </section>
}
