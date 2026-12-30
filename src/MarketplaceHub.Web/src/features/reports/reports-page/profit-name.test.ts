import { describe, expect, it } from 'vitest'
import type { ReportCosts, ReportSales } from '../report-format'
import { profitLabel, profitSentence, profitTip } from './profit-name'
import { moneyBreakdown, profitSteps } from './report-parts'

// The owner's rule (24 Dec 2026): "Net Kâr" only when every product cost and deduction is a real figure, read here from the
// server's answer. The base period: one Trendyol order whose commission, cargo and fees all came from the statement.
type Commission = NonNullable<ReportCosts['commission']>
type Cargo = NonNullable<ReportCosts['cargo']>
type Patch = { commission?: Partial<Commission>; cargo?: Partial<Cargo>; costs?: Partial<ReportCosts>; coverage?: number; costedQuantity?: number; costTotal?: number }

const account = ({ commission, cargo, costs, coverage = 1, costedQuantity = 20, costTotal = 80 }: Patch = {}) => {
  const data = {
    summary: { grossSales: 350, returnedAmount: 0, netRevenue: 350, ordersWithAmount: 1, ordersWithoutAmount: 0 },
    commission: { coveredRevenue: 350, coverage, estimatedCommission: 40, estimatedPayout: 310, effectiveRate: 0.1 },
    cost: { keptQuantity: 20, costedQuantity, coverage: costedQuantity / 20, costTotal, costedRevenue: 350, keptRevenue: 350 },
    platforms: [{ key: 'TRENDYOL', label: 'TRENDYOL', known: true, orders: 1 }],
    costs: {
      source: 'trendyol-finance',
      commission: { real: 40, realOrders: 1, estimatedForSettled: 40, estimatedForUnsettled: 0, combined: 40, missingOrders: 0, ...commission },
      cargo: { real: 30, billedOrders: 1, unbilledOrders: 0, averagePerOrder: 30, sampleOrders: 10, estimated: 0, combined: 30, platformOrders: 0, platformEstimated: 0, unbilledReturns: 0, unestimatedOrders: 0, ...cargo },
      lines: [{ category: 'SERVICE_FEE', label: 'Hizmet', isCost: true, amount: 10, records: 1, orderLinked: 10, estimated: 0 }],
      netVat: { salesVat: 30, productCostVat: 10, expenseVat: 8, net: 12 }, channels: [], products: [], ...costs
    }
  } as unknown as ReportSales
  return moneyBreakdown(data, profitSteps(data))!
}
const named = (patch?: Patch) => { const money = account(patch); return [profitLabel(money), profitTip(money).split('\n').slice(1).join(' ')] }

