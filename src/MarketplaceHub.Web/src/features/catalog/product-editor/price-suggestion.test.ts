import { describe, expect, it } from 'vitest'
import { unitProfit } from '../../marketplace/integrations/unit-profit'
import { appliedPrices, evaluatePrice, psychologicalPrice, roundLabel, roundSuggestion, suggestPrice, type PriceSuggestionInput } from './price-suggestion'

const base: PriceSuggestionInput = { cost: 200, targetRate: 50, basis: 'cost', commissionRate: 20, cargo: 62, serviceFee: 13.19, vatRate: 20, vatIncluded: true }

describe('suggestPrice', () => {
  it('finds the price whose tariff profit is the wanted share of the cost (owner example: 200 TL, 50 %)', () => {
    const suggestion = suggestPrice(base)!
    expect(suggestion.price).toBeGreaterThan(490)
    expect(suggestion.price).toBeLessThan(510)
    // The same profit the commission tariff's ProfitBadge shows for that price.
    const { profit } = unitProfit(suggestion.grossPrice, suggestion.commission, 200, { cargo: 62, serviceFee: 13.19, vatRate: 20 })
    expect(profit).toBe(suggestion.profit)
    expect(Math.abs(profit - 100)).toBeLessThanOrEqual(0.01)
  })

  const cases: Array<Partial<PriceSuggestionInput>> = [
    {}, { cost: 160, vatRate: 10, cargo: 98.34, commissionRate: 21.5, targetRate: 63 }, { cost: 37.5, targetRate: 12.5, vatRate: 1 },
    { cost: 999.99, targetRate: 80, commissionRate: 8, cargo: 0 }, { cost: 120, targetRate: 35, vatIncluded: false }, { cost: 75, vatRate: 0, targetRate: 5 },
    { basis: 'sale', targetRate: 20 }, { basis: 'sale', targetRate: 7.5, vatIncluded: false, vatRate: 10 }, { basis: 'sale', cost: 0, targetRate: 15, cargo: 40 }
  ]
  it.each(cases)('round trip: the suggested price evaluates back to the target within a kuruş (%o)', overrides => {
    const input = { ...base, ...overrides }
    const suggestion = suggestPrice(input)!
    expect(suggestion).not.toBeNull()
    const again = evaluatePrice(suggestion.price, input)
    expect(again.profit).toBe(suggestion.profit)
    const target = input.basis === 'cost' ? input.cost * input.targetRate / 100 : again.grossPrice * input.targetRate / 100
    expect(Math.abs(again.profit - target)).toBeLessThanOrEqual(0.01)
  })

  it('adds the VAT on top when KDV Dahil mi is Hayır', () => {
    const included = suggestPrice(base)!
    const excluded = suggestPrice({ ...base, vatIncluded: false })!
    expect(Math.abs(excluded.grossPrice - included.grossPrice)).toBeLessThanOrEqual(0.02)
    expect(Math.abs(excluded.price * 1.2 - excluded.grossPrice)).toBeLessThanOrEqual(0.01)
  })

  it('has no price for a margin the fees never leave, nor for a cost target without a cost', () => {
    expect(suggestPrice({ ...base, basis: 'sale', targetRate: 90 })).toBeNull()
    expect(suggestPrice({ ...base, cost: 0 })).toBeNull()
    expect(suggestPrice({ ...base, commissionRate: 100 })).toBeNull()
  })
})

describe('appliedPrices', () => {
  it('raises an empty or lower list price to the sale price and leaves a higher one', () => {
    expect(appliedPrices(499.9, '')).toEqual({ salePrice: '499,9', listPrice: '499,9' })
    expect(appliedPrices(499.9, '450')).toEqual({ salePrice: '499,9', listPrice: '499,9' })
    expect(appliedPrices(499.9, '600')).toEqual({ salePrice: '499,9', listPrice: '600' })
  })
})

describe('a profit target in lira', () => {
  it('finds the price whose profit is the amount, cost or no cost', () => {
    for (const amount of [100, 37.5, 250]) {
      const found = suggestPrice({ ...base, targetKind: 'amount', targetRate: amount })!
      expect(Math.abs(found.profit - amount)).toBeLessThanOrEqual(0.02)
    }
    expect(suggestPrice({ ...base, cost: 0, targetKind: 'amount', targetRate: 50 })).not.toBeNull()
  })
})

describe('psychologicalPrice (Yuvarla)', () => {
  it.each([
    [892.19, 899], [899, 899], [899.01, 909], [1243.5, 1249], [43.1, 49], [0.5, 9], [9, 9], [9.01, 19], [10, 19], [1234567.89, 1234569], [100, 109], [198.99, 199], [199, 199]
  ])('%s becomes %s', (amount, expected) => { expect(psychologicalPrice(amount)).toBe(expected) })
  it('never goes below the amount and always ends in 9 (a sweep of every kuruş from 0,01 to 3.000,00)', () => {
    for (let cents = 1; cents <= 300_000; cents += 1) {
      const result = psychologicalPrice(cents / 100)
      if (result * 100 < cents || result % 10 !== 9 || result * 100 - cents >= 1000) throw new Error(`${cents} -> ${result}`)
    }
  })
  it('names the result without a Turkish suffix', () => {
    expect(roundLabel(899)).toBe('Yuvarla: 899 ₺')
    expect(roundLabel(1249)).toBe('Yuvarla: 1.249 ₺')
    expect(roundLabel(1234569)).toBe('Yuvarla: 1.234.569 ₺')
  })
})

describe('roundSuggestion', () => {
  it('rounds a VAT-included price up and costs it again with the same profit calculation', () => {
    const raw = suggestPrice(base)!
    const rounded = roundSuggestion(raw, base)!
    expect(rounded.price).toBe(psychologicalPrice(raw.price))
    expect(rounded.price % 10).toBe(9)
    expect(rounded.profit).toBeGreaterThanOrEqual(raw.profit)
    expect(rounded).toEqual(evaluatePrice(rounded.price, base))
  })
  it('rounds the gross the customer pays when VAT is excluded, so that gross is exactly ...9,00', () => {
    const input = { ...base, vatIncluded: false }
    const raw = suggestPrice(input)!
    const rounded = roundSuggestion(raw, input)!
    expect(rounded.grossPrice).toBe(psychologicalPrice(raw.grossPrice))
    expect(rounded.grossPrice % 10).toBe(9)
    expect(rounded.profit).toBeGreaterThanOrEqual(raw.profit)
    expect(rounded).toEqual(evaluatePrice(rounded.price, input))
  })
  it('keeps the gross exactly ...9,00 and never lowers the profit over many costs, rates and VAT rates', () => {
    for (const vatRate of [0, 1, 10, 20]) for (const vatIncluded of [true, false]) for (let cost = 31; cost < 700; cost += 13.37) {
      const input = { ...base, cost, vatRate, vatIncluded }
      const raw = suggestPrice(input)!
      const rounded = roundSuggestion(raw, input)
      if (!rounded) continue
      const paid = vatIncluded ? rounded.price : rounded.grossPrice
      expect(Math.round(paid * 100) % 1000).toBe(900)
      expect(rounded.profit).toBeGreaterThanOrEqual(raw.profit)
      expect(paid).toBeGreaterThanOrEqual(vatIncluded ? raw.price : raw.grossPrice)
    }
  })
  it('is off when the price already ends in 9,00', () => {
    const raw = evaluatePrice(899, base)
    expect(roundSuggestion(raw, base)).toBeNull()
    expect(roundSuggestion(evaluatePrice(899.01, base), base)!.price).toBe(909)
  })
})
