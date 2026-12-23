import { describe, expect, it } from 'vitest'
import { addressDataText } from './order-page-helpers'

describe('the address text of an order without one', () => {
  // The panel only knows the address is empty, not why: no marketplace is said to have hidden it.
  it('says there is no address', () => {
    for (const platform of ['TRENDYOL', 'N11', 'HEPSIBURADA', 'PAZARAMA', 'PTTAVM']) expect(addressDataText({}, platform)).toBe('Adres bilgisi yok')
    expect(addressDataText({}, 'SHOPIFY')).toBe('Shopify adres bilgisi bulunamadı')
  })
})
