import { describe, expect, it } from 'vitest'
import { flowsNeedingAttention, syncPolicyFlowState, syncPolicyHealthPresentation } from './sync-policy-health'

// Live 6 Dec 2026: Hepsiburada's "Açık İade Takibi · Beklemede · Açık iade yok" stood under Dikkat İsteyenler with the
// glyph "Eşlenmedi" although no claim was open (18 claims, all Completed/Refunded) and its last run had succeeded.
describe('syncPolicyFlowState', () => {
  it('keeps an idle-by-design flow with nothing to follow out of attention, as a waiting row', () => {
    for (const healthStatus of ['PAUSED_NO_OPEN_RETURNS', 'PAUSED_NO_OPEN_PACKAGES']) {
      const state = syncPolicyFlowState({ enabled: true, healthStatus, lastSuccessAt: '2026-12-04T16:15:09Z', consecutiveFailureCount: 0 })
      expect(state).toMatchObject({ attention: false, waiting: true, closed: false, glyph: 'waiting', glyphLabel: 'Beklemede' })
    }
  })

  it('still asks for attention when the same flow is late or failing (the server then reports its real health)', () => {
    expect(syncPolicyFlowState({ enabled: true, healthStatus: 'OFFLINE', lastSuccessAt: '2026-12-04T16:15:09Z' })).toMatchObject({ attention: true, waiting: false, glyph: 'partial', glyphLabel: 'Dikkat gerekiyor' })
    expect(syncPolicyFlowState({ enabled: true, healthStatus: 'DEGRADED', lastSuccessAt: '2026-12-04T16:15:09Z', consecutiveFailureCount: 2 })).toMatchObject({ attention: true })
    expect(syncPolicyFlowState({ enabled: true, healthStatus: 'DELAYED', lastSuccessAt: '2026-12-04T16:15:09Z' })).toMatchObject({ attention: true })
    expect(syncPolicyFlowState({ enabled: true, healthStatus: 'HEALTHY', cursorProgressStatus: 'STALLED', lastSuccessAt: '2026-12-04T16:15:09Z' })).toMatchObject({ attention: true })
  })

  it('waits for a first run that has not failed, but flags one failing before its first success', () => {
    expect(syncPolicyFlowState({ enabled: true, healthStatus: 'OFFLINE', lastSuccessAt: null, consecutiveFailureCount: 0 })).toMatchObject({ attention: false, waiting: true, glyph: 'waiting' })
    const failing = syncPolicyFlowState({ enabled: true, healthStatus: 'OFFLINE', lastSuccessAt: null, consecutiveFailureCount: 3 })
    expect(failing).toMatchObject({ attention: true, waiting: false })
    expect(failing.health.label).toBe('İlk çalışma başarısız')
  })

  it('counts a closed flow or one held by closed writes as closed, never as attention or waiting', () => {
    expect(syncPolicyFlowState({ enabled: false, healthStatus: 'OFFLINE', lastSuccessAt: '2026-11-01T10:00:00Z' })).toMatchObject({ attention: false, waiting: false, closed: true, glyphLabel: 'Kapalı' })
    expect(syncPolicyFlowState({ enabled: true, healthStatus: 'PAUSED_WRITES_OFF' })).toMatchObject({ attention: false, waiting: false, closed: true })
    expect(syncPolicyFlowState({ enabled: true, healthStatus: 'OFFLINE', lastSuccessAt: '2026-11-01T10:00:00Z' }, false)).toMatchObject({ attention: false, closed: true })
  })

  it('leaves an unknown health unknown: neither a tick nor a warning', () => {
    expect(syncPolicyFlowState({ enabled: true, healthStatus: null })).toMatchObject({ attention: false, waiting: false, closed: false, glyph: 'unknown', glyphLabel: 'Bilinmiyor' })
    expect(syncPolicyFlowState({ enabled: true, healthStatus: 'HEALTHY' })).toMatchObject({ glyph: 'done', attention: false })
  })

  it('gives the integration card the same rows Genel Bakış lists under Dikkat İsteyenler', () => {
    const flows = [
      { enabled: true, healthStatus: 'PAUSED_NO_OPEN_RETURNS', lastSuccessAt: '2026-12-04T16:15:09Z' },
      { enabled: true, healthStatus: 'DELAYED', lastSuccessAt: '2026-12-06T10:00:00Z' },
      { enabled: true, healthStatus: 'OFFLINE', lastSuccessAt: null, consecutiveFailureCount: 1 },
      { enabled: true, healthStatus: 'HEALTHY', lastSuccessAt: '2026-12-06T10:00:00Z' },
    ]
    expect(flowsNeedingAttention(flows)).toEqual(flows.filter(flow => syncPolicyFlowState(flow).attention))
    expect(flowsNeedingAttention(flows)).toEqual([flows[1], flows[2]])
  })
})

