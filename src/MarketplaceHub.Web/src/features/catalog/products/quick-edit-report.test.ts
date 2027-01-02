import { afterEach, describe, expect, it } from 'vitest'
import { appendNotification, readNotificationHistory } from '../../../shared/notifications'
import { quickEditSaveReport, maxDetailRows, type VariantInfo } from './quick-edit-report'

const infos: Record<string, VariantInfo> = { a: { color: 'Siyah', size: 'S', barcode: '869001', sku: 'S-A' }, b: { color: 'Bej', size: 'M', barcode: null, sku: 'S-B' }, c: { color: 'Bej', size: 'L', barcode: '869003', sku: 'S-C' } }
const productOf = () => ({ id: 'p1', modelCode: 'SLR008OTCD', title: 'Gabardin' })
const info = (id: string) => infos[id]
const order = ['b', 'c', 'a']

describe('the bell entry of one quick edit save', () => {
  it('stock increased: one sentence with the model once and the total; a table grouped by colour, the barcode only in the hint', () => {
    const report = quickEditSaveReport({ productOf, order, id: 'x1', info, price: [], stock: [{ id: 'a', before: 1, after: 5 }, { id: 'b', before: 3, after: 4 }, { id: 'c', before: 0, after: 7 }] })
    expect(report.message).toBe('SLR008OTCD modelinde 3 varyantın stoğu artırıldı (toplam +12 adet).')
    expect(report.changes.groups.map(group => group.title)).toEqual(['Bej', 'Siyah'])
    // The window's own order (sizes S, M, L, XL), not the alphabet.
    expect(report.changes.groups[0].rows.map(row => row.label)).toEqual(['M', 'L'])
    expect(report.changes.groups[0].rows[1]).toEqual({ label: 'L', before: '0', after: '7', change: '+7', tone: 'up', hint: '869003' })
    expect(report.changes.groups[0].rows[0].hint).toBe('S-B')
    expect(report.target).toEqual({ href: '/products/p1', label: 'Ürüne Git' })
  })
  it('stock decreased and mixed', () => {
    expect(quickEditSaveReport({ productOf, order, id: 'x', info, price: [], stock: [{ id: 'a', before: 5, after: 3 }] }).message).toBe('SLR008OTCD modelinde 1 varyantın stoğu azaltıldı (toplam −2 adet).')
    const mixed = quickEditSaveReport({ productOf, order, id: 'x', info, price: [], stock: [{ id: 'a', before: 5, after: 3 }, { id: 'b', before: 1, after: 4 }, { id: 'c', before: 1, after: 2 }] })
    expect(mixed.message).toBe('SLR008OTCD modelinde 2 varyant artırıldı, 1 varyant azaltıldı (toplam +2 adet).')
    expect(mixed.changes.groups[1].rows[0]).toMatchObject({ change: '−2', tone: 'down' })
  })
  it('price: "N varyantın satış fiyatı güncellendi" and the old and new price with the change in lira; the percent is in the hint', () => {
    const report = quickEditSaveReport({ productOf, order, id: 'x2', info, stock: [], price: [{ id: 'a', label: 'Panel Fiyatı', before: { sale: '899,00', list: '999,00' }, after: { sale: '949,00', list: '999,00' } }] })
    expect(report.message).toBe('SLR008OTCD modelinde 1 varyantın satış fiyatı güncellendi.')
    expect(report.changes.groups[0].rows).toEqual([{ label: 'S', before: '899,00', after: '949,00', change: '+50,00 ₺', tone: 'up', hint: '869001, %5,6' }])
  })
  it('several models: their number in the sentence, each model under its own name, and the list to go to', () => {
    const products: Record<string, { id: string; modelCode: string | null; title: string }> = { a: { id: 'p1', modelCode: 'SLR008', title: 'Gabardin' }, b: { id: 'p2', modelCode: 'JNS0310', title: 'Jean' }, c: { id: 'p1', modelCode: 'SLR008', title: 'Gabardin' } }
    const report = quickEditSaveReport({
      productOf: id => products[id], order: ['c', 'b', 'a'], id: 'x6', info,
      stock: [{ id: 'a', before: 1, after: 2 }, { id: 'b', before: 1, after: 2 }, { id: 'c', before: 1, after: 2 }], price: [{ id: 'b', label: 'Panel Fiyatı', before: { sale: '10,00', list: '20,00' }, after: { sale: '12,00', list: '20,00' } }]
    })
    expect(report.message).toBe('2 modelde 3 varyantın stoğu artırıldı (toplam +3 adet). JNS0310 modelinde 1 varyantın satış fiyatı güncellendi.')
    expect(report.changes.groups.map(group => group.title)).toEqual(['SLR008, Bej', 'SLR008, Siyah', 'JNS0310, Bej'])
    expect(report.target).toEqual({ href: '/products', label: 'Ürünlere Git' })
  })
  it('names and opens the model that was saved, not the first one ticked', () => {
    const report = quickEditSaveReport({ productOf: id => id === 'b' ? { id: 'p2', modelCode: null, title: 'Jean' } : { id: 'p1', modelCode: 'SLR008', title: 'Gabardin' }, order, id: 'x7', info, price: [], stock: [{ id: 'b', before: 1, after: 2 }] })
    expect(report.message).toBe('Jean modelinde 1 varyantın stoğu artırıldı (toplam +1 adet).')
    expect(report.target).toEqual({ href: '/products/p2', label: 'Ürüne Git' })
  })
  it('two saves are two entries: every save has its own group key', () => {
    const one = quickEditSaveReport({ productOf, order, id: 'x3', info, price: [], stock: [{ id: 'a', before: 1, after: 2 }] })
    const two = quickEditSaveReport({ productOf, order, id: 'x4', info, price: [], stock: [{ id: 'a', before: 1, after: 2 }] })
    expect(one.message).toBe(two.message)
    expect(one.groupKey).not.toBe(two.groupKey)
  })
  it('caps the rows and says how many more', () => {
    const many = Array.from({ length: maxDetailRows + 5 }, (_, index) => ({ id: 'a', before: index, after: index + 1 }))
    const report = quickEditSaveReport({ productOf, order, id: 'x5', info, price: [], stock: many })
    expect(report.changes.groups.flatMap(group => group.rows)).toHaveLength(maxDetailRows)
    expect(report.changes.more).toBe(5)
  })
})

describe('the bell history of two quick edit saves', () => {
  afterEach(() => localStorage.clear())
  it('keeps two saves with the same text as two entries, each with its table and no repeat count', () => {
    for (const id of ['s1', 's2']) {
      const report = quickEditSaveReport({ productOf, order, id, info, price: [], stock: [{ id: 'a', before: 1, after: 5 }, { id: 'c', before: 2, after: 3 }] })
      appendNotification({ title: 'Stok Kaydedildi', message: report.message, kind: 'success', record: true, operation: 'Hızlı Düzenleme', changes: report.changes, target: report.target, groupKey: report.groupKey })
    }
    const history = readNotificationHistory()
    expect(history).toHaveLength(2)
    expect(history.every(entry => (entry.count ?? 1) === 1 && entry.changes?.groups.length === 2 && !entry.subject)).toBe(true)
    expect(history[0].message).toBe('SLR008OTCD modelinde 2 varyantın stoğu artırıldı (toplam +5 adet).')
  })
})
