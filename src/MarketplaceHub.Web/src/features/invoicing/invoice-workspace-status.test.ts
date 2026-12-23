import { describe, expect, it } from 'vitest'
import { invoiceWorkspaceStatus, type InvoiceWorkspaceStatusInput } from './invoice-workspace-status'
import { invoiceStatusLabel } from '../../shared/status-labels'
import { invoiceGlyphKind } from '../../shared/ui/invoice-state-glyph'
import { invoiceRingDetail, type InvoiceWorkspace } from './invoice-workspace-model'

const row = (patch: Partial<InvoiceWorkspaceStatusInput>): InvoiceWorkspaceStatusInput => ({ invoiceStatus: 'FATURA_BEKLIYOR', canCreateInvoice: false, platformInvoiceStatus: 'NOT_INVOICED', invoiceErrorCode: null, ...patch })

describe('invoiceWorkspaceStatus', () => {
  it('keeps an invoice that needs correcting off green while the marketplace still reports it invoiced', () => {
    const status = invoiceWorkspaceStatus(row({ invoiceStatus: 'FATURA_DUZELTME_GEREKLI', platformInvoiceStatus: 'INVOICED' }))
    expect(status).toEqual({ value: 'FATURA_DUZELTME_GEREKLI', tone: 'warning' })
    expect(invoiceStatusLabel(status.value)).toBe('Fatura Düzeltme Gerekli')
  })

  it('shows a failed invoice as failed even when the marketplace reports an invoice', () => {
    expect(invoiceWorkspaceStatus(row({ invoiceStatus: 'FATURA_PLATFORMA_AKTARILMADI', platformInvoiceStatus: 'INVOICED' }))).toEqual({ value: 'FATURA_PLATFORMA_AKTARILMADI', tone: 'danger' })
    expect(invoiceWorkspaceStatus(row({ invoiceStatus: 'FATURA_REDDEDILDI', platformInvoiceStatus: 'RECEIVED' })).tone).toBe('danger')
  })

  it('reads a marketplace invoice as present for an otherwise pending order', () => {
    expect(invoiceWorkspaceStatus(row({ invoiceStatus: 'FATURA_BEKLIYOR', canCreateInvoice: true, platformInvoiceStatus: 'INVOICED' }))).toEqual({ value: 'FATURA_KONTROLDE', tone: 'success' })
  })

  it('keeps a failed invoice that can be created again as pending', () => {
    expect(invoiceWorkspaceStatus(row({ invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: true })).value).toBe('FATURA_BEKLIYOR')
  })

  it('falls back to unknown for an empty status and does not guess', () => {
    expect(invoiceWorkspaceStatus(row({ invoiceStatus: '', platformInvoiceStatus: null }))).toEqual({ value: 'FATURA_BILINMIYOR', tone: 'info' })
  })

  it('shows a delivered invoice in review as waiting for the review, with its number, unless its status was set by hand', () => {
    const review = { invoiceStatus: 'FATURA_KONTROLDE', fiscalStatus: 'MANUALREVIEW', platformInvoiceStatus: 'INVOICED' }
    const status = invoiceWorkspaceStatus(row(review))
    expect(status).toEqual({ value: 'FATURA_INCELEME_GEREKLI', tone: 'warning' })
    expect(invoiceStatusLabel(status.value)).toBe('İnceleme Gerekli')
    expect(invoiceRingDetail({ ...review, invoiceNumber: 'GIB2026000000001' } as InvoiceWorkspace, invoiceGlyphKind(status.value), false)).toBe('GIB2026000000001')
    expect(invoiceWorkspaceStatus(row({ ...review, manualInvoiceStatus: 'UPLOADED' })).value).toBe('FATURA_KONTROLDE')
    expect(invoiceWorkspaceStatus(row({ ...review, fiscalStatus: 'COMPLETED' })).value).toBe('FATURA_KONTROLDE')
    // Not on the marketplace: unchanged.
    expect(invoiceWorkspaceStatus(row({ ...review, invoiceStatus: 'FATURA_PLATFORMA_AKTARILMADI' })).value).toBe('FATURA_PLATFORMA_AKTARILMADI')
  })

  // Review of 29 Nov 2026: an accepted invoice with no error is on its way, not "İletilemedi"; one with an error still is.
  it('shows an error-free accepted invoice as in transit, not as undelivered', () => {
    expect(invoiceWorkspaceStatus(row({ invoiceStatus: 'FATURA_PLATFORMA_AKTARILMADI', fiscalStatus: 'ACCEPTED', invoiceErrorCode: null }))).toEqual({ value: 'FATURA_ISLENIYOR', tone: 'info' })
    expect(invoiceWorkspaceStatus(row({ invoiceStatus: 'FATURA_PLATFORMA_AKTARILMADI', fiscalStatus: 'ACCEPTED', invoiceErrorCode: 'INVOICE_AUTO_DELIVERY_WRITES_OFF' })).value).toBe('FATURA_PLATFORMA_AKTARILMADI')
    expect(invoiceWorkspaceStatus(row({ invoiceStatus: 'FATURA_PLATFORMA_AKTARILMADI', fiscalStatus: 'MARKETPLACE_FAILED', invoiceErrorCode: null })).value).toBe('FATURA_PLATFORMA_AKTARILMADI')
  })
})
