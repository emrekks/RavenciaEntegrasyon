import { describe, expect, it } from 'vitest'
import { everyVariantStaged } from './marketplace-channel-pricing'

const row = (key: string, offered: boolean) => ({ key, platformStatuses: [{ connectionId: 'ty', offerId: offered ? `o-${key}` : null }, { connectionId: 'n11', offerId: `n-${key}` }] })
const price = { listPrice: 80, salePrice: 80 }

describe('everyVariantStaged', () => {
  it('does not wait for a variant without an offer there, whose cell takes no price', () => {
    const rows = [row('s', true), row('m', true), row('xl', false)]
    expect(everyVariantStaged(rows, { 's:ty': price, 'm:ty': price }, 'ty')).toBe(true)
    expect(everyVariantStaged(rows, { 's:ty': price }, 'ty')).toBe(false)
    expect(everyVariantStaged(rows, { 's:n11': price, 'm:n11': price }, 'n11')).toBe(false)
  })

  it('is false with nothing staged or no variant at all', () => {
    expect(everyVariantStaged([row('s', false)], {}, 'ty')).toBe(false)
    expect(everyVariantStaged([], {}, 'ty')).toBe(false)
  })
})
