import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'

// Figures that read as something they are not: the two cargo figures' names, the cost that is deducted by estimate and
// the stock without a cost. The answers are the preview's own (tests/visual/fixtures), bent per test.
type Fixture = [string, unknown]
const fixtures = vi.hoisted(() => ({ list: [] as Fixture[], change: {} as Record<string, (answer: never) => void> }))

vi.mock('../../shared/api', () => ({
  loadAllPages: vi.fn(async () => { throw new Error('connections not read') }),
  hubApi: vi.fn(async (path: string) => {
    const [pathname] = path.split('?')
    const found = fixtures.list.find(([matcher]) => matcher.replace(/^GET /, '') === pathname)
    if (!found) throw new Error(`No fixture for ${path}`)
    const answer = structuredClone(found[1])
    fixtures.change[pathname]?.(answer as never)
    return answer
  })
}))

import { ReportsPage } from './ReportsPage'
import { cleanup, render, settleWhileBusy } from '../../test/render'
import type { ReportInventory, ReportSales } from './report-format'

const fixturePath = '../../../tests/visual/fixtures/reports.mjs'

beforeAll(async () => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-10-20T09:30:00+03:00'))
  fixtures.list = ((await import(/* @vite-ignore */ fixturePath)) as { reports: Fixture[] }).reports
})
afterAll(() => { vi.useRealTimers() })
afterEach(() => { cleanup(); fixtures.change = {} })

async function open(search: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[`/reports${search}`]}><ReportsPage /></MemoryRouter></QueryClientProvider>)
  await settleWhileBusy(client, 4, 15)
  return host
}

describe('Raporlar figures say what they are', () => {
  it('names the tariff in the statement as a tariff, not as the cargo per order', async () => {
    const page = await open('?view=profit')
    const terms = [...page.querySelectorAll('.reports-ledger-panel dt')].map(term => term.textContent)
    expect(terms).toContain('Güncel Kargo Tarifesi')
    expect(terms).not.toContain('Sipariş Başına Kargo')
  })

  it('says the units without a cost are deducted by estimate', async () => {
    fixtures.change['/reports/sales'] = (answer: ReportSales) => { Object.assign(answer.cost, { keptQuantity: 100, costedQuantity: 97, coverage: 0.97, costTotal: 9700, costedRevenue: 19400, keptRevenue: 20000 }) }
    const page = await open('?view=profit')
    const row = [...page.querySelectorAll('.reports-bridge > li')].find(item => item.querySelector('.reports-bridge-label')?.textContent === '− Ürün Maliyeti')!
    await act(async () => { row.querySelector<HTMLButtonElement>('.reports-bridge-open')!.click() })
    const window = document.querySelector('.reports-bridge-modal')!.textContent
    expect(window).toContain('Tahmin Edilen3 adet, Tahmini Ürün Maliyeti satırında')
    expect(window).not.toContain('Düşülmeyen')
  })

  it('shows no capital and no margin for stock that carries no cost', async () => {
    fixtures.change['/reports/stock'] = (answer: ReportInventory) => {
      Object.assign(answer.categories[0], { label: 'Maliyetsiz', capital: 0, costedUnits: 0 })
      Object.assign(answer.categories[1], { label: 'Yarım', costedUnits: answer.categories[1].units - 1 })
      Object.assign(answer.summary, { capital: 0, missingCostUnits: answer.summary.units })
    }
    const page = await open('?view=stock')
    const panel = [...page.querySelectorAll('.reports-panel')].find(item => item.querySelector('h2')?.textContent?.startsWith('Kategori Bazlı Stok'))!
    const headers = [...panel.querySelectorAll('thead th')].map(cell => cell.textContent?.trim() ?? '')
    const cell = (label: string, header: string) => [...panel.querySelectorAll('tbody tr')].find(row => row.textContent?.includes(label))!.children[headers.findIndex(text => text.startsWith(header))].textContent
    expect([cell('Maliyetsiz', 'Sermaye'), cell('Maliyetsiz', 'Marj')]).toEqual(['—', '—'])
    expect(cell('Yarım', 'Marj')).toBe('—')
    const capital = [...page.querySelectorAll('.reports-kpis > div')].find(item => item.textContent?.includes('Stoktaki Sermaye'))!
    expect(capital.textContent).toContain('—')
    expect(capital.textContent).not.toContain('₺0')
  })
})
