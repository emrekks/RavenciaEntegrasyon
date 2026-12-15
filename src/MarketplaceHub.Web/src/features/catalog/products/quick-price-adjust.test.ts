import { describe, expect, it } from 'vitest'
import { adjustedPrices, adjustPrice, readAdjustment } from './quick-price-adjust'

// Yüzde / Tutar Artır-Azalt of Toplu Düzenleme (owner, 15 Dec 2026): whole kuruş, half away from zero.
describe('adjustPrice', () => {
  it('moves by a percent or an amount, to the kuruş', () => {
    expect(adjustPrice(799, 'PERCENT_UP', 5)).toBe(838.95)
    expect(adjustPrice(799, 'AMOUNT_UP', 25)).toBe(824)
    expect(adjustPrice(799, 'PERCENT_DOWN', 10)).toBe(719.1)
    expect(adjustPrice(799, 'AMOUNT_DOWN', 0.99)).toBe(798.01)
    expect(adjustPrice(1249.9, 'PERCENT_UP', 7.5)).toBe(1343.64)
  })

  it('rounds a half kuruş away from zero, without binary-fraction drift', () => {
    // 10,01 × 1,5 = 15,015 → 15,02; 0,10 + 0,20 is 0,30 exactly.
    expect(adjustPrice(10.01, 'PERCENT_UP', 50)).toBe(15.02)
    expect(adjustPrice(10.03, 'PERCENT_DOWN', 50)).toBe(5.02)
    expect(adjustPrice(0.1, 'AMOUNT_UP', 0.2)).toBe(0.3)
    expect(adjustPrice(1.15, 'PERCENT_UP', 0)).toBe(1.15)
    // 33,33 × 1,1 = 36,663 → 36,66; 33,35 × 1,1 = 36,685 → 36,69.
    expect(adjustPrice(33.33, 'PERCENT_UP', 10)).toBe(36.66)
    expect(adjustPrice(33.35, 'PERCENT_UP', 10)).toBe(36.69)
  })
})

describe('readAdjustment', () => {
  it('reads a Turkish percent or amount above zero; empty is no change', () => {
    expect(readAdjustment('PERCENT_UP', '5')).toEqual({ ok: true, value: 5 })
    expect(readAdjustment('PERCENT_UP', '7,5')).toEqual({ ok: true, value: 7.5 })
    expect(readAdjustment('AMOUNT_DOWN', '1.250,50')).toEqual({ ok: true, value: 1250.5 })
    expect(readAdjustment('AMOUNT_UP', '  ')).toEqual({ ok: true, value: null })
    expect(readAdjustment('PERCENT_UP', '7.5')).toEqual({ ok: false, message: 'Yüzde okunamadı; 5 ya da 7,5 gibi bir değer girin.' })
    expect(readAdjustment('AMOUNT_UP', '0')).toEqual({ ok: false, message: 'Tutar sıfırdan büyük olmalıdır.' })
    expect(readAdjustment('PERCENT_DOWN', 'abc')).toEqual({ ok: false, message: 'Yüzde okunamadı; 5 ya da 7,5 gibi bir değer girin.' })
  })
})

describe('adjustedPrices', () => {
  it('moves only the sides whose field was filled, each by its own number', () => {
    expect(adjustedPrices({ listPrice: 999, salePrice: 799 }, 'PERCENT_UP', { sale: 5, list: null }, true)).toEqual({ ok: true, sale: 838.95, list: null })
    expect(adjustedPrices({ listPrice: 999, salePrice: 799 }, 'AMOUNT_UP', { sale: 25, list: 50 }, true)).toEqual({ ok: true, sale: 824, list: 1049 })
  })

  it('refuses a result at or below zero, and a side with no price to move from', () => {
    expect(adjustedPrices({ listPrice: 30, salePrice: 20 }, 'AMOUNT_DOWN', { sale: 20, list: null }, true)).toEqual({ ok: false, message: 'yeni satış fiyatı sıfırdan büyük olmalıdır.' })
    expect(adjustedPrices({ listPrice: 30, salePrice: 20 }, 'PERCENT_DOWN', { sale: null, list: 100 }, true)).toEqual({ ok: false, message: 'yeni liste fiyatı sıfırdan büyük olmalıdır.' })
    expect(adjustedPrices({ listPrice: null, salePrice: null }, 'AMOUNT_UP', { sale: 5, list: null }, true)).toEqual({ ok: false, message: 'satış fiyatı yok; önce bir satış fiyatı yazın.' })
  })

  it('a variant without a list price moves it from its sale price; a marketplace without list price follows the sale', () => {
    expect(adjustedPrices({ listPrice: null, salePrice: 100 }, 'AMOUNT_UP', { sale: null, list: 10 }, true)).toEqual({ ok: true, sale: null, list: 110 })
    expect(adjustedPrices({ listPrice: 120, salePrice: 100 }, 'PERCENT_UP', { sale: 10, list: null }, false)).toEqual({ ok: true, sale: 110, list: 110 })
  })
})
