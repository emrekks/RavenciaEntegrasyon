import { hubApi } from '../../../shared/api'
import { notificationError } from '../../../shared/notifications'
import { titleTr } from '../../../shared/ui/rr-components'
import type { FullStockFlowState } from './full-stock-flow'
import { fullStockTitleFor } from './full-stock-reconcile'
import { sendsByItself } from './support-send-asks'
import type { SyncPolicy } from './SyncPolicyEditorModal'

type Changes = { enabled: boolean; intervalSeconds?: number; overlapSeconds?: number; idleBackoffEnabled?: boolean; idleIntervalSeconds?: number }

/** Saves one flow: what is not in the changes stays as it is stored. */
export function putSyncPolicy(connectionId: string, policy: SyncPolicy, { enabled, intervalSeconds = policy.intervalSeconds, overlapSeconds = policy.overlapSeconds, idleBackoffEnabled, idleIntervalSeconds }: Changes) {
  return hubApi<SyncPolicy>(`/connections/${connectionId}/sync-policies/${policy.resourceType}`, {
    method: 'PUT', headers: { 'If-Match': `"v${policy.version}"` },
    body: JSON.stringify({ intervalSeconds, overlapSeconds, jitterSeconds: policy.jitterSeconds, enabled, idleBackoffEnabled, idleIntervalSeconds })
  })
}

type Row = { policy: SyncPolicy; label: string; externalWriteBlocked: boolean }
/** sends: once on it sends prices or stock by itself (support-send-asks.ts). */
type Flow = { label: string; sends?: boolean; save: () => Promise<unknown> }

/**
 * Tümünü Aç / Kapat of a flow group: only the flows that change. A flow that cannot open while external writes are off is
 * left out of Tümünü Aç, and so is the full stock control while the automatic writes are closed.
 */
export function flowGroupSwitch(connectionId: string, rows: Row[], full: FullStockFlowState | null): { allOn: boolean; flows: Flow[] } {
  const switchable = rows.filter(row => !row.externalWriteBlocked)
  const control = full?.item.automaticWritesOpen ? full : null
  const allOn = switchable.every(row => row.policy.enabled) && (!control || control.flow.enabled)
  const flows: Flow[] = (allOn ? rows : switchable).filter(row => row.policy.enabled === allOn)
    .map(row => ({ label: row.label, sends: sendsByItself(row.policy.resourceType), save: () => putSyncPolicy(connectionId, row.policy, { enabled: !allOn }) }))
  if (control && control.flow.enabled === allOn) flows.push({ label: fullStockTitleFor(), sends: true, save: () => control.setEnabled(!allOn) })
  return { allOn, flows }
}

/** Saves each flow by itself and gives the notice: when some are refused it names them, each with its reason. */
export async function saveFlowGroup({ flows, enabled, label }: { flows: Flow[]; enabled: boolean; label: string }) {
  const results = await Promise.allSettled(flows.map(flow => flow.save()))
  const failed = results.flatMap((result, index) => result.status === 'rejected' ? [`${flows[index].label}: ${notificationError(result.reason, 'Kaydedilemedi.').message}`] : [])
  const done = enabled ? 'açıl' : 'kapatıl'
  if (!failed.length) return { kind: 'success' as const, message: `${label} ${done}dı.` }
  return {
    kind: 'error' as const,
    title: `${failed.length < flows.length ? 'Bazı ' : ''}Akışlar ${titleTr(done)}amadı`,
    message: `${enabled ? 'Açılamayan' : 'Kapatılamayan'} akışlar: ${failed.join(' ')}`
  }
}
