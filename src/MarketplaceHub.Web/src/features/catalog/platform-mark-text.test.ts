import { describe, expect, it } from 'vitest'
import type { Product } from './shared'
import { platformMarkText, unmatchedOnSale } from './platform-mark-text'

const base = { variantCount: 0, matched: 0, missing: 0, onSale: 0, offSale: 0, offSaleStockZero: 0, rejected: 0, pending: 0 }

describe('the marketplace logo hover card', () => {
  it('fully live: the name and the state, the variants, and no sale line while every one is on sale', () => {
    expect(platformMarkText('Trendyol', 'Trendyol: Ürün Yayında (18/18)', { ...base, variantCount: 18, matched: 18, onSale: 18 })).toBe('**Trendyol** {{none|Ürün Yayında}}\n18 varyant: 18 eşleşti')
  })
  it('partly live with variants waiting for approval and an unknown sale state, each fact once', () => {
    expect(platformMarkText('Hepsiburada', 'Hepsiburada: Kısmen Yayında, Onay Bekliyor (13/18)', { ...base, variantCount: 18, matched: 13, pending: 5 }))
      .toBe('**Hepsiburada** {{none|Kısmen Yayında}}\n18 varyant: 13 eşleşti, 5 onay bekliyor\nSatış Durumu: 13 bilinmiyor')
  })
  it('rejected: the reason stays with the count of refused variants, not in the state', () => {
    expect(platformMarkText('N11', 'N11: Bazı Varyantlar Reddedildi, Hatalı Görsel', { ...base, variantCount: 10, matched: 6, rejected: 4, onSale: 6 }, 'Hatalı Görsel'))
      .toBe('**N11** {{none|Bazı Varyantlar Reddedildi}}\n10 varyant: 6 eşleşti, 4 reddedildi (Hatalı Görsel)')
  })
  it('rejected with a reason that holds a comma: the whole reason leaves the state, the count line keeps it', () => {
    const reason = 'Görsel eksik, barkod hatalı'
    expect(platformMarkText('N11', `N11: Bazı Varyantlar Reddedildi, ${reason}`, { ...base, variantCount: 10, matched: 6, rejected: 4, onSale: 6 }, reason))
      .toBe(`**N11** {{none|Bazı Varyantlar Reddedildi}}\n10 varyant: 6 eşleşti, 4 reddedildi (${reason})`)
  })
  it('a waiting state with a comma reason keeps the waiting mark apart from the state', () => {
    expect(platformMarkText('Hepsiburada', 'Hepsiburada: Kısmen Yayında, Onay Bekliyor (13/18)', { ...base, variantCount: 18, matched: 13, pending: 5 }, 'Görsel eksik, barkod hatalı')).toContain('{{none|Kısmen Yayında}}')
  })
  it('not linked: one line when there are no variants, "eşleşmedi" when there are', () => {
    expect(platformMarkText('Pazarama', 'Pazarama: Ürün Eşleşmesi Bulunamadı', null)).toBe('**Pazarama** {{none|Ürün Eşleşmesi Bulunamadı}}')
    expect(platformMarkText('Pazarama', 'Pazarama: Ürün Eşleşmesi Bulunamadı', { ...base, variantCount: 6 })).toBe('**Pazarama** {{none|Ürün Eşleşmesi Bulunamadı}}\n6 varyant: 6 eşleşmedi')
  })
  it('sale state unknown: every matched variant is counted as unknown, none as on sale', () => {
    expect(platformMarkText('Trendyol', 'Trendyol: Ürün Yayında (7/7)', { ...base, variantCount: 7, matched: 7 })).toBe('**Trendyol** {{none|Ürün Yayında}}\n7 varyant: 7 eşleşti\nSatış Durumu: 7 bilinmiyor')
    expect(platformMarkText('N11', 'N11: Kısmen Yayında (4/7)', { ...base, variantCount: 7, matched: 4, onSale: 1 })).toBe('**N11** {{none|Kısmen Yayında}}\n7 varyant: 4 eşleşti, 3 eşleşmedi\nSatış Durumu: 1 satışta, 3 bilinmiyor')
  })
  it('sale state known: on sale and closed; a stock of 0 is never a closure', () => {
    expect(platformMarkText('PttAVM', 'PttAVM: Kısmen Satışta, 5/13 Varyant Satışa Kapalı', { ...base, variantCount: 13, matched: 13, onSale: 8, offSale: 5 }))
      .toBe('**PttAVM** {{none|Kısmen Satışta}}\n13 varyant: 13 eşleşti\nSatış Durumu: 8 satışta, 5 kapalı')
    expect(platformMarkText('PttAVM', 'PttAVM: Ürün Yayında (13/13)', { ...base, variantCount: 13, matched: 13, onSale: 10, offSale: 3, offSaleStockZero: 3 })).toBe('**PttAVM** {{none|Ürün Yayında}}\n13 varyant: 13 eşleşti')
  })
  // Shopify said why (live MZ054YNC, 19 Dec 2026: ACTIVE, not on the Online Store): said so, still not counted as on sale.
  it('names an unknown sale state its marketplace explained, the rest stays unknown', () => {
    expect(platformMarkText('Shopify', 'Shopify: Ürün Yayında (24/24)', { ...base, variantCount: 24, matched: 24, listedActive: 24 }))
      .toBe("**Shopify** {{none|Ürün Yayında}}\n24 varyant: 24 eşleşti\nSatış Durumu: 24 aktif (Online Store'da yayında değil)")
    expect(platformMarkText('Shopify', 'Shopify: Ürün Yayında (6/6)', { ...base, variantCount: 6, matched: 6, onSale: 2, listedActive: 3 }))
      .toBe("**Shopify** {{none|Ürün Yayında}}\n6 varyant: 6 eşleşti\nSatış Durumu: 2 satışta, 3 aktif (Online Store'da yayında değil), 1 bilinmiyor")
  })
})

describe('the variants Eşleştirmeyi Dene looks for', () => {
  const card = (status: string, matched: number) => ({ status, platformStatuses: [{ platform: 'Trendyol', variantCount: 4, matchedVariantCount: matched }, { platform: 'N11', variantCount: 4, matchedVariantCount: 0 }] }) as unknown as Product

  it('counts the cards on sale alone: a draft colour beside a wholly linked one asks for nothing', () => {
    expect(unmatchedOnSale([card('ACTIVE', 4), card('DRAFT', 0)], 'Trendyol')).toBe(0)
    expect(unmatchedOnSale([card('ACTIVE', 1), card('DRAFT', 0)], 'Trendyol')).toBe(3)
    expect(unmatchedOnSale([card('DRAFT', 0), card('ARCHIVED', 0)], 'Trendyol')).toBeNull()
  })
})
