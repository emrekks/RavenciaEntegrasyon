import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, expect, it, vi } from 'vitest'

// 28 Dec 2026: the Avrupa payout made that morning stood only in Geçmiş Ödemeler, while Genel Bakış's Bugünkü Hakediş counted it.
const today = '2026-12-28'
const group = (key: string, kind: string, region: string, day: string, amount: number, status: string) =>
  ({ key, kind, connectionId: 's1', platformCode: 'TRENDYOL', storeName: 'Ravencia', region, regionName: null, day, amount, linesAmount: null, records: 1, status, estimates: null, carried: null })
const due = group('due:today', 'PAYOUT_DAY', 'TR_GULF', today, 780, 'EXPECTED'), later = group('due:later', 'PAYOUT_DAY', 'TR_GULF', '2026-12-31', 400, 'EXPECTED')
const answer = {
  today, daysBack: 90, expected: 1180, expectedRecords: 2, unknown: 0, unknownRecords: 0, earlyPaymentsTaken: 0, earlyPayments: 0, pendingDelivery: 0, pendingDeliveryOrders: 0,
  paidUnread: 0, paidUnreadRecords: 0, otherCurrencies: null, next: due, lastPaid: null, regions: [], platforms: [], coverage: [], upcoming: [due, later],
  past: [group('payout:s1:2', 'PAYOUT', 'EUROPE', today, 1000, 'PAID'), group('payout:s1:1', 'PAYOUT', 'TR_GULF', '2026-12-24', 950, 'PAID')]
}
vi.mock('../../shared/api', () => ({ hubApi: vi.fn(async () => answer) }))

import { PayoutsReport } from './reports-page/PayoutsReport'
import { settleWhileBusy } from '../../test/render'

let root: Root | null = null
let container: HTMLDivElement | null = null
afterEach(() => { act(() => root?.unmount()); container?.remove() })

it('keeps today\'s payouts already made in Gelecek Ödemeler until the day ends, by their region and in the day\'s total', async () => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  const page = container = document.createElement('div')
  document.body.append(page)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  root = createRoot(page)
  await act(async () => { root!.render(<QueryClientProvider client={client}><MemoryRouter><PayoutsReport platforms={null} /></MemoryRouter></QueryClientProvider>) })
  await settleWhileBusy(client, 4, 15)
  const texts = (selector: string) => [...page.querySelectorAll(selector)].map(item => item.textContent)
  const headers = () => texts('.reports-payout-day > header')
  expect(headers()).toEqual([expect.stringContaining('28 Ara Pzt2026Kısmen Ödendi₺1.780,00'), expect.stringContaining('31 Ara Per2026Tahmini₺400,00')])
  const rows = texts('.reports-payout-row')
  expect(rows).toHaveLength(3)
  expect(rows[0]).toContain('Türkiye, Körfez')
  expect(rows[1]).toMatch(/Avrupa.*Ödendi₺1\.000,00/u)
  const past = [...page.querySelectorAll<HTMLElement>('.reports-payout-list [role="tab"]')].find(tab => tab.textContent?.includes('Geçmiş'))!
  await act(async () => { past.click() })
  expect(headers()).toEqual([expect.stringContaining('28 Ara Pzt2026Ödendi₺1.000,00'), expect.stringContaining('24 Ara Per2026Ödendi₺950,00')])
})
