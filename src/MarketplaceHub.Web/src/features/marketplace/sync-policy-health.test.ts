import { describe, expect, it } from 'vitest'
import { flowsNeedingAttention, syncPolicyHealthPresentation } from './sync-policy-health'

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
    expect(syncPolicyHealthPresentation({ enabled: true, healthStatus: 'PAUSED_WRITES_OFF', lastSuccessAt: '2026-09-17T10:00:00Z', cursorProgressStatus: 'STALLED' })).toEqual({ label: 'Otomatik Fiyat/Stok Yazma Kapalı', tone: 'paused', stalled: false })
  })
})