describe('the profit is named by what its figures are', () => {
  it('Net Kâr, without "tahmini" in its sentence, when every cost and deduction is a real figure', () => {
    expect(account().profit).toBe(178)
    expect(named()).toEqual(['Net Kâr', ''])
    expect(profitSentence(account())).toBe('Tüm kesintiler, ürün maliyeti ve reklam düşüldükten sonra kalan kâr.')
  })

  it('Tahmini Net Kâr when a deduction is an estimate, naming it', () => {
    // Trendyol's cargo not billed yet, and the other marketplaces' cargo, always from their tariffs.
    expect(named({ cargo: { unbilledOrders: 1, estimated: 25, combined: 55 } })).toEqual(['Tahmini Net Kâr', 'Tahmin: Kargo.'])
    expect(named({ cargo: { platformOrders: 2, platformEstimated: 50, estimated: 50, combined: 80 } })).toEqual(['Tahmini Net Kâr', 'Tahmin: Kargo.'])
    // Every order of the other platforms charged by its marketplace's own record: nothing is an estimate.
    expect(named({ cargo: { platformOrders: 2, platformBilledOrders: 2, platformReal: 50, combined: 80 } })).toEqual(named({}))
    const several = { commission: { estimatedForUnsettled: 5, combined: 45 }, costs: { lines: [{ category: 'STOPPAGE', label: 'Stopaj', isCost: true, amount: 1, records: 0, orderLinked: 0, estimated: 1 }] } }
    // A country that could not be read: the VAT of its sale is assumed.
    expect(named({ costs: { netVat: { salesVat: 30, productCostVat: 10, expenseVat: 8, net: 12, unknownCountryOrders: 1 } } })).toEqual(['Tahmini Net Kâr', 'Tahmin: Net KDV.'])
    expect(named(several)).toEqual(['Tahmini Net Kâr', 'Tahmin: Komisyon, Stopaj.'])
    expect(profitSentence(account(several))).toContain('kalan tahmini kâr.')
  })

  // A shop may type 0: the amount is 0, but no marketplace has said so yet.
  it('Tahmini Net Kâr when the shop typed 0 for a deduction still waiting for its record', () => {
    expect(named({ cargo: { unbilledOrders: 1 } })).toEqual(['Tahmini Net Kâr', 'Tahmin: Kargo.'])
    expect(named({ cargo: { unbilledReturns: 1 } })).toEqual(['Tahmini Net Kâr', 'Tahmin: Kargo.'])
    expect(named({ costs: { lines: [{ category: 'SERVICE_FEE', label: 'Hizmet', isCost: true, amount: 0, records: 0, orderLinked: 0, estimated: 0, typedOrders: 2 }] } })).toEqual(['Tahmini Net Kâr', 'Tahmin: Hizmet Bedeli.'])
    expect(named({ commission: { typedOrders: 1 } })).toEqual(['Tahmini Net Kâr', 'Tahmin: Komisyon.'])
  })

  it('Tahmini Net Kâr when the commission of some orders is unknown', () => {
    expect(named({ commission: { missingOrders: 3 } })).toEqual(['Tahmini Net Kâr', 'Düşülemeyen: Komisyon (bir kısmı).'])
    expect(named({ coverage: 0.8 })).toEqual(['Tahmini Net Kâr', 'Düşülemeyen: Komisyon (bir kısmı).'])
  })

  it('Tahmini Net Kâr when some orders\' cargo could not even be estimated', () => {
    expect(named({ cargo: { unbilledOrders: 3, unestimatedOrders: 3 } })).toEqual(['Tahmini Net Kâr', 'Düşülemeyen: Kargo (3 sipariş).'])
    expect(named({ cargo: { unbilledOrders: 2, estimated: null } })).toEqual(['Tahmini Net Kâr', 'Düşülemeyen: Kargo (2 sipariş).'])
  })

  it('Tahmini Net Kâr when a product cost or the whole statement is missing', () => {
    expect(named({ costedQuantity: 19 })[0]).toBe('Tahmini Net Kâr')
    expect(named({ costs: { source: 'estimate', commission: null, cargo: null, lines: [], netVat: null } })).toEqual(['Tahmini Net Kâr',
      'Tahmin: Komisyon. Düşülemeyen: Kargo Faturası, Hizmet Bedeli, Stopaj, Reklam, Ceza, Net KDV.'])
  })

  it('names a loss by the same rule', () => {
    expect([profitLabel(account({ costTotal: 900 })), profitSentence(account({ costTotal: 900 }))]).toEqual(['Net Zarar', 'Tüm kesintiler, ürün maliyeti ve reklam düşülünce satışı aşan zarar.'])
    const guessed = account({ costTotal: 900, cargo: { estimated: 25, unbilledOrders: 1, combined: 55 } })
    expect([profitLabel(guessed), profitSentence(guessed)]).toEqual(['Tahmini Zarar', 'Tüm kesintiler, ürün maliyeti ve reklam düşülünce satışı aşan tahmini zarar.'])
  })

  it('keeps the plain name where no profit is shown', () => {
    expect([profitLabel(null), profitLabel(account({ costedQuantity: 5 }))]).toEqual(['Net Kâr', 'Net Kâr'])
  })
})
