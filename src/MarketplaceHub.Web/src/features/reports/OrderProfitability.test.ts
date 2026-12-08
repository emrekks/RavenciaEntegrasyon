import { describe, expect, it } from 'vitest'
import { optionText, orderProfitQuery, stateText, unknownProfit, type OrderProfit } from './OrderProfitability'


describe('order profitability', () => {
  it('asks for the report\'s period and platforms, the search, the order and the page', () => {
    expect(orderProfitQuery({ from: '2026-09-25', to: '2026-10-25', platforms: ['TRENDYOL'], search: ' 1175 ', sort: 'profit', descending: false, page: 2 }))
      .toBe('dateFrom=2026-09-25&dateTo=2026-10-25&sort=profit&dir=asc&limit=50&after=bzEwMA&platforms=TRENDYOL&search=1175')
    expect(orderProfitQuery({ from: '2026-10-01', to: '2026-10-25', platforms: null, search: '', sort: 'date', descending: true, page: 0 }))
      .toBe('dateFrom=2026-10-01&dateTo=2026-10-25&sort=date&dir=desc&limit=50')
  })

  it('writes a variant\'s options and a returned order\'s state', () => {
    expect(optionText('Renk: Siyah | Beden: M')).toBe('Siyah · M')
    expect(optionText('Renk: Zümrüt | Beden: L | Astar Durumu: Astarsız | Kalıp: Regular | Menşei: TR')).toBe('Zümrüt · L')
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

  // READONLY: the order's cost is null whatever the order is (CostVisibility), so a null cost is no reason.
  it('never names the cost as the reason for READONLY, whose cost the server leaves out', () => {
    const cost = (key: string, amount: number | null) => ({ key, label: key, amount, estimated: true, source: null })
    expect(unknownProfit({ cost: null, costs: [cost('commission', 96), cost('cargo', 98.34)] } as unknown as OrderProfit, true)).toBe('Kâr hesaplanamadı')
    expect(unknownProfit({ cost: null, costs: [cost('commission', 96), cost('cargo', null)] } as unknown as OrderProfit, true)).toBe('Kargo bilinmiyor')
    expect(unknownProfit({ cost: null, costs: [cost('commission', null), cost('cargo', 98.34)] } as unknown as OrderProfit, true)).toBe('Komisyon eksik')
    expect(unknownProfit({ cost: null, costs: [], unreadableLines: 1 } as unknown as OrderProfit, true)).toBe('Satır okunamadı')
  })
})
