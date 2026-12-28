import { describe, expect, it } from 'vitest'
import type { Connection } from '../shared'
import { connectionTestHelp } from './connection-credential-help'

const shopify = (lastErrorCode: string | null) => ({ platformCode: 'SHOPIFY', lastErrorCode }) as unknown as Connection

describe('connectionTestHelp, Shopify', () => {
  it('says a read that failed without a refused permission in words, not as a raw code', () => {
    const text = connectionTestHelp(shopify('SHOPIFY_REQUIRED_READ_CAPABILITY'))
    expect(text).toBe('Ürün veya sipariş okuması doğrulanamadı; Shopify izin eksikliği bildirmedi. Biraz sonra Bağlantıyı Test Et’e basın.')
    expect(text).not.toContain('SHOPIFY_')
  })

  it('keeps naming the permissions when Shopify refused one', () => {
    expect(connectionTestHelp(shopify('SHOPIFY_REQUIRED_READ_SCOPE'))).toContain('read_products')
    expect(connectionTestHelp(shopify('SHOPIFY_SHOP_NOT_PERMITTED'))).toContain('aynı Shopify organizasyonunda')
    expect(connectionTestHelp(shopify('SHOPIFY_APP_NOT_FOUND'))).toContain('Client ID')
  })

  it('says that the store is used in another workspace, on every platform', () => {
    for (const platformCode of ['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY', 'TRENDYOL_EFATURAM'])
      expect(connectionTestHelp({ ...shopify('CONNECTION_USED_ELSEWHERE'), platformCode })).toContain('başka bir çalışma alanına bağlı')
  })
})
