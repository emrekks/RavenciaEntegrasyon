import { describe, expect, it } from 'vitest'
import { openSaleRequest, saleChoices, saleRequestLine, type SaleRequest } from './sale-request'

const request = (outcome: string, requestedAt = '2026-12-16T09:05:00Z', asked = 'ON_SALE'): SaleRequest => ({ request: asked, requestedAt, outcome })

describe('a mark of the products table', () => {
  it('offers only what can change something, both when mixed, none with a reason when not linked', () => {
    expect(saleChoices('PttAVM', { matched: 24, onSale: 0, offSale: 24 }, true)).toMatchObject({ open: true, close: false })
    expect(saleChoices('PttAVM', { matched: 24, onSale: 24, offSale: 0 }, true)).toMatchObject({ open: false, close: true })
    expect(saleChoices('PttAVM', { matched: 24, onSale: 10, offSale: 14 }, true)).toMatchObject({ open: true, close: true })
    // Pazarama never says whether a product is on sale: unknown is not taken for either.
    expect(saleChoices('Pazarama', { matched: 24, onSale: 0, offSale: 0 }, true)).toMatchObject({ open: true, close: true })
    expect(saleChoices('Trendyol', { matched: 0, onSale: 0, offSale: 0, missing: 24 }, true)).toEqual({ open: false, close: false, reason: 'Varyantlar Trendyol’da bulunamadığı için satış durumu değiştirilemez.' })
    const cut = (notHeld?: number) => saleChoices('Trendyol', { matched: 0, onSale: 0, offSale: 0, unlinked: 24, notHeld }, true).reason
    expect([cut(), cut(24), cut(3)]).toEqual(['Bu ürünün Trendyol bağlantısını sen kopardın.', 'Pazaryerinde bulunamadı, bağlantı koparıldı.', 'Bazı varyantların Trendyol bağlantısını sen kopardın; ötekiler orada bulunamadı.'])
    expect(saleChoices('PttAVM', { matched: 0, onSale: 0, offSale: 0 }, true)).toEqual({ open: false, close: false, reason: 'Bu ürün PttAVM’ye bağlı değil.' })
  })

  it('takes a closure for a stock of 0 for open: nothing to open there, something to close', () => {
    // Trendyol lists a variant without stock as not on sale; it is not archived, so the switch reads it open.
    expect(saleChoices('Trendyol', { matched: 4, onSale: 1, offSale: 3, offSaleStockZero: 3 }, true)).toMatchObject({ open: false, close: true })
    expect(saleChoices('Trendyol', { matched: 4, onSale: 1, offSale: 3, offSaleStockZero: 1 }, true)).toMatchObject({ open: true, close: true })
    expect(saleChoices('Trendyol', { matched: 4, onSale: 0, offSale: 4, offSaleStockZero: 0 }, true)).toMatchObject({ open: true, close: false })
  })

  it('does not open a product the panel itself keeps off sale, and says why', () => {
    const closed = saleChoices('PttAVM', { matched: 24, onSale: 0, offSale: 24 }, false)
    expect(closed).toMatchObject({ open: false, close: false })
    expect(closed.reason).toMatch(/önce panelde satışa açın/)
  })

  it('says the open request beside the listed state: checking, still different, not reported', () => {
    expect(saleRequestLine('PttAVM', request('CHECKING'))).toBe('Satışa açma istendi (16.12.2026 12:05), kontrol ediliyor')
    expect(saleRequestLine('PttAVM', request('DIFFERENT'))).toBe('Satışa açma istendi (16.12.2026 12:05); PttAVM hâlâ satışa kapalı gösteriyor')
    expect(saleRequestLine('PttAVM', request('DIFFERENT', undefined, 'OFF_SALE'))).toBe('Satışa kapatma istendi (16.12.2026 12:05); PttAVM hâlâ satışta gösteriyor')
    expect(saleRequestLine('Pazarama', request('UNREPORTED', undefined, 'OFF_SALE'))).toBe('Satışa kapatma istendi (16.12.2026 12:05); Pazarama yeni durumu bildirmedi')
  })

  it('reads one request for a model of several colour cards: the one that disagrees first, then the latest', () => {
    const status = (saleRequest: SaleRequest | null, platformCode = 'PTTAVM') => ({ platform: 'PttAVM', platformCode, status: 'LIVE', saleRequest })
    expect(openSaleRequest([status(null), status(request('CHECKING')), status(request('DIFFERENT'))], 'PTTAVM')?.outcome).toBe('DIFFERENT')
    expect(openSaleRequest([status(request('CHECKING', '2026-12-16T09:05:00Z')), status(request('CHECKING', '2026-12-16T10:05:00Z'))], 'PTTAVM')?.requestedAt).toBe('2026-12-16T10:05:00Z')
    expect(openSaleRequest([status(request('CHECKING'), 'PAZARAMA')], 'PTTAVM')).toBeNull()
  })
})
