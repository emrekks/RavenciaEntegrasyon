import { describe, expect, it } from 'vitest'
import { returnedLineText, saleReturnTitle, workspaceInvoiceStatusFilterLabel } from './invoice-copy'
import { invoiceGlyphKind, invoiceStatusProgress } from '../../shared/ui/invoice-state-glyph'
import { fullyCancelledNoInvoiceStatus, fullyReturnedNoInvoiceStatus, invoiceStatusLabel } from '../../shared/status-labels'

// Owner's rules of 6 Nov and 27 Dec 2026: returned units stay off a sale invoice not issued yet unless he includes them in the preview.
describe('returns before an order is invoiced', () => {
  it('names an order returned in full as one that gets no invoice', () => {
    expect(invoiceStatusLabel(fullyReturnedNoInvoiceStatus)).toBe('İade Edildi, Fatura Kesilmez')
    expect(workspaceInvoiceStatusFilterLabel(fullyReturnedNoInvoiceStatus)).toBe('İade Edildi, Fatura Kesilmez')
    expect(invoiceGlyphKind(fullyReturnedNoInvoiceStatus)).toBe('cancelled')
    expect(invoiceStatusProgress(fullyReturnedNoInvoiceStatus)).toBe(1)
    // Owner, 1 Dec 2026: the cancelled twin reads plainly too (Faturalar › İptal ve İade).
    expect(invoiceStatusLabel(fullyCancelledNoInvoiceStatus)).toBe('İptal Edildi')
    expect(workspaceInvoiceStatusFilterLabel(fullyCancelledNoInvoiceStatus)).toBe('İptal Edildi')
    expect(invoiceGlyphKind(fullyCancelledNoInvoiceStatus)).toBe('cancelled')
    expect(invoiceStatusProgress(fullyCancelledNoInvoiceStatus)).toBe(1)
    expect(saleReturnTitle('FULL')).toBe('Fatura Kesilmez')
    expect(saleReturnTitle('PARTIAL')).toBe('Kısmi İade')
  })

  it('tells which units of a line the invoice leaves out', () => {
    expect(returnedLineText({ quantity: 3 })).toBeNull()
    expect(returnedLineText({ quantity: 3, returnedQuantity: 0 })).toBeNull()
    expect(returnedLineText({ quantity: 3, returnedQuantity: 1 })).toBe('1 adet iade edildi; dahil etmezsen faturaya 2 adet girer')
    expect(returnedLineText({ quantity: 2, returnedQuantity: 2 })).toBe('Tümü iade edildi; dahil etmezsen faturaya girmez')
  })
})
