import { describe, expect, it } from 'vitest'
import { optionText, orderProfitQuery, stateText, unknownProfit, type OrderProfit, summaryKpis } from './OrderProfitability'


describe('order profitability', () => {
  it('asks for the report\'s period and platforms, the search, the order and the page', () => {
    expect(orderProfitQuery({ from: '2026-09-25', to: '2026-10-25', platforms: ['TRENDYOL'], search: ' 1175 ', sort: 'profit', descending: false, page: 2 }))
      .toBe('dateFrom=2026-09-25&dateTo=2026-10-25&sort=profit&dir=asc&limit=50&after=bzEwMA&platforms=TRENDYOL&search=1175')
    expect(orderProfitQuery({ from: '2026-10-01', to: '2026-10-25', platforms: null, search: '', sort: 'date', descending: true, page: 0 }))
      .toBe('dateFrom=2026-10-01&dateTo=2026-10-25&sort=date&dir=desc&limit=50')
  })

  it('writes a variant\'s options and a returned order\'s state', () => {
    expect(optionText('Renk: Siyah | Beden: M')).toBe('Siyah, M')
    expect(optionText('Renk: Zümrüt | Beden: L | Astar Durumu: Astarsız | Kalıp: Regular | Menşei: TR')).toBe('Zümrüt, L')
    expect(optionText(null)).toBe('')
    expect(stateText.RETURNED).toBe('İade')
    expect(stateText.SOLD).toBeNull()
  })

  it('tells why an order\'s profit is unknown', () => {
    const cost = (key: string, amount: number | null) => ({ key, label: key, amount, estimated: true, source: null })
    expect(unknownProfit({ cost: null, costs: [] } as unknown as OrderProfit)).toBe('Maliyet eksik')
    expect(unknownProfit({ cost: 160, costs: [cost('commission', 96), cost('cargo', null)] } as unknown as OrderProfit)).toBe('Kargo bilinmiyor')
    // A commission nobody knows (no rate on the order nor of its store) is not taken as 0.
    expect(unknownProfit({ cost: 160, costs: [cost('commission', null), cost('cargo', 98.34)] } as unknown as OrderProfit)).toBe('Komisyon eksik')
  })
})


// L53-13, V5-1: the card's explanation tells the overview's margin by its real denominator (report-parts.tsx: profit / netRevenue).
it('explains the overview margin as a share of Net Ciro', () => {
  const page = { items: [], totalCount: 1, page: 0, pageSize: 50, amount: 100, profit: 10, margin: 10, missingCost: 0, missingCargo: 0, profitAmount: 100, profitOrders: 1 } as unknown as Parameters<typeof summaryKpis>[0]
  const tip = summaryKpis(page).find(item => item.key === 'margin')!.tip!
  expect(tip).toContain('Net Ciro\'ya')
  expect(tip).not.toContain('bütün satışlara')
})
