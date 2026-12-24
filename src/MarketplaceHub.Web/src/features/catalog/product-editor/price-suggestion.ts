import { kurus, unitProfit, type UnitProfitCosts } from '../../marketplace/integrations/unit-profit'
import { readMoneyField } from './seeded-fields'
import { priceFieldText } from '../quick-price-edit'

// The product editor's "Hesapla" window: the selling price that leaves a wanted profit, worked out with the commission
// tariff's own profit calculation (unitProfit: commission, cost, cargo, service fee, 1 % withholding tax, net VAT).

// "Maliyete Göre": profit ÷ product cost (the reports' Maliyete Göre Kâr); "Satışa Göre": profit ÷ the price the
// customer pays (the reports' Kâr Marjı).
export type PriceTargetBasis = 'cost' | 'sale'
// The target as a rate (% of the cost or of the sale, as basis says) or as a fixed profit in lira per unit.
export type PriceTargetKind = 'rate' | 'amount'

export type PriceSuggestionInput = {
  cost: number
  // The rate (%) when targetKind is 'rate' (the default), the profit in lira when it is 'amount'.
  targetRate: number
  basis: PriceTargetBasis
  targetKind?: PriceTargetKind
  commissionRate: number
  cargo: number
  serviceFee: number
  // N11 and PttAVM take their service fee as a share (%) of the price the customer pays.
  serviceFeeRate?: number
  vatRate: number
  // KDV Dahil mi: the price typed in Satış Fiyatı holds the VAT (Evet) or the VAT is added on top of it (Hayır).
  vatIncluded: boolean
}

export type PriceSuggestion = {
  // The price as Satış Fiyatı takes it (with or without VAT, as KDV Dahil mi says) and what the customer pays.
  price: number
  grossPrice: number
  commission: number
  profit: number
  onCost: number | null
  margin: number | null
  costs: UnitProfitCosts
}

// The platform service fee per order the reports and the tariff use (ReportCosts.PlatformServiceFeePerOrder: 10.99 TL
// + 20 % VAT).
export const DEFAULT_SERVICE_FEE = 13.19
// No tariff is known for a product not on a store yet; a common marketplace commission the user can change.
export const DEFAULT_COMMISSION_RATE = 21.5
export const DEFAULT_CARGO = 100
export const DEFAULT_VAT_RATE = 20

const grossOf = (price: number, input: Pick<PriceSuggestionInput, 'vatIncluded' | 'vatRate'>) =>
  input.vatIncluded ? kurus(price) : kurus(price * (100 + input.vatRate) / 100)

// The profit of a price typed in Satış Fiyatı, costed as the tariff's ProfitBadge costs it.
export function evaluatePrice(price: number, input: Omit<PriceSuggestionInput, 'targetRate' | 'basis' | 'targetKind'>): PriceSuggestion {
  const entered = kurus(price)
  const grossPrice = grossOf(entered, input)
  const commission = kurus(grossPrice * input.commissionRate / 100)
  const serviceFee = input.serviceFee + kurus(grossPrice * (input.serviceFeeRate ?? 0) / 100)
  const { profit, costs } = unitProfit(grossPrice, commission, input.cost, { cargo: input.cargo, serviceFee, vatRate: input.vatRate })
  return {
    price: entered, grossPrice, commission, profit, costs,
    onCost: input.cost > 0 ? kurus(profit / input.cost * 100) : null,
    margin: grossPrice > 0 ? kurus(profit / grossPrice * 100) : null
  }
}

// The profit the target asks of a price: a share of the cost, or a share of the price the customer pays.
const targetProfit = (input: PriceSuggestionInput, grossPrice: number) =>
  input.targetKind === 'amount' ? input.targetRate
  : input.basis === 'cost' ? input.cost * input.targetRate / 100 : grossPrice * input.targetRate / 100