describe('flowsNeedingAttention', () => {
  it('counts enabled flows late after a success or partly failing, not new, closed or paused ones', () => {
    const flows = [
      { enabled: true, healthStatus: 'OFFLINE', lastSuccessAt: '2026-11-01T10:00:00Z' },
      { enabled: true, healthStatus: 'DEGRADED', lastSuccessAt: '2026-11-05T10:00:00Z' },
      { enabled: true, healthStatus: 'OFFLINE', lastSuccessAt: null },
      { enabled: false, healthStatus: 'OFFLINE', lastSuccessAt: '2026-11-01T10:00:00Z' },
      { enabled: true, healthStatus: 'PAUSED_NO_OPEN_RETURNS', lastSuccessAt: '2026-11-01T10:00:00Z' },
      { enabled: true, healthStatus: 'HEALTHY', lastSuccessAt: '2026-11-05T10:00:00Z' },
    ]
    expect(flowsNeedingAttention(flows)).toEqual([flows[0], flows[1]])
  })
})

describe('syncPolicyHealthPresentation', () => {
  it('surfaces cursor stagnation even when the schedule health is healthy', () => {
    expect(syncPolicyHealthPresentation({ enabled: true, healthStatus: 'HEALTHY', cursorProgressStatus: 'STALLED' })).toEqual({
      label: 'İmleç durgun',
      tone: 'stalled',
      stalled: true,
    })
  })

  it('explains stale enabled flows without implying the marketplace connection is offline', () => {
    expect(syncPolicyHealthPresentation({ enabled: true, lastSuccessAt: '2026-10-08T20:52:50Z', healthStatus: 'OFFLINE', cursorProgressStatus: 'STALLED' })).toEqual({
      label: 'Güncelleme gecikti',
      tone: 'offline',
      stalled: true,
    })
    expect(syncPolicyHealthPresentation({ enabled: true, lastSuccessAt: null, healthStatus: 'OFFLINE' })).toEqual({
      label: 'İlk çalışma bekliyor',
      tone: 'offline',
      stalled: false,
    })
  })

  it('does not alert for disabled or no-data flows', () => {
    expect(syncPolicyHealthPresentation({ enabled: false, healthStatus: 'HEALTHY', cursorProgressStatus: 'STALLED' })).toEqual({
      label: 'Kapalı',
      tone: 'disabled',
      stalled: false,
    })
    expect(syncPolicyHealthPresentation({ enabled: true, healthStatus: 'HEALTHY', cursorProgressStatus: 'NO_DATA' })).toEqual({
      label: 'Güncel',
      tone: 'healthy',
      stalled: false,
    })
  })

  it('shows a write permission as on, never as waiting for a first run', () => {
    expect(syncPolicyHealthPresentation({ enabled: true, healthStatus: 'PERMISSION', lastSuccessAt: null })).toEqual({ label: 'İzin açık', tone: 'healthy', stalled: false })
  })

  it('shows an open-return scan with no open return as waiting, not late', () => {
    expect(syncPolicyHealthPresentation({ enabled: true, healthStatus: 'PAUSED_NO_OPEN_RETURNS', lastSuccessAt: '2026-10-01T10:00:00Z' })).toEqual({ label: 'Beklemede · Açık iade yok', tone: 'paused', stalled: false })
  })

  // Live 2 Dec 2026: Pazarama's open-order scan read "Güncelleme gecikti" 13 days after its last package was delivered.
  it('shows an open-order status scan with no open package as waiting, never as late or needing attention', () => {
    const policy = { enabled: true, healthStatus: 'PAUSED_NO_OPEN_PACKAGES', lastSuccessAt: '2026-11-18T23:14:05Z' }
    expect(syncPolicyHealthPresentation(policy)).toEqual({ label: 'Beklemede · Açık paket yok', tone: 'paused', stalled: false })
    expect(flowsNeedingAttention([policy])).toEqual([])
  })

  it('shows a stock reconciliation held by closed price/stock writes as waiting, not late', () => {
    expect(syncPolicyHealthPresentation({
      enabled: true,
      healthStatus: 'PAUSED_WRITES_OFF',
      lastSuccessAt: '2026-09-17T10:00:00Z',
      cursorProgressStatus: 'STALLED'
    })).toEqual({
      label: 'Otomatik Fiyat/Stok Yazma Kapalı',
      tone: 'paused',
      stalled: false
    })
  })
})
