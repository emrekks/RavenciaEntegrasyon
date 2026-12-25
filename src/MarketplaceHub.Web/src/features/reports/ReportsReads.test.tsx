import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import type { PayoutGroup, PayoutLines, Payouts } from './payouts'
import type { ReportInventory, ReportSales } from './report-format'

// What the report says when a read behind it fails or a cost is missing, on the preview's report (tests/visual/fixtures).
type Fixture = [string, unknown]
const server = vi.hoisted(() => ({ answers: new Map<string, unknown>(), failing: new Set<string>() }))
vi.mock('../../shared/api', () => ({
  loadAllPages: vi.fn(async () => { throw new Error('connections not read') }),
  hubApi: vi.fn(async (path: string) => {
    const [name] = path.split('?')
    if (server.failing.has(name) || !server.answers.has(name)) throw new Error('Sunucu yanıt vermedi.')
    return structuredClone(server.answers.get(name))
  })
}))

import { ReportsPage } from './ReportsPage'
import { byText, cleanup, click, flush, render, waitFor } from '../../test/render'

const fixturePath = '../../../tests/visual/fixtures/reports.mjs'
let fixtures: Fixture[] = []
beforeAll(async () => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-10-20T09:30:00+03:00'))
  fixtures = ((await import(/* @vite-ignore */ fixturePath)) as { reports: Fixture[] }).reports
})
afterAll(() => { vi.useRealTimers() })
beforeEach(() => { server.failing.clear(); server.answers = new Map(fixtures.map(([matcher, answer]) => [matcher.replace(/^GET /, ''), answer])) })
afterEach(cleanup)

const answer = <T,>(path: string, edit: (value: T) => void) => { const value = structuredClone(server.answers.get(path)) as T; edit(value); server.answers.set(path, value) }
const open = async (search = '') => {
  const { host } = render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><MemoryRouter initialEntries={[`/reports${search}`]}><ReportsPage /></MemoryRouter></QueryClientProvider>)
  await waitFor(() => host.querySelector('.reports-kpis'))
  await act(async () => { await flush() })
  return host
}
const openRow = (page: HTMLElement, label: string) => {
  const row = [...page.querySelectorAll('.reports-bridge > li')].find(item => item.querySelector('.reports-bridge-label')?.textContent?.replace(/^[−+] /u, '') === label)!
  click(row.querySelector<HTMLButtonElement>('.reports-bridge-open')!)
  return document.querySelector('.reports-bridge-modal')!.textContent
}

