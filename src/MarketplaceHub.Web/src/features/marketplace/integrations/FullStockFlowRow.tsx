// Entegrasyonlar › bağlantı › Veri Eşitleme › Uzlaştırma Akışları › "Tam Stok ve Fiyat Uzlaştırma" (owner, 2 Dec 2026:
// "Tam uzlaştırmayı buraya ekle, günde 1 kere her platform göndersin"). One setting, two views: the row's switch and the
// schedule in the Pazaryerine Yazma panel are the same stored schedule (PUT .../full-stock-reconcile/schedule); the row
// shows its state, its last finished run and, on its name, the daily time with a way to the panel for progress, Durdur,
// Devam Et and Çalışmayı Bitir.
import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { RrModal } from '../../../shared/ui/rr-components'
import { useLacksElevatedRole } from '../../elevated-role'
import { DateText, MappingStateGlyph } from '../shared'
import { fullStockFlow, fullStockTitle, scheduleText, type FullStockFlow, type FullStockOverview } from './full-stock-reconcile'

export type FullStockFlowState = { item: FullStockOverview; flow: FullStockFlow; saving: boolean; setEnabled: (enabled: boolean) => Promise<unknown> }

/** The connection's full reconciliation as a flow; null while it is read, for a role that may not see it, or on an error. */
export function useFullStockFlow(connectionId: string, active: boolean): FullStockFlowState | null {
  const client = useQueryClient()
  const lacksRole = useLacksElevatedRole()
  const overview = useQuery({
    queryKey: queryKeys.fullStockReconcile(connectionId),
    queryFn: ({ signal }) => hubPoll<ApiAnswer<'getConnectionsFullStockReconcile'>>(`/connections/full-stock-reconcile?connectionId=${connectionId}`, { signal }),
    enabled: active && !lacksRole,
    refetchInterval: query => query.state.data?.[0]?.run?.status === 'RUNNING' ? 15_000 : false
  })
  const save = useMutation({
    mutationFn: ({ item, enabled }: { item: FullStockOverview; enabled: boolean }) => {
      const schedule = item.schedule
      const frequency = enabled ? (schedule.frequency === 'OFF' ? 'DAILY' : schedule.frequency) : 'OFF'
      return hubApi<ApiAnswer<'putConnectionsByConnectionIdFullStockReconcileSchedule'>>(`/connections/${connectionId}/full-stock-reconcile/schedule`, { method: 'PUT', body: JSON.stringify({ frequency, hour: schedule.hour, minute: schedule.minute ?? 0, dayOfWeek: schedule.dayOfWeek }) })
    },
    onSettled: () => client.invalidateQueries({ queryKey: queryKeys.fullStockReconcile(connectionId) })
  })
  const item = overview.data?.[0]
  if (!active || lacksRole || !item) return null
  return { item, flow: fullStockFlow(item), saving: save.isPending, setEnabled: enabled => save.mutateAsync({ item, enabled }) }
}

export function FullStockFlowRow({ state, onOpenPanel, onFeedback }: { state: FullStockFlowState; onOpenPanel: () => void; onFeedback: (kind: 'success' | 'error', message: string) => void }) {
  const [open, setOpen] = useState(false)
  const { item, flow } = state
  const ptt = item.platformCode === 'PTTAVM'
  const toggle = (enabled: boolean) => void state.setEnabled(enabled)
    .then(() => onFeedback('success', `${fullStockTitle} ${enabled ? 'açıldı' : 'kapatıldı'}.`))
    .catch((reason: unknown) => onFeedback('error', reason instanceof Error ? reason.message : 'Zamanlama kaydedilemedi.'))
  return <div className="cs-frow" role="row" data-flow="full-stock-reconcile">
    <button type="button" className="cs-fname" title="Çalışma sıklığı ve ayrıntılar" onClick={() => setOpen(true)}>{fullStockTitle}</button>
    <span className="cs-fmeta"><span className={`cs-fstate${flow.issue ? ' is-warn' : ''}`} title={flow.detail}><MappingStateGlyph state={flow.glyph} />{flow.label}</span><span className="cs-ftime"><DateText value={flow.lastSuccessAt} /></span></span>
    <span className="cs-switch-field"><em className="cs-switch-state">{flow.enabled && item.automaticWritesOpen ? 'Açık' : 'Kapalı'}</em><input type="checkbox" role="switch" className="cs-switch" checked={flow.enabled && item.automaticWritesOpen} disabled={state.saving || !item.automaticWritesOpen} onChange={event => toggle(event.target.checked)} aria-label={`${fullStockTitle} akışını ${flow.enabled ? 'kapat' : 'aç'}`} /></span>
    {open && <RrModal crumb="Uzlaştırma Akışları" title={fullStockTitle} size="sm" onClose={() => setOpen(false)} foot={<><button type="button" className="rr-btn" onClick={() => setOpen(false)}>Kapat</button><button type="button" className="rr-btn rr-primary" onClick={() => { setOpen(false); onOpenPanel() }}>Pazaryerine Yazma’da Aç</button></>}>
      <p>Paneldeki stoğu ve geçerli fiyatı bu mağazadaki bütün bağlı tekliflere yeniden yazar; önce stoğu 0 olanlar gider. Sipariş okuması ve normal gönderimler önce gider.{ptt ? ' PttAVM’ye fiyat stokla birlikte, ürün düzeyinde ve varyant farklarıyla yazılır.' : ''}</p>
      <p><b>Çalışma Zamanı:</b> {scheduleText(item.schedule, item.automaticWritesOpen)}</p>
      <p><b>Durum:</b> {flow.label}. {flow.detail}</p>
      <p className="fsr-muted">Zamanlanmış çalışma, gecenin planında fiyat değişikliği beklenenden fazlaysa hiçbir şey göndermez ve onayınızı ister. Saati, ilerlemeyi, Durdur, Devam Et ve Çalışmayı Bitir düğmelerini Pazaryerine Yazma bölümünde bulursunuz.</p>
    </RrModal>}
  </div>
}
