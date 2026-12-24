import { describe, expect, it } from 'vitest'
import { missingLine, profitLabel, type Money } from './report-parts'

// The owner's rule (24 Dec 2026): one name for the profit, by what the account knows.
const money = (patch: Partial<Money> = {}): Money => ({
  tax: 12, unlinked: 0, total: 350, deductions: [], deducted: 143, left: 207, cost: 80, costCoverage: 1, uncosted: 0, estimated: 0, estimate: '',
  profit: 115, margin: 0.4, description: '', gaps: { commission: false, platforms: [], lines: [] }, ...patch
})

describe('the profit is named by what is known', () => {
  it('Net Kâr when every cost and deduction is known', () => {
    expect([profitLabel(money()), missingLine(money())]).toEqual(['Net Kâr', ''])
    // A net VAT of zero is known.
    expect(profitLabel(money({ tax: 0 }))).toBe('Net Kâr')
  })

  it('Tahmini Net Kâr when a cost or a deduction is missing, naming the deductions', () => {
    expect(profitLabel(money({ uncosted: 1, estimated: 4, estimate: '1 adedin maliyeti eksik' }))).toBe('Tahmini Net Kâr')
    const unread = money({ tax: null, gaps: { commission: true, platforms: ['TRENDYOL'], lines: ['Reklam'] } })
    expect([profitLabel(unread), missingLine(unread)]).toEqual(['Tahmini Net Kâr', '\nDüşülemeyen: Komisyon, Kargo ve Hizmet Bedeli (Trendyol), Reklam, Net KDV.'])
  })

  it('keeps Tahmini Zarar for a loss, and the plain name where no profit is shown', () => {
    expect(profitLabel(money({ profit: -5 }))).toBe('Tahmini Zarar')
    expect([profitLabel(null), profitLabel(money({ profit: null, tax: null }))]).toEqual(['Net Kâr', 'Net Kâr'])
  })
})
