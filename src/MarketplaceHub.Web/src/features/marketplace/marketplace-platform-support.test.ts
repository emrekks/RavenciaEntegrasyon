import { describe, expect, it } from 'vitest'
import {
  isActiveMarketplaceConnection,
  isMarketplacePlatformSelected,
  isOrderMarketplacePlatform,
  marketplacePlatformOptions,
  supportsSyncPolicy,
  supportsSyncPolicyManagement,
  syncIntervalText,
  syncPolicyIntervalChoices
} from './marketplace-platform-support'

describe('Hepsiburada marketplace workspace support', () => {
  it('includes Hepsiburada in order platform filters', () => {
    expect(isOrderMarketplacePlatform('HEPSIBURADA')).toBe(true)
    expect(isOrderMarketplacePlatform(' hepsiburada ')).toBe(true)
    expect(isOrderMarketplacePlatform('TRENDYOL')).toBe(true)
    expect(isOrderMarketplacePlatform('TRENDYOL_EFATURAM')).toBe(false)
  })

  it('keeps supported platforms available in filters before their data is loaded', () => {
    const options = marketplacePlatformOptions([])

    expect(options.map(option => option.value)).toEqual(['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY'])
    expect(options.find(option => option.value === 'HEPSIBURADA')?.label).toBe('Hepsiburada')
  })

  it('does not treat the Trendyol e-invoice provider as an order platform', () => {
    const options = marketplacePlatformOptions([{ platformCode: 'TRENDYOL_EFATURAM', displayName: 'Stage E-Faturam' }])

    expect(options.some(option => option.value === 'TRENDYOL_EFATURAM')).toBe(false)
  })

  it('uses connection labels and compares normalized platform codes', () => {
    const options = marketplacePlatformOptions([{ platformCode: 'hepsiburada', displayName: 'Ravencia HB' }])

    expect(options.find(option => option.value === 'HEPSIBURADA')?.label).toBe('Ravencia HB')
    expect(isMarketplacePlatformSelected(['HEPSIBURADA'], 'hepsiburada')).toBe(true)
    expect(isMarketplacePlatformSelected(['SHOPIFY'], 'hepsiburada')).toBe(false)
  })

  it('takes no name from a passive store', () => {
    const options = marketplacePlatformOptions([{ platformCode: 'HEPSIBURADA', displayName: 'Ravencia HB', status: 'ACTIVE' }, { platformCode: 'HEPSIBURADA', displayName: 'SIT Hepsiburada', status: 'DISABLED' }])
    expect(options.find(option => option.value === 'HEPSIBURADA')?.label).toBe('Ravencia HB')
    expect(options.some(option => option.label === 'SIT Hepsiburada')).toBe(false)
  })

  it('shows every platform when no checkboxes are selected', () => {
    expect(isMarketplacePlatformSelected([], 'HEPSIBURADA')).toBe(true)
    expect(isMarketplacePlatformSelected(null, 'SHOPIFY')).toBe(true)
  })

  it('offers verified Hepsiburada connections in the order sync source list', () => {
    expect(isActiveMarketplaceConnection({ platformCode: ' hepsiburada ', status: ' verified ' })).toBe(true)
    expect(isActiveMarketplaceConnection({ platformCode: 'HEPSIBURADA', status: 'DISCONNECTED' })).toBe(false)
    expect(isActiveMarketplaceConnection({ platformCode: 'TRENDYOL_EFATURAM', status: 'VERIFIED' })).toBe(false)
  })

  it('exposes read-only Hepsiburada order lifecycle synchronization', () => {
    expect(supportsSyncPolicyManagement('HEPSIBURADA')).toBe(true)
    expect([
      'ORDERS',
      'ORDER_RECOVERY',
      'ORDER_LIFECYCLE',
      'ORDER_INVOICE_RECONCILIATION',
      'RETURNS',
      'REFERENCE_DATA',
      'PRICE_WRITE',
      'STOCK_WRITE',
      'SHIPMENT_WRITE',
      'RETURN_WRITE'
    ].every(resource => supportsSyncPolicy(
      'HEPSIBURADA',
      resource
    ))).toBe(true)
    expect(supportsSyncPolicy('HEPSIBURADA', 'PRODUCTS')).toBe(false)
  })

  it('lists the scheduled reads the server runs, so a late one reaches the attention list', () => {
    for (const resource of ['QUESTIONS', 'FINANCE', 'RETURN_LIFECYCLE']) expect(supportsSyncPolicy('HEPSIBURADA', resource)).toBe(true)
    expect(supportsSyncPolicy('N11', 'FINANCE')).toBe(true)
    expect(supportsSyncPolicy('PAZARAMA', 'FINANCE')).toBe(true)
  })

  it('shows the MANUAL_WRITE switch for PttAVM only', () => {
    expect(supportsSyncPolicy('PTTAVM', 'MANUAL_WRITE')).toBe(true)
    for (const platformCode of ['TRENDYOL', 'SHOPIFY', 'HEPSIBURADA', 'N11', 'PAZARAMA'])
      expect(supportsSyncPolicy(platformCode, 'MANUAL_WRITE')).toBe(false)
  })

  it('shows no package or return write for PttAVM, which takes neither', () => {
    for (const resource of ['SHIPMENT_WRITE', 'RETURN_WRITE']) {
      expect(supportsSyncPolicy('PTTAVM', resource)).toBe(false)
      expect(supportsSyncPolicy('PAZARAMA', resource)).toBe(true)
    }
  })

  it('does not offer immediate runs for read-only sync policies', () => {
    const intervals: Array<[number, string]> = [[0, 'Anında'], [30, '30 saniye'], [60, '1 dakika']]

    expect(syncPolicyIntervalChoices(intervals, false)).toEqual([[30, '30 saniye'], [60, '1 dakika']])
    expect(syncPolicyIntervalChoices(intervals, true)).toEqual(intervals)
  })
})

describe('syncIntervalText', () => {
  it('names an interval in its largest whole unit', () => {
    expect(syncIntervalText(21600)).toBe('6 saat')
    expect(syncIntervalText(259200)).toBe('3 gün')
    expect(syncIntervalText(2700)).toBe('45 dakika')
    expect(syncIntervalText(90)).toBe('90 saniye')
  })
})
