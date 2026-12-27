import { describe, expect, it } from 'vitest'
import { formatMoney } from '../../shared/format-money'
import { invoicePreviewSummary } from './invoice-preview-summary'

describe('invoicePreviewSummary', () => {
  it('counts every order read, the ones the approval invoices with their total, and the refused ones', () => {
    const text = invoicePreviewSummary([
      { canConfirm: true, payableTotal: 100.1, currency: 'TRY' },
      { canConfirm: true, payableTotal: 0.2, currency: 'TRY' },
      { canConfirm: false, payableTotal: 999, currency: 'TRY' }
    ])
    expect(text).toBe(`3 sipariş okundu, 2 sipariş faturalanacak, Fatura Toplamı ${formatMoney(100.3, 'TRY')}, 1 sipariş faturalanamaz`)
  })
  it('does not count a delivery-only order as one to invoice, nor in the total', () => {
    const delivery = { canConfirm: true, payableTotal: 50, currency: 'TRY', nextAction: 'DELIVERY_ONLY' }
    expect(invoicePreviewSummary([{ canConfirm: true, payableTotal: 10, currency: 'TRY', nextAction: 'CREATE_AND_SUBMIT' }, delivery]))
      .toBe(`2 sipariş okundu, 1 sipariş faturalanacak, Fatura Toplamı ${formatMoney(10, 'TRY')}, 1 siparişin mevcut faturası yalnız pazaryerine iletilecek`)
    expect(invoicePreviewSummary([delivery])).toBe('1 sipariş okundu, 1 siparişin mevcut faturası yalnız pazaryerine iletilecek')
  })
  it('tells an order that only waits for his answer apart from one that cannot be invoiced', () => {
    const closed = { canConfirm: false, payableTotal: 0, currency: 'TRY' }
    expect(invoicePreviewSummary([{ canConfirm: true, payableTotal: 10, currency: 'TRY', removedUnits: [{}] }, { ...closed, removedUnits: [{}] }, { ...closed, removedUnits: null, vatRateConflicts: [{}] }, closed]))
      .toBe(`4 sipariş okundu, 1 sipariş faturalanacak, Fatura Toplamı ${formatMoney(10, 'TRY')}, 2 sipariş seçimini bekliyor, bu onayla kesilmez, 1 sipariş faturalanamaz`)
  })
  it('keeps currencies apart and names no total when nothing can be invoiced', () => {
    expect(invoicePreviewSummary([{ canConfirm: true, payableTotal: 10, currency: 'TRY' }, { canConfirm: true, payableTotal: 5, currency: 'EUR' }]))
      .toBe(`2 sipariş okundu, 2 sipariş faturalanacak, Fatura Toplamı ${formatMoney(10, 'TRY')} + ${formatMoney(5, 'EUR')}`)
    expect(invoicePreviewSummary([{ canConfirm: false, payableTotal: 10, currency: 'TRY' }])).toBe('1 sipariş okundu, 0 sipariş faturalanacak, 1 sipariş faturalanamaz')
  })
})
