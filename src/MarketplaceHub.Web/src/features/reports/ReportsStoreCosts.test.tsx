import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import type { ReportSales } from './report-format'

type Fixture = [string, unknown]
const fixtures = vi.hoisted(() => ({ list: [] as Fixture[], sales: undefined as unknown }))

vi.mock('../../shared/api', () => ({
  loadAllPages: vi.fn(async () => { throw new Error('connections not read') }),
  hubApi: vi.fn(async (path: string) => {
    const [pathname] = path.split('?')
    if (pathname === '/reports/sales') return structuredClone(fixtures.sales)
    const found = fixtures.list.find(([matcher]) => matcher.replace(/^GET /, '') === pathname)
    if (!found) throw new Error(`No fixture for ${path}`)
    return structuredClone(found[1])
  })
}))

import { ReportsPage } from './ReportsPage'
import { settleWhileBusy } from '../../test/render'

// The browser checks' own report (tests/visual/fixtures/reports.mjs), as in ReportsFigures.test.tsx.
const fixturePath = '../../../tests/visual/fixtures/reports.mjs'

let container: HTMLDivElement | null = null
let root: Root | null = null
let client: QueryClient | null = null
let report: ReportSales

beforeAll(async () => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-10-20T09:30:00+03:00'))
  fixtures.list = ((await import(/* @vite-ignore */ fixturePath)) as { reports: Fixture[] }).reports
  report = fixtures.list.find(([matcher]) => matcher.replace(/^GET /, '') === '/reports/sales')![1] as ReportSales
})
afterAll(() => { vi.useRealTimers() })
afterEach(() => { act(() => root?.unmount()); client?.clear(); container?.remove() })

async function open(sales: ReportSales) {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  fixtures.sales = sales
  container = document.createElement('div')
  document.body.append(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  root = createRoot(container)
  await act(async () => { root!.render(<QueryClientProvider client={client!}><MemoryRouter initialEntries={['/reports']}><ReportsPage /></MemoryRouter></QueryClientProvider>) })
  await settleWhileBusy(client, 4, 10)
  return container
}

// Plan 4.2: another shop's Shopify orders whose cargo and card fee nobody entered are unknown, never free.
describe('Raporlar without a Shopify shop’s order costs', () => {
  it('shows no profit, says how many orders lack them, and lists them under the bridge', async () => {
    const costs = report.costs!
    const page = await open({ ...report, costs: { ...costs, cargo: { ...costs.cargo!, storeCostsMissingOrders: 2 } } })
    const profit = page.querySelectorAll('.reports-kpis > div')[1]
    for (const text of ['—', 'Sipariş Masrafı Eksik', '2 Shopify siparişinin kargosu ve kart kesintisi bilinmiyor']) expect(profit.textContent).toContain(text)
    expect(page.querySelector('.reports-bridge-gaps')?.textContent).toContain('Shopify Sipariş Masrafları')
    expect(page.textContent).toContain('Adet Başına Kargo—')
  })

  it('shows the cargo as unknown, never ₺0,00, while no order’s cargo is known', async () => {
    const costs = report.costs!
    const nothing = { real: 0, billedOrders: 0, unbilledOrders: 0, estimated: 0, combined: 0, returnBilled: 0, platformReal: 0, platformBilledOrders: 0 }
    const page = await open({ ...report, costs: { ...costs, cargo: { ...costs.cargo!, ...nothing, platformOrders: 3, storeCostsMissingOrders: 3 }, unlinked: [] } })
    expect(page.querySelector('.reports-card-costlines')?.textContent).toMatch(/Kargo—/u)
  })
})
