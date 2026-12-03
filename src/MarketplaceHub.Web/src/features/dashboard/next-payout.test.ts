import { describe, expect, it } from 'vitest'
import { nearestPayout } from './next-payout'
import type { PayoutGroup, Payouts } from '../reports/payouts'

const group = (key: string, platformCode: string, region: PayoutGroup['region'], day: string, amount: number, status: PayoutGroup['status']) =>
  ({ key, kind: 'PAYOUT', connectionId: key, platformCode, storeName: 'M', region, regionName: null, day, amount, linesAmount: amount, records: 1, status, estimates: null }) as PayoutGroup

const data = (past: PayoutGroup[]): Pick<Payouts, 'next' | 'regions' | 'platforms' | 'coverage' | 'past' | 'today'> => ({
  today: '2026-12-03', past,
  next: group('n', 'N11', 'NONE', '2026-12-03', 1885.03, 'EXPECTED'),
  regions: [],
  platforms: [{ platformCode: 'N11', nextDay: '2026-12-03', nextAmount: 1553.61 }, { platformCode: 'PAZARAMA', nextDay: '2026-12-03', nextAmount: 331.42 }] as Payouts['platforms'],
  coverage: [{ connectionId: 'c', platformCode: 'N11', storeName: 'M', state: 'READ', lastSyncedAt: null }],
})

describe('nearestPayout paid part', () => {
  it('adds the same day\'s paid groups of the report (kuruş for kuruş) beside the pending amount', () => {
    const result = nearestPayout(data([group('p1', 'TRENDYOL', 'TR_GULF', '2026-12-03', 19008.39, 'PAID'), group('p2', 'TRENDYOL', 'AZ', '2026-12-03', 80.07, 'PAID'), group('old', 'TRENDYOL', 'TR_GULF', '2026-11-26', 5, 'PAID')]))
    expect(result).toMatchObject({ state: 'known', day: '2026-12-03' })
    if (result.state !== 'known') return
    expect(result.amount).toBeCloseTo(1885.03, 2)
    expect(result.paid?.amount).toBe(19088.46)
    expect(result.paid?.today).toBe(true)
    expect(result.paid?.groups.map(item => item.label)).toEqual(['Türkiye, Körfez', 'Azerbaycan'])
  })

  it('has no paid part when nothing of that day is paid', () => {
    const result = nearestPayout(data([group('old', 'TRENDYOL', 'TR_GULF', '2026-11-26', 5, 'PAID')]))
    expect(result.state === 'known' && result.paid).toBeNull()
  })
})
