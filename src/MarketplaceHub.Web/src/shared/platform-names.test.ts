import { describe, expect, it } from 'vitest'
import { comparePlatformCodes, connectionTitle, financeRecordOwner, isMarketplaceCode, knownPlatformName, platformDisplayName, platformDisplayNames, platformDisplayOrder, readsQuestions, saleStatusPlatformNames, takesSaleStatus } from './platform-names'

describe('the marketplaces whose finance records the reports read', () => {
  it('are the ones with an OrderCommissionSource in the API (PlatformProfile)', () => {
    expect(platformDisplayOrder.map(financeRecordOwner)).toEqual([null, 'Hepsiburada\'nın', 'N11\'in', 'Pazarama\'nın', null, null])
  })
})

describe('the marketplaces that open and close a product for sale from the panel', () => {
  it('are the ones the API takes (SaleStatusPlatforms)', () => {
    expect(platformDisplayOrder.filter(takesSaleStatus)).toEqual(['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY'])
    expect(saleStatusPlatformNames).toBe('Trendyol, Hepsiburada, N11, Pazarama, PttAVM, Shopify')
  })
})

describe('platform names', () => {
  it('names every platform one way', () => {
    expect(platformDisplayOrder.map(code => platformDisplayName(code))).toEqual(['Trendyol', 'Hepsiburada', 'N11', 'Pazarama', 'PttAVM', 'Shopify'])
    expect(platformDisplayName(' pttavm ')).toBe('PttAVM')
    expect(platformDisplayName('TRENDYOL_EFATURAM')).toBe('Trendyol E-Faturam')
  })

  it('leaves an unknown code as it is', () => {
    expect(knownPlatformName('ETSY')).toBeNull()
    expect(platformDisplayName('ETSY')).toBe('ETSY')
    expect(platformDisplayName(null, 'Pazar yeri')).toBe('Pazar yeri')
  })

  it('sorts codes in the display order, the invoice provider and unknown codes last', () => {
    expect(['SHOPIFY', 'ETSY', 'TRENDYOL_EFATURAM', 'PTTAVM', 'N11', 'TRENDYOL', 'PAZARAMA', 'HEPSIBURADA'].sort(comparePlatformCodes))
      .toEqual(['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY', 'TRENDYOL_EFATURAM', 'ETSY'])
  })

  it('reads the invoice provider card in full but keeps any other connection name', () => {
    expect(connectionTitle('TRENDYOL_EFATURAM', 'E-Faturam')).toBe('Trendyol E-Faturam')
    expect(connectionTitle('TRENDYOL_EFATURAM', 'Ravencia Fatura')).toBe('Ravencia Fatura')
    expect(connectionTitle('TRENDYOL', 'E-Faturam')).toBe('E-Faturam')
  })

  // What each replaced branch answered, for the seven codes and unknown, empty and mis-cased ones (13 Dec 2026).
  it.each([
    ['TRENDYOL', true, true, 'Trendyol'], ['HEPSIBURADA', true, true, 'Hepsiburada'], ['N11', true, true, 'N11'], ['PAZARAMA', true, true, 'Pazarama'],
    ['PTTAVM', true, false, 'Trendyol'], ['SHOPIFY', true, false, 'Trendyol'], ['TRENDYOL_EFATURAM', false, false, 'Trendyol'], ['ETSY', false, false, 'Trendyol'],
    ['', false, false, 'Trendyol'], ['trendyol', false, false, 'Trendyol'], [' N11', false, false, 'Trendyol']
  ] as const)('%s: marketplace %s, questions read %s, question screen name %s', (code, marketplace, questions, questionName) => {
    expect(isMarketplaceCode(code)).toBe(marketplace)
    expect(readsQuestions(code)).toBe(questions)
    expect(readsQuestions(code) ? platformDisplayNames[code] : 'Trendyol').toBe(questionName)
  })
})
