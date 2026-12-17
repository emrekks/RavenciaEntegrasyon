import { afterEach, describe, expect, it } from 'vitest'
import { appendNotification, readNotificationHistory } from '../../../shared/notifications'
import { quickEditSaveReport, maxDetailRows, type VariantInfo } from './quick-edit-report'

const infos: Record<string, VariantInfo> = { a: { color: 'Siyah', size: 'S', barcode: '869001', sku: 'S-A' }, b: { color: 'Bej', size: 'M', barcode: null, sku: 'S-B' }, c: { color: 'Bej', size: 'L', barcode: '869003', sku: 'S-C' } }
const product = { id: 'p1', modelCode: 'SLR008OTCD', title: 'Gabardin' }
const info = (id: string) => infos[id]

describe('the bell entry of one quick edit save', () => {
  it('stock: a summary line with the model, variants, the sum and the colours, and one row a variant grouped by colour', () => {
    const report = quickEditSaveReport({ product, id: 'x1', info, price: [], stock: [{ id: 'a', before: 1, after: 5 }, { id: 'b', before: 3, after: 4 }, { id: 'c', before: 0, after: 7 }] })
    expect(report.message).toBe('SLR008OTCD · 3 varyant · +12 adet (2 renk)')
    expect(report.details.map(row => row.label)).toEqual(['Bej · L', 'Bej · M', 'Siyah · S'])
    expect(report.details[0].value).toBe('869003 · 0 → 7 (+7)')
    expect(report.details[1].value).toBe('S-B · 3 → 4 (+1)')
    expect(report.subject).toMatchObject({ kind: 'product', id: 'p1', label: 'SLR008OTCD', href: '/products/p1' })
  })
  it('price: "N varyantın satış fiyatı değişti" and the old → new price in each row', () => {
    const report = quickEditSaveReport({ product, id: 'x2', info, stock: [], price: [{ id: 'a', label: 'Panel Fiyatı', before: { sale: '899,00', list: '999,00' }, after: { sale: '949,00', list: '999,00' } }] })
    expect(report.message).toBe('SLR008OTCD · 1 varyantın satış fiyatı değişti')
    expect(report.details[0].value).toBe('869001 · Satış 899,00 → 949,00')
  })
  it('two saves are two entries: every save has its own group key', () => {
    const one = quickEditSaveReport({ product, id: 'x3', info, price: [], stock: [{ id: 'a', before: 1, after: 2 }] })
    const two = quickEditSaveReport({ product, id: 'x4', info, price: [], stock: [{ id: 'a', before: 1, after: 2 }] })
    expect(one.message).toBe(two.message)
    expect(one.groupKey).not.toBe(two.groupKey)
  })
  it('caps the rows and says how many more', () => {
    const many = Array.from({ length: maxDetailRows + 5 }, (_, index) => ({ id: 'a', before: index, after: index + 1 }))
    const report = quickEditSaveReport({ product, id: 'x5', info, price: [], stock: many })
    expect(report.details).toHaveLength(maxDetailRows + 1)
    expect(report.details.at(-1)).toEqual({ label: '…', value: '+5 daha' })
  })
})

describe('the bell history of two quick edit saves', () => {
  afterEach(() => localStorage.clear())
  it('keeps two saves with the same text as two entries, each with its details and no repeat count', () => {
    for (const id of ['s1', 's2']) {
      const report = quickEditSaveReport({ product, id, info, price: [], stock: [{ id: 'a', before: 1, after: 5 }, { id: 'c', before: 2, after: 3 }] })
      appendNotification({ title: 'Stok Kaydedildi', message: report.message, kind: 'success', record: true, operation: 'Hızlı Düzenleme', details: report.details, subject: report.subject, groupKey: report.groupKey })
    }
    const history = readNotificationHistory()
    expect(history).toHaveLength(2)
    expect(history.every(entry => (entry.count ?? 1) === 1 && entry.details?.length === 2)).toBe(true)
    expect(history[0].message).toBe('SLR008OTCD · 2 varyant · +5 adet (2 renk)')
  })
})
