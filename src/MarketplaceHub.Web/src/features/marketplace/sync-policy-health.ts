export type SyncPolicyHealthInput = {
  enabled: boolean
  lastSuccessAt?: string | null
  healthStatus?: string | null
  cursorProgressStatus?: string | null
  consecutiveFailureCount?: number | null
}

export type SyncPolicyHealthPresentation = {
  label: string
  tone: 'disabled' | 'paused' | 'healthy' | 'delayed' | 'degraded' | 'offline' | 'stalled' | 'unknown'
  stalled: boolean
}

// Flows the server holds on purpose while they have nothing to follow (MarketplaceConnectionService.ListSyncPoliciesAsync
// sets these only while the flow is on and its last run did not fail): the open-return scan with no open return, the
// open-order status scan with no open package. They run again by themselves when there is something to follow.
const IDLE_BY_DESIGN = ['PAUSED_NO_OPEN_RETURNS', 'PAUSED_NO_OPEN_PACKAGES']

export type SyncPolicyFlowState = {
  health: SyncPolicyHealthPresentation
  /** Needs the owner: late against its own cadence, partly failing, a stalled cursor, or failing before its first success. */
  attention: boolean
  /** Waiting with nothing wrong: idle by design (nothing to follow) or its first run not done yet and nothing failed. */
  waiting: boolean
  /** Off, or held because the automatic price/stock writes are off. */
  closed: boolean
  glyph: 'done' | 'partial' | 'waiting' | 'none' | 'unknown'
  glyphLabel: string
}

/**
 * One reading of a flow row for every place that counts or lists flows (Genel Bakış cards, the tab badges, the
 * Veri Eşitleme chips, the Entegrasyonlar card): "Dikkat İsteyenler" holds exactly the rows with attention, so the
 * counts and the list agree. An idle flow with nothing to do waits; it never asks for attention (owner, 6 Dec 2026:
 * "Açık İade Takibi · Beklemede · Açık iade yok" stood under Dikkat İsteyenler).
 */
export function syncPolicyFlowState(policy: SyncPolicyHealthInput, effectiveEnabled = policy.enabled): SyncPolicyFlowState {
  const health = syncPolicyHealthPresentation(policy, effectiveEnabled)
  const status = policy.healthStatus?.trim().toUpperCase() ?? ''
  if (!effectiveEnabled || status === 'PAUSED_WRITES_OFF')
    return { health, attention: false, waiting: false, closed: true, glyph: 'none', glyphLabel: 'Kapalı' }
  if (IDLE_BY_DESIGN.includes(status)) return { health, attention: false, waiting: true, closed: false, glyph: 'waiting', glyphLabel: 'Beklemede' }
  const failing = (policy.consecutiveFailureCount ?? 0) > 0
  const neverSucceeded = health.tone === 'offline' && !policy.lastSuccessAt
  // The server calls a flow without a success OFFLINE even while every attempt fails: failing before the first success is a problem.
  const attention = health.tone === 'delayed' || health.tone === 'degraded' || health.tone === 'stalled' || (health.tone === 'offline' && (!!policy.lastSuccessAt || failing))
  if (attention) return { health, attention, waiting: false, closed: false, glyph: 'partial', glyphLabel: 'Dikkat gerekiyor' }
  if (neverSucceeded) return { health, attention: false, waiting: true, closed: false, glyph: 'waiting', glyphLabel: 'Beklemede' }
  if (health.tone === 'healthy') return { health, attention: false, waiting: false, closed: false, glyph: 'done', glyphLabel: health.label }
  // Unknown stays unknown: neither a tick nor a warning.
  return { health, attention: false, waiting: false, closed: false, glyph: 'unknown', glyphLabel: 'Bilinmiyor' }
}

/** The enabled flows an integration card warns about: the same rows Genel Bakış lists under Dikkat İsteyenler. */
export function flowsNeedingAttention<T extends SyncPolicyHealthInput>(policies: readonly T[]): T[] {
  return policies.filter(policy => syncPolicyFlowState(policy).attention)
}

export function syncPolicyHealthPresentation(
  policy: SyncPolicyHealthInput,
  effectiveEnabled = policy.enabled,
): SyncPolicyHealthPresentation {
  if (!effectiveEnabled) return { label: 'Kapalı', tone: 'disabled', stalled: false }

  const health = policy.healthStatus?.trim().toUpperCase()
  // Write policies (SHIPMENT_WRITE, RETURN_WRITE...) are permissions, not reads: there is nothing to be late.
  if (health === 'PERMISSION') return { label: 'İzin açık', tone: 'healthy', stalled: false }
  // The open-return scan is not queued while no return is open.
  if (health === 'PAUSED_NO_OPEN_RETURNS') return { label: 'Beklemede · Açık iade yok', tone: 'paused', stalled: false }
  // The open-order status scan of Pazarama, PTT AVM and Shopify is not queued while no package is open.
  if (health === 'PAUSED_NO_OPEN_PACKAGES') return { label: 'Beklemede · Açık paket yok', tone: 'paused', stalled: false }
  // The server holds a stock reconciliation while the automatic price/stock writes are off: waiting, not late.
  if (health === 'PAUSED_WRITES_OFF') return { label: 'Otomatik Fiyat/Stok Yazma Kapalı', tone: 'paused', stalled: false }
  const stalled = policy.cursorProgressStatus?.trim().toUpperCase() === 'STALLED'

  if (health === 'OFFLINE') return { label: policy.lastSuccessAt ? 'Güncelleme gecikti' : (policy.consecutiveFailureCount ?? 0) > 0 ? 'İlk çalışma başarısız' : 'İlk çalışma bekliyor', tone: 'offline', stalled }
  if (health === 'DEGRADED') return { label: 'Kısmi Hata', tone: 'degraded', stalled }
  if (stalled) return { label: 'İmleç durgun', tone: 'stalled', stalled: true }
  if (health === 'DELAYED') return { label: 'Gecikiyor', tone: 'delayed', stalled: false }
  if (health === 'HEALTHY') return { label: 'Güncel', tone: 'healthy', stalled: false }

  return { label: 'Bilinmiyor', tone: 'unknown', stalled: false }
}
