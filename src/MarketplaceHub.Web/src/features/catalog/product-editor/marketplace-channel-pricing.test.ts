import { describe, expect, it } from 'vitest'
import { channelPricingAfterOwnWrite, channelPricingAfterRefill, channelPricingInputs, copiedChannelPricing, emptyChannelPricingDraft, keptChannelPricingDrafts } from './marketplace-channel-pricing'

describe('marketplace channel pricing', () => {
  // A-6: a save whose N11 price was refused refills from the saved product, but N11's typed card stays.
  it('keeps the typed card of a marketplace whose price write failed through the refill', () => {
    const typed = { ty: { listPrice: '130', salePrice: '111' }, n11: { listPrice: '150', salePrice: '140' } }
    const kept = keptChannelPricingDrafts(typed, ['n11', 'pz'])
    expect(kept).toEqual({ n11: { listPrice: '150', salePrice: '140' } })
    expect(channelPricingAfterRefill({ ty: { listPrice: '130', salePrice: '111' }, n11: { listPrice: '120', salePrice: '110' } }, kept)).toEqual({ ty: { listPrice: '130', salePrice: '111' }, n11: { listPrice: '150', salePrice: '140' } })
    expect(keptChannelPricingDrafts(typed, [])).toBeNull()
    expect(channelPricingAfterRefill({ ty: { listPrice: '1', salePrice: '1' } }, null)).toEqual({ ty: { listPrice: '1', salePrice: '1' } })
  })

  it('shows 0 in both inputs while the switch is off', () => {
    expect(channelPricingInputs(undefined)).toEqual({ listPrice: '0', salePrice: '0' })
    expect(emptyChannelPricingDraft).toEqual({ listPrice: '0', salePrice: '0' })
  })

  it('shows the special price once one is set', () => {
    expect(channelPricingInputs({ listPrice: '799.9', salePrice: '649.9' })).toEqual({ listPrice: '799.9', salePrice: '649.9' })
  })

  it('leaves every switch off on a copy that sold at the main price', () => {
    const platforms = [
      { platform: 'Trendyol', platformCode: 'TRENDYOL', isLinked: true, connectionId: 'ty', listPrice: 699.9, salePrice: 549.9 },
      { platform: 'Shopify', platformCode: 'SHOPIFY', isLinked: true, connectionId: 'sh', listPrice: null, salePrice: null }
    ]
    expect(copiedChannelPricing(platforms, 699.9, 549.9)).toEqual({})
  })

  it('keeps a saved special price on a copy', () => {
    const platforms = [
      { platform: 'Hepsiburada', platformCode: 'HEPSIBURADA', isLinked: true, connectionId: 'hb', listPrice: 749.9, salePrice: 599.9 },
      { platform: 'N11', platformCode: 'N11', isLinked: true, connectionId: null, listPrice: 1, salePrice: 1 }
    ]
    expect(copiedChannelPricing(platforms, 699.9, 549.9)).toEqual({ hb: { listPrice: '749,9', salePrice: '599,9' } })
  })

  it('takes an own price written beside unsaved edits into the switches still as opened, never into one the person changed', () => {
    const own = (salePrice: string) => ({ listPrice: salePrice, salePrice })
    const saved = { ty: own('95'), hb: own('80'), n11: own('70'), pz: own('60') }
    const form = { channelPricing: { hb: own('75'), n11: own('72') }, base: { hb: own('75'), n11: own('71'), pz: own('61') }, opened: new Set(['hb', 'n11', 'pz']) }
    // ty: off as opened, now on. hb: on and untouched, its new price. n11: a price typed in its card. pz: switched off by hand.
    expect(channelPricingAfterOwnWrite(saved, ['ty', 'hb', 'n11', 'pz'], form)).toEqual({ ty: own('95'), hb: own('80') })
    expect(channelPricingAfterOwnWrite(saved, ['hb'], form)).toEqual({ hb: own('80') })
    expect(channelPricingAfterOwnWrite({}, ['ty'], form)).toEqual({})
  })
})
