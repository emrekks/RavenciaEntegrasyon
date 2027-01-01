// The connection's "Stok ve Fiyat Kontrolü" as a flow of Veri Eşitleme (owner, 2 Dec 2026): read with the Pazaryerine
// Yazma panel's own query, its switch saves the same stored schedule. The row itself (FullStockFlowRow) loads on demand.
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { useLacksElevatedRole } from '../../elevated-role'
import { fullStockFlow, reopenedSchedule, type FullStockFlow, type FullStockOverview } from './full-stock-reconcile'

type FullStockPreview = ApiAnswer<'postConnectionsFullStockReconcilePreview'>
/** What a full send of the connection would send now (a read: nothing is stored or sent). */
export const readFullStockPreview = (connectionId: string, signal?: AbortSignal) =>
  hubApi<FullStockPreview>('/connections/full-stock-reconcile/preview', { method: 'POST', read: true, body: JSON.stringify({ connectionIds: [connectionId] }), signal })

export type FullStockFlowState = { item: FullStockOverview; flow: FullStockFlow; saving: boolean; setEnabled: (enabled: boolean) => Promise<unknown> }

/** The connection's full reconciliation as a flow; null while it is read, for a role that may not see it, or on an error. */
export function useFullStockFlow(connectionId: string, active: boolean): FullStockFlowState | null {
  const client = useQueryClient()
  const lacksRole = useLacksElevatedRole()
  const overview = useQuery({
    queryKey: queryKeys.fullStockReconcile(connectionId),
    queryFn: ({ signal }) => hubPoll<ApiAnswer<'getConnectionsFullStockReconcile'>>(`/connections/full-stock-reconcile?connectionId=${connectionId}`, { signal }),
    enabled: active && !lacksRole,
    // Every 15 s while a run goes on, else every 5 minutes like the card's flow list (live 7 Dec 2026: the Entegrasyonlar
    // card read this once at 15:30 and kept it; at 19:02 its hourly run looked four hours old and the card said
    // "Uyarı · 1 akış gecikti" until Yönet read it again).
    refetchInterval: query => query.state.data?.[0]?.run?.status === 'RUNNING' ? 15_000 : 300_000,
    refetchIntervalInBackground: false
  })
  const save = useMutation({
    mutationFn: async ({ item, enabled }: { item: FullStockOverview; enabled: boolean }) => {
      const schedule = item.schedule
      const { frequency, cycleMode } = enabled ? reopenedSchedule(schedule) : { frequency: 'OFF' }
      return hubApi<ApiAnswer<'putConnectionsByConnectionIdFullStockReconcileSchedule'>>(
        `/connections/${connectionId}/full-stock-reconcile/schedule`,
        { method: 'PUT', body: JSON.stringify({ frequency, hour: schedule.hour, minute: schedule.minute ?? 0, dayOfWeek: schedule.dayOfWeek, ...(cycleMode ? { cycleMode } : {}) }) }
      )
    },
    onSettled: () => client.invalidateQueries({ queryKey: queryKeys.fullStockReconcile(connectionId) })
  })
  const item = overview.data?.[0]
  if (!active || lacksRole || !item) return null
  // Late is judged at the moment of the read: a snapshot waiting for its next read (a hidden tab polls nothing) never
  // turns late by the browser's clock alone.
  return { item, flow: fullStockFlow(item, overview.dataUpdatedAt), saving: save.isPending, setEnabled: enabled => save.mutateAsync({ item, enabled }) }
}
