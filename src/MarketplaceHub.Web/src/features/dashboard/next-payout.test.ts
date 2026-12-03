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

  it('3 Dec: paid 19.008,39 + 80,07, pending 1.553,61 + 331,42, other days paid too: 19.088,46 + 1.885,03 = 20.973,49', () => {
    const raw = data([
      group('p1', 'TRENDYOL', 'TR_GULF', '2026-12-03', 19008.39, 'PAID'), group('p2', 'TRENDYOL', 'AZ', '2026-12-03', 80.07, 'PAID'),
      group('y1', 'TRENDYOL', 'TR_GULF', '2026-12-02', 187233.9, 'PAID'), group('y2', 'N11', 'NONE', '2026-11-26', 8120.45, 'PAID'),
    ])
    const result = nearestPayout({ ...raw, next: group('n', 'N11', 'NONE', '2026-12-03', 1885.03, 'EXPECTED'), platforms: [{ platformCode: 'N11', nextDay: '2026-12-03', nextAmount: 1553.61 }, { platformCode: 'PAZARAMA', nextDay: '2026-12-03', nextAmount: 331.42 }] as Payouts['platforms'] })
    expect(result.state === 'known' && [result.paid?.amount, result.paid?.pending, result.paid?.total]).toEqual([19088.46, 1885.03, 20973.49])
  })

  it('paid yesterday, nothing pending today: the next day carries no paid note', () => {
    const raw = data([group('y1', 'TRENDYOL', 'TR_GULF', '2026-12-02', 19088.46, 'PAID')])
    const result = nearestPayout({ ...raw, next: group('n', 'N11', 'NONE', '2026-12-05', 900, 'EXPECTED'), platforms: [{ platformCode: 'N11', nextDay: '2026-12-05', nextAmount: 900 }] as Payouts['platforms'] })
    expect(result.state === 'known' && result.paid).toBeNull()
  })

  it('has no paid part when nothing of that day is paid', () => {
    const result = nearestPayout(data([group('old', 'TRENDYOL', 'TR_GULF', '2026-11-26', 5, 'PAID')]))
    expect(result.state === 'known' && result.paid).toBeNull()
  })
})
