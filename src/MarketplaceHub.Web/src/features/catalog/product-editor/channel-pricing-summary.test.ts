import { describe, expect, it } from 'vitest'
import { channelPricingSummary } from './channel-pricing-summary'

const cards = ['Trendyol', 'Hepsiburada', 'n11'].map((name, index) => ({ name, connection: { id: `c${index}` } }))
const draft = { listPrice: '', salePrice: '' }

describe('the Pazaryerlerine Özel Fiyat row summary', () => {
  it('says all sell at the main price when none has an own price', () => {
    expect(channelPricingSummary(cards, {})).toBe('Tüm pazaryerleri ana fiyatla satılır.')
  })
  it('names the marketplaces with an own price and counts the rest', () => {
    expect(channelPricingSummary(cards, { c0: draft, c2: draft })).toBe('Özel fiyat: Trendyol, n11 · 1 pazaryeri ana fiyatla.')
  })
  it('says all sell at an own price when every one has it', () => {
    expect(channelPricingSummary(cards, { c0: draft, c1: draft, c2: draft })).toBe('Tüm pazaryerleri özel fiyatla satılır (3).')
  })
})