describe('Raporlar when something could not be read or is missing', () => {
  it('says that the months\' profit rate could not be read, not that costs are missing (L53-8)', async () => {
    server.failing.add('/reports/profit-rate')
    const page = await open('?view=stock')
    const card = await waitFor(() => [...page.querySelectorAll('.reports-kpis > div')].find(item => item.textContent?.includes('kâr oranı okunamadı')))
    expect(card.textContent).toContain('Tahmini Kâr')
    expect(card.textContent).not.toContain('maliyeti girili')
  })

  it('says in the ad report\'s window that it could not be read, and reads it again on Şimdi Dene (L53-9)', async () => {
    server.failing.add('/reports/ad-report')
    const page = await open()
    click(await waitFor(() => [...page.querySelectorAll<HTMLButtonElement>('.reports-hero-card.is-ads button')].find(button => /Reklam Raporu/u.test(button.closest('li, div')?.textContent ?? '') && !button.classList.contains('reports-tip-mark'))))
    const modal = document.querySelector('.reports-ad-modal')!
    expect(modal.textContent).toContain('Veriler alınamadıSunucu yanıt vermedi.')
    expect(modal.textContent).not.toContain('Yükleniyor')
    server.failing.clear()
    server.answers.set('/reports/ad-report', { reports: [], stores: [], totals: null })
    click(byText(modal, 'button', 'Şimdi Dene'))
    await waitFor(() => modal.textContent?.includes('Rapor yüklenmedi.'))
  })

  it('shows no margin for a category with a unit without a cost, and no capital when none is known (L53-4)', async () => {
    answer<ReportInventory>('/reports/stock', stock => {
      const [first] = stock.categories
      stock.categories = [{ ...first, key: 'k', label: 'Kısmen Maliyetli', capital: 100, value: 500, units: 2, pricedUnits: 2, costedUnits: 1 }, { ...first, key: 'y', label: 'Maliyetsiz', capital: 0, value: 700, units: 2, pricedUnits: 2, costedUnits: 0 }]
    })
    const page = await open('?view=stock')
    const table = await waitFor(() => [...page.querySelectorAll('.reports-panel')].find(panel => panel.textContent?.includes('Kategori Bazlı Stok') && panel.querySelector('tbody')))
    const row = (label: string) => [...table.querySelectorAll('tbody tr')].find(item => item.textContent?.includes(label))?.textContent
    expect(row('Kısmen Maliyetli')).toContain('₺100,00₺500,00—')
    expect(row('Maliyetsiz')).toContain('—₺700,00—')
  })

  it('names the estimate that is taken off for the units without a cost, and the VAT of the advertising (L53-3, L22-3)', async () => {
    answer<ReportSales>('/reports/sales', report => { report.cost = { ...report.cost, keptQuantity: 100, costedQuantity: 97, coverage: 0.97 }; report.costs = { ...report.costs, netVat: { salesVat: 1000, productCostVat: 100, expenseVat: 200, net: 700 } } })
    const page = await open()
    await waitFor(() => page.querySelector('.reports-bridge'))
    const cost = openRow(page, 'Ürün Maliyeti')
    expect(cost).toMatch(/Maliyeti GirilmeyenTahminle düşülür: ₺[\d.,]+/u)
    expect(cost).not.toContain('Düşülmeyen')
    cleanup()
    const again = await open()
    await waitFor(() => again.querySelector('.reports-bridge'))
    expect(openRow(again, 'Net KDV')).toContain('Komisyon, kargo, hizmet bedeli ve reklam.')
  })

  // November 2026's cargo and commission lines: the estimate beside the records in the table, nowhere in the profit.
  it('shows the unbilled cargo and unsettled commission as estimates in the statement, the account unchanged', async () => {
    const read = async () => {
      const page = await open('?view=profit')
      await waitFor(() => page.querySelector('.reports-panel tbody'))
      const panels = [...page.querySelectorAll('.reports-panel')]
      const account = panels.find(item => item.textContent?.startsWith('Kâr Hesabı'))!.querySelector('dl')!.textContent
      const rows = [...panels.find(item => item.textContent?.includes('Trendyol Cari Hesap Kalemleri'))!.querySelectorAll('tbody tr')].map(row => [...row.querySelectorAll('td')].map(cell => cell.textContent))
      cleanup()
      return { account, rows }
    }
    const line = (category: string, label: string, orderLinked: number, estimated: number) => ({ category, label, isCost: true, amount: orderLinked + estimated, records: 5, orderLinked, estimated })
    const withLines = (cargo: number, commission: number) => answer<ReportSales>('/reports/sales', report => {
      report.costs = { ...report.costs!, lines: [...report.costs!.lines.filter(item => !['CARGO', 'COMMISSION'].includes(item.category)), line('CARGO', 'Kargo', 71691.22, cargo), line('COMMISSION', 'Komisyon', 200, commission)] }
    })
    withLines(0, 0)
    const before = await read()
    withLines(27928.56, 170.07)
    const after = await read()
    expect(after.rows.find(row => row[0] === 'Kargo')?.slice(1, 4)).toEqual(['₺99.619,78', '₺71.691,22', '₺27.928,56'])
    expect(after.rows.find(row => row[0] === 'Komisyon')?.[3]).toBe('₺170,07')
    for (const label of ['Komisyon', 'Kargo', 'Kesintiler']) expect(after.account).toContain(label)
    expect(after.account).toBe(before.account)
  })

  it('says how a marketplace without a statement table is counted', async () => {
    const page = await open('?view=profit')
    const pick = (name: string) => { click([...page.querySelectorAll<HTMLButtonElement>('.reports-segmented button')].find(button => button.textContent === name)!); return page.textContent }
    expect(pick('Hepsiburada')).toContain('Bu tablo yalnız Trendyol için hazırlanıyor. Hepsiburada\'nın kesintileri kâr hesabına kendi kayıtlarından, kaydı yoksa tahminle girer.')
    expect(pick('Shopify')).toContain('Shopify cari hesabı henüz okunmuyor; kesintileri tahminle girer.')
    // Trendyol's statement is read in general, only not in this selection.
    cleanup()
    answer<ReportSales>('/reports/sales', report => { report.costs = { ...report.costs!, source: 'estimate' } })
    const unread = await open('?view=profit')
    click([...unread.querySelectorAll<HTMLButtonElement>('.reports-segmented button')].find(button => button.textContent === 'Trendyol')!)
    const card = [...unread.querySelectorAll('.reports-panel')].find(panel => panel.textContent?.includes('Trendyol Cari Hesap Kalemleri'))!
    expect(card.textContent).toContain('Trendyol cari hesabı bu seçimde okunmadı.')
  })

  it('keeps the other marketplaces\' charges out of Trendyol\'s statement table', async () => {
    const statement = async () => {
      const page = await open('?view=profit')
      const panel = await waitFor(() => [...page.querySelectorAll('.reports-panel')].find(item => item.textContent?.includes('Trendyol Cari Hesap Kalemleri') && item.querySelector('tbody')))
      const rows = [...panel.querySelectorAll('tbody tr')].map(row => row.textContent)
      cleanup()
      return rows
    }
    const alone = await statement()
    expect(alone.some(row => row?.startsWith('Stopaj'))).toBe(true)
    // The same period with a Hepsiburada order in every line, and a line only Hepsiburada has.
    answer<ReportSales>('/reports/sales', report => {
      const lines = report.costs!.lines.map(line => ({ ...line, amount: line.amount + 50, orderLinked: line.orderLinked + 50, records: line.records + 1,
        trendyol: { amount: line.amount, records: line.records, orderLinked: line.orderLinked, estimated: line.estimated ?? 0 } }))
      report.costs = { ...report.costs!, lines: [...lines, { category: 'PAYMENT_FEE', label: 'Ödeme komisyonu', isCost: true, amount: 9, records: 0, orderLinked: 0, estimated: 9, trendyol: { amount: 0, records: 0, orderLinked: 0, estimated: 0 } }] }
    })
    expect(await statement()).toEqual(alone)
  })

  it('marks a paid Pazarama day as an estimate and lists the collected refund outside its total', async () => {
    const paid = (template: PayoutGroup): PayoutGroup => ({ ...template, key: 'paid:pz', kind: 'PAID_DAY', connectionId: 's-PAZARAMA', platformCode: 'PAZARAMA', storeName: 'Pazarama',
      region: 'NONE', regionName: null, day: '2026-10-14', amount: 488.6, linesAmount: 488.6, records: 1, status: 'PAID' })
    answer<Payouts>('/reports/payouts', payouts => { payouts.past = [paid(payouts.past[0])]; payouts.lastPaid = payouts.past[0] })
    answer<PayoutLines>('/reports/payouts/lines', lines => {
      const [sale, refund] = lines.items
      Object.assign(sale, { platformCode: 'PAZARAMA', transactionType: 'Ödeme Yapıldı', net: 488.6, status: 'PAID' })
      Object.assign(refund, { platformCode: 'PAZARAMA', transactionType: 'İade - Tahsil edildi', category: 'RETURN', net: -614.01, status: 'PAID' })
      Object.assign(lines, { net: 488.6, collected: -614.01 })
    })
    const page = await open('?view=payouts&hs=PAID')
    const row = await waitFor(() => page.querySelector<HTMLButtonElement>('.reports-payout-row'))
    expect(page.querySelector('.reports-payout-day > header')?.textContent).toContain('Ödendi₺488,60')
    expect(row.querySelector('.reports-payout-state')?.textContent).toBe('Tahmini')
    const last = [...page.querySelectorAll('.reports-kpis > div')].find(item => item.textContent?.includes('Son Ödeme'))
    expect(last?.textContent).toContain('Pazarama ödeme tutarını bildirmiyor')
    expect(last?.textContent).not.toContain('kendi bildirdiği tutarla')
    click(row)
    const table = await waitFor(() => page.querySelector('.reports-payout-lines'))
    expect(page.querySelector('.reports-payout-detail [role="note"]')?.textContent).toContain('hangi ödemeden alındığı bilinmiyor')
    expect([...table.querySelectorAll('tbody th')].map(cell => cell.textContent)).toEqual(['Ödeme Yapıldı', 'Tahsil Edilen İade'])
    expect(table.querySelector('tbody tr:last-child td:last-child')?.textContent).toContain('614,01')
    expect(table.querySelector('tfoot')?.textContent).toBe('2 kayıt, tahsil edilen iade toplama katılmadı₺488,60')
  })
})