// The price (to the kuruş) whose profit comes closest to the target; null when no price reaches it (the fees take a
// larger share of every lira than the target leaves, or a cost-based target without a cost).
export function suggestPrice(input: PriceSuggestionInput): PriceSuggestion | null {
  const values = [input.cost, input.targetRate, input.commissionRate, input.cargo, input.serviceFee, input.serviceFeeRate ?? 0, input.vatRate]
  if (values.some(value => !Number.isFinite(value) || value < 0) || input.commissionRate >= 100) return null
  if (input.targetKind !== 'amount' && input.basis === 'cost' && input.cost <= 0) return null
  const gap = (price: number) => { const result = evaluatePrice(price, input); return { result, gap: result.profit - targetProfit(input, result.grossPrice) } }
  // The profit is linear in the price but for the kuruş rounding: a straight line through two prices finds the point,
  // then the kuruş around it settle the rounding.
  const low = gap(0).gap
  const high = gap(100_000).gap
  const slope = (high - low) / 100_000
  if (slope <= 0) return null
  const estimate = kurus(-low / slope)
  if (!(estimate > 0) || estimate > 100_000_000) return null
  let best: { result: PriceSuggestion; gap: number } | null = null
  for (let step = -20; step <= 20; step += 1) {
    const price = kurus(estimate + step / 100)
    if (price <= 0) continue
    const candidate = gap(price)
    // The closest; on a tie the one that does not fall short of the target.
    if (!best || Math.abs(candidate.gap) < Math.abs(best.gap) - 1e-9 || (Math.abs(Math.abs(candidate.gap) - Math.abs(best.gap)) <= 1e-9 && candidate.gap > best.gap)) best = candidate
  }
  return best?.result ?? null
}

// Fiyatı Uygula: the sale price, and a list price raised to it when it is empty or lower (left alone otherwise).
export function appliedPrices(suggested: number, listPrice: string): { salePrice: string; listPrice: string } {
  const sale = priceFieldText(kurus(suggested))
  // The form's list price as Kaydet reads it: a loaded 631,104 is 631.104, not an unreadable entry (review 23 Nov).
  const list = listPrice.trim() === '' ? 0 : readMoneyField('listPrice', listPrice)
  return { salePrice: sale, listPrice: listPrice.trim() === '' || !Number.isFinite(list) || list < kurus(suggested) ? sale : listPrice }
}

// Yuvarla (owner, 17 Dec 2026): the first whole lira ending in 9 that is not below the amount, 00 kuruş (892,19 → 899; 899,00 → 899;
// 899,01 → 909). Worked in kuruş so no float error creeps in; never down, so the wanted profit is never reduced.
export function psychologicalPrice(amount: number): number {
  const lira = Math.ceil(Math.round(amount * 100) / 100)
  return (lira + (9 - (lira % 10) + 10) % 10)
}

const endsInNine = (amount: number) => { const cents = Math.round(amount * 100); return cents % 1000 === 900 }

// The number the customer pays is the psychological one: with VAT included that is the typed price, with VAT excluded it is the gross.
const customerPays = (suggestion: PriceSuggestion, input: Pick<PriceSuggestionInput, 'vatIncluded'>) => input.vatIncluded ? suggestion.price : suggestion.grossPrice

// The suggestion carried up to the next psychological price, costed again by evaluatePrice (the one profit calculation); null when it
// already ends in 9,00. With VAT excluded the net price is derived from the rounded gross; a gross no whole-kuruş net reaches (the VAT
// makes the gross step 1,1 to 1,2 kuruş) moves on to the next ending in 9.
export function roundSuggestion(suggestion: PriceSuggestion, input: Omit<PriceSuggestionInput, 'targetRate' | 'basis' | 'targetKind'>): PriceSuggestion | null {
  if (endsInNine(customerPays(suggestion, input))) return null
  for (let target = psychologicalPrice(customerPays(suggestion, input)), tries = 0; tries < 20; target += 10, tries += 1) {
    if (input.vatIncluded) return evaluatePrice(target, input)
    const net = kurus(target * 100 / (100 + input.vatRate))
    for (const step of [0, -0.01, 0.01, -0.02, 0.02]) {
      const result = evaluatePrice(kurus(net + step), input)
      if (Math.round(result.grossPrice * 100) === target * 100) return result
    }
  }
  return null
}

// The "Yuvarla" button's label names the result: no suffix to get right ("899 ₺'ye", "1.249 ₺'ye", "9 ₺'ye" differ).
export const roundLabel = (rounded: number) => `Yuvarla: ${new Intl.NumberFormat('tr-TR', { maximumFractionDigits: 0 }).format(rounded)} ₺`
