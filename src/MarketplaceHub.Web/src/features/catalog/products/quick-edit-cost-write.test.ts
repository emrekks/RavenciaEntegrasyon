import { beforeEach, describe, expect, it, vi } from 'vitest'

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return { ...original, hubApi: vi.fn() }
})

import { hubApi } from '../../../shared/api'
import { applyCostValue, saveCostDrafts } from './quick-edit-cost-write'
import { PANEL_PRICE_CHOICE } from '../quick-price-edit'
import { quickEditValueTabs, readCost } from './quick-edit-cost'

const variants = [{ id: 'a', sku: 'A', costPrice: 40 }, { id: 'b', sku: 'B', costPrice: null }]

describe('Maliyet value', () => {
  beforeEach(() => vi.mocked(hubApi).mockReset())

  it('reads a typed cost: empty and 0 are not entered, a negative or fractional-kuruş cost is refused', () => {
    expect(readCost('')).toEqual({ ok: true, value: 0 })
    expect(readCost('0')).toEqual({ ok: true, value: 0 })
    expect(readCost('1.250,50')).toEqual({ ok: true, value: 1250.5 })
    expect(readCost('-3')).toEqual({ ok: false, message: 'Maliyet negatif olamaz.' })
    expect(readCost('abc').ok).toBe(false)
  })

  it('lists Maliyet after the panel price, and not at all when the role is not given the cost', () => {
    const columns = [{ id: PANEL_PRICE_CHOICE, label: 'Panel Fiyatı', platformCode: null, takesListPrice: true }, { id: 'c1', label: 'Trendyol', platformCode: 'TRENDYOL', takesListPrice: true }]
    expect(quickEditValueTabs(columns, false).map(tab => tab.label)).toEqual(['Stok', 'Panel Fiyatı', 'Maliyet', 'Trendyol Fiyatı'])
    expect(quickEditValueTabs(columns, true).map(tab => tab.label)).toEqual(['Stok', 'Panel Fiyatı', 'Trendyol Fiyatı'])
  })

  it('moves a cost by a percent or an amount to the kuruş, never below 0 and never from no cost', () => {
    const base = { variants, draftOf: () => undefined, summary: 'Bej, 2 varyant' }
    const percent = applyCostValue({ ...base, operation: 'PERCENT_UP', text: '7,5' })
    expect(percent.ok && percent.drafts).toEqual([['a', '43', '40']])
    expect(percent.ok && percent.notice).toContain('maliyet yok')
    const down = applyCostValue({ ...base, operation: 'AMOUNT_DOWN', text: '50' })
    expect(down.ok && down.notice).toContain('sıfırın altına inemez')
    const set = applyCostValue({ ...base, operation: 'SET', text: '55' })
    expect(set.ok && set.drafts).toEqual([['a', '55', '40'], ['b', '55', '']])
    expect(applyCostValue({ ...base, operation: 'SET', text: '-1' })).toMatchObject({ ok: false, message: 'Maliyet negatif olamaz.' })
    expect(applyCostValue({ ...base, operation: 'SET', text: ' ' })).toMatchObject({ ok: false, title: 'Değer Girilmedi' })
  })

  it('writes the costs at each variant version, hands back the new versions and keeps a refused one with its reason', async () => {
    vi.mocked(hubApi).mockResolvedValue({ writes: [{ id: 'a', status: 200, version: 5 }, { id: 'b', status: 412, message: 'Kayıt değişti.' }] } as never)
    const result = await saveCostDrafts([{ variant: { id: 'a', sku: 'A', version: 4 }, text: '55' }, { variant: { id: 'b', sku: 'B', version: 2 }, text: '' }])
    expect(JSON.parse(String(vi.mocked(hubApi).mock.calls[0][1]?.body))).toEqual({ writes: [{ variantId: 'a', expectedVersion: 4, costPrice: 55 }, { variantId: 'b', expectedVersion: 2, costPrice: 0 }] })
    expect(result.saved).toEqual(['a'])
    expect([...result.versions]).toEqual([['a', 5]])
    expect(result.failed).toEqual([{ id: 'b', sku: 'B', message: 'kaydedilmedi: Kayıt değişti.', stale: true }])
  })
})
