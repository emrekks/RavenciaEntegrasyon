import { describe, expect, it } from 'vitest'
import { istanbulDateKey } from '../../shared/format-date'
import { nearestPayout } from './next-payout'
import type { PayoutGroup, Payouts } from '../reports/payouts'

const group = (key: string, platformCode: string, region: PayoutGroup['region'], day: string, amount: number, status: PayoutGroup['status']) =>
  ({ key, kind: 'PAYOUT', connectionId: key, platformCode, storeName: 'M', region, regionName: null, day, amount, linesAmount: amount, records: 1, status, estimates: null }) as PayoutGroup

type Data = Pick<Payouts, 'next' | 'regions' | 'platforms' | 'coverage' | 'past'>
const coverage = [{ connectionId: 'c', platformCode: 'N11', storeName: 'M', state: 'READ', lastSyncedAt: null }] as Payouts['coverage']
const paidToday = [group('p1', 'TRENDYOL', 'TR_GULF', '2026-12-03', 19008.39, 'PAID'), group('p2', 'TRENDYOL', 'AZ', '2026-12-03', 80.07, 'PAID')]
const otherDays = [group('y1', 'TRENDYOL', 'TR_GULF', '2026-12-02', 187233.9, 'PAID'), group('y2', 'N11', 'NONE', '2026-11-26', 8120.45, 'PAID')]
// 3 Dec: Trendyol paid (two storefronts), N11 1.553,61 and Pazarama 331,42 still pending.
const dayOfPayout: Data = {
  past: [...paidToday, ...otherDays], regions: [], coverage,
  next: group('n', 'N11', 'NONE', '2026-12-03', 1885.03, 'EXPECTED'),
  platforms: [{ platformCode: 'N11', nextDay: '2026-12-03', nextAmount: 1553.61 }, { platformCode: 'PAZARAMA', nextDay: '2026-12-03', nextAmount: 331.42 }] as Payouts['platforms'],
}
// The report has moved on: the next payout day is 8 Dec.
const afterwards: Data = { ...dayOfPayout, next: group('n', 'N11', 'NONE', '2026-12-08', 900, 'EXPECTED'), platforms: [{ platformCode: 'N11', nextDay: '2026-12-08', nextAmount: 900 }] as Payouts['platforms'] }

describe('nearestPayout', () => {
  it('on a payout day the card shows the whole day: 20.973,49 = paid 19.088,46 + pending 1.885,03, three marketplaces', () => {
    const result = nearestPayout(dayOfPayout, '2026-12-03')
    expect(result.state).toBe('known')
    if (result.state !== 'known') return
    expect(result).toMatchObject({ day: '2026-12-03', todayDay: true, amount: 20973.49 })
    expect([result.paid?.amount, result.paid?.pending, result.paid?.total]).toEqual([19088.46, 1885.03, 20973.49])
    expect(result.payers.sort()).toEqual(['N11', 'PAZARAMA', 'TRENDYOL'])
    expect(result.paid?.groups.map(item => item.label)).toEqual(['Türkiye, Körfez', 'Azerbaycan'])
  })

  it('23:59 Istanbul is still the day of the payout, 00:00 moves on to the next payout day', () => {
    expect(nearestPayout(dayOfPayout, istanbulDateKey(new Date('2026-12-03T20:59:00Z')))).toMatchObject({ day: '2026-12-03', todayDay: true, amount: 20973.49 })
    expect(nearestPayout(afterwards, istanbulDateKey(new Date('2026-12-03T21:00:00Z')))).toMatchObject({ day: '2026-12-08', todayDay: false, amount: 900, paid: null })
  })

  it('everything paid today and nothing pending: the paid total, no pending payer', () => {
    const result = nearestPayout(afterwards, '2026-12-03')
    expect(result.state === 'known' && [result.todayDay, result.amount, result.paid?.pending, result.platforms.length, result.payers]).toEqual([true, 19088.46, 0, 0, ['TRENDYOL']])
  })

  it('paid yesterday only: the next day as before, no paid note', () => {
    const result = nearestPayout({ ...afterwards, past: otherDays }, '2026-12-03')
    expect(result.state === 'known' && [result.todayDay, result.day, result.amount, result.paid]).toEqual([false, '2026-12-08', 900, null])
  })

  it('a payout day with nothing paid yet: today\'s pending amount, no paid note', () => {
    const result = nearestPayout({ ...dayOfPayout, past: otherDays }, '2026-12-03')
    expect(result.state === 'known' && [result.todayDay, result.amount, result.paid]).toEqual([true, 1885.03, null])
  })

  const region = (code: string, nextDay: string | null, nextAmount: number | null) => ({ region: code, nextDay, nextAmount })
  const fourthMonday = (regions: unknown[]): Data => ({
    past: [group('eu', 'TRENDYOL', 'EUROPE', '2026-12-28', 500.25, 'PAID'), group('pz', 'PAZARAMA', 'NONE', '2026-12-28', 40, 'PAID')], coverage,
    next: group('n', 'TRENDYOL', 'TR_GULF', '2026-12-28', 320.5, 'EXPECTED'), regions: regions as Payouts['regions'],
    platforms: [{ platformCode: 'TRENDYOL', nextDay: '2026-12-28', nextAmount: 320.5 }] as Payouts['platforms'],
  })

  it('names Trendyol\'s pending regions apart beside the Avrupa payout made that day, and the parts add up to the card', () => {
    const result = nearestPayout(fourthMonday([region('TR_GULF', '2026-12-28', 300.4), region('EUROPE', null, null), region('AZ', '2026-12-28', 20.1)]), '2026-12-28')
    if (result.state !== 'known') throw new Error('unknown')
    expect(result.platforms.map(item => [item.label, item.amount])).toEqual([['Türkiye, Körfez', 300.4], ['Azerbaycan', 20.1]])
    expect(result.paid?.groups.map(item => item.label)).toEqual(['Avrupa', ''])
    expect(result.payers).toEqual(['TRENDYOL', 'PAZARAMA'])
    expect(Math.round([...result.platforms, ...result.paid!.groups].reduce((sum, item) => sum + item.amount, 0) * 100) / 100).toBe(result.amount)
  })

  it('keeps Trendyol in one part when the regions paying that day do not add up to its amount', () => {
    const result = nearestPayout(fourthMonday([region('TR_GULF', '2026-12-28', 300.4), region('AZ', '2026-12-31', 20.1)]), '2026-12-28')
    expect(result.state === 'known' && result.platforms.map(item => [item.label, item.amount])).toEqual([['', 320.5]])
  })

  it('names one payer once when two of Trendyol\'s regions pay on a day to come', () => {
    const data = { ...fourthMonday([region('TR_GULF', '2026-12-28', 300.4), region('AZ', '2026-12-28', 20.1)]), past: [] }
    expect(nearestPayout(data, '2026-12-27')).toMatchObject({ todayDay: false, payers: ['TRENDYOL'], platforms: [{ label: 'Türkiye, Körfez' }, { label: 'Azerbaycan' }] })
  })
})
