import { describe, expect, it } from 'vitest'
import { invoiceCreationSwitchOffReason, invoiceProviderForEnvironment, isInvoiceCreationActionVisible, isInvoiceCreationAvailable, isInvoiceRetryHeldBySwitch, panelInvoicesOf } from './invoice-creation-availability'

describe('invoice creation availability', () => {
  it('selects only a credentialed provider from the marketplace environment', () => {
    const providers = [
      { id: 'stage', platformCode: 'TRENDYOL_EFATURAM', environment: 'STAGE', status: 'ACTIVE', hasCredential: true },
      { id: 'production', platformCode: 'TRENDYOL_EFATURAM', environment: 'PRODUCTION', status: 'VERIFIED', hasCredential: true }
    ]
    expect(invoiceProviderForEnvironment(providers, 'production')?.id).toBe('production')
    expect(invoiceProviderForEnvironment(providers, 'STAGE')?.id).toBe('stage')
    expect(invoiceProviderForEnvironment(providers.slice(0, 1), 'PRODUCTION')).toBeUndefined()
  })

  it('rejects providers without credentials, an active status, or a known environment', () => {
    const base = { id: 'provider', platformCode: 'TRENDYOL_EFATURAM', environment: 'PRODUCTION', status: 'ACTIVE', hasCredential: true }
    expect(invoiceProviderForEnvironment([{ ...base, hasCredential: false }], 'PRODUCTION')).toBeUndefined()
    expect(invoiceProviderForEnvironment([{ ...base, status: 'DRAFT' }], 'PRODUCTION')).toBeUndefined()
    expect(invoiceProviderForEnvironment([base], 'UNKNOWN')).toBeUndefined()
  })

  it('offers a new Trendyol invoice only where the connection issues them in the panel', () => {
    const eligible = { platformCode: 'TRENDYOL', invoiceId: null, invoiceStatus: 'FATURA_BEKLIYOR', canCreateInvoice: true, invoiceCreationEnabled: true, panelInvoices: false }
    expect(isInvoiceCreationAvailable({ ...eligible, panelInvoices: true }, true)).toBe(true)
    expect(isInvoiceCreationActionVisible({ ...eligible, panelInvoices: true })).toBe(true)
    expect(isInvoiceCreationAvailable({ ...eligible, panelInvoices: true, invoiceCreationEnabled: false }, true)).toBe(false)
    expect(isInvoiceCreationAvailable(eligible, false)).toBe(false)
    expect(isInvoiceCreationAvailable(eligible, true)).toBe(false)
    expect(isInvoiceCreationAvailable({ ...eligible, invoiceCreationEnabled: false }, true)).toBe(false)
    expect(isInvoiceCreationActionVisible(eligible)).toBe(false)
    expect(isInvoiceCreationActionVisible({ ...eligible, invoiceCreationEnabled: false })).toBe(false)
  })

  it('reads a Trendyol connection that is not loaded yet as not issuing in the panel, unlike the others', () => {
    expect([panelInvoicesOf('TRENDYOL', undefined), panelInvoicesOf('N11', undefined)]).toEqual([false, true])
    expect([panelInvoicesOf('TRENDYOL', { panelInvoices: false }), panelInvoicesOf('TRENDYOL', { panelInvoices: true }), panelInvoicesOf('N11', { panelInvoices: null })]).toEqual([false, true, true])
  })

  it('keeps invoice creation available on enabled non-Trendyol platforms', () => {
    const eligible = { platformCode: 'TRENDYOL', invoiceId: null, invoiceStatus: 'FATURA_BEKLIYOR', canCreateInvoice: true, invoiceCreationEnabled: true, panelInvoices: true }
    expect(isInvoiceCreationAvailable({ ...eligible, platformCode: 'SHOPIFY' }, false)).toBe(true)
    expect(isInvoiceCreationAvailable({ ...eligible, platformCode: 'HEPSIBURADA' }, true)).toBe(true)
  })

  it('permits an enabled retry for failed Trendyol invoices, but not completed records', () => {
    const failed = { platformCode: 'TRENDYOL', invoiceId: 'invoice-1', invoiceStatus: 'MARKETPLACE_FAILED', canCreateInvoice: false, invoiceCreationEnabled: true, panelInvoices: false }
    expect(isInvoiceCreationAvailable(failed, true)).toBe(true)
    expect(isInvoiceCreationAvailable({ ...failed, invoiceStatus: 'COMPLETED' }, true)).toBe(false)
    expect(isInvoiceCreationActionVisible(failed)).toBe(true)
    expect(isInvoiceCreationActionVisible({ ...failed, invoiceStatus: 'COMPLETED' })).toBe(false)
  })

  it('holds a resend to E-Faturam while the connection invoice switch is off, as the server preview does', () => {
    const refused = { platformCode: 'HEPSIBURADA', invoiceId: 'invoice-1', invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: false, invoiceCreationEnabled: true, panelInvoices: false }
    expect(isInvoiceRetryHeldBySwitch(refused)).toBe(false)
    expect(isInvoiceCreationAvailable(refused, true)).toBe(true)
    expect(isInvoiceCreationActionVisible(refused)).toBe(true)
    for (const invoiceStatus of ['FATURA_REDDEDILDI', 'REJECTED', 'VALIDATION_FAILED']) {
      const held = { ...refused, invoiceStatus, invoiceCreationEnabled: false }
      expect(isInvoiceRetryHeldBySwitch(held)).toBe(true)
      expect(isInvoiceCreationAvailable(held, true)).toBe(false)
      expect(isInvoiceCreationActionVisible(held)).toBe(false)
    }
    // An issued invoice's delivery retry is no submission: the switch does not hold it.
    for (const invoiceStatus of ['FATURA_PLATFORMA_AKTARILMADI', 'MARKETPLACE_FAILED']) {
      const delivery = { ...refused, invoiceStatus, invoiceCreationEnabled: false }
      expect(isInvoiceRetryHeldBySwitch(delivery)).toBe(false)
      expect(isInvoiceCreationAvailable(delivery, true)).toBe(true)
      expect(isInvoiceCreationActionVisible(delivery)).toBe(true)
    }
    // A row without an invoice is held by the creation rules themselves, not by this one.
    expect(isInvoiceRetryHeldBySwitch({ ...refused, invoiceId: null, invoiceCreationEnabled: false })).toBe(false)
    expect(invoiceCreationSwitchOffReason).toBe('Fatura oluşturma bu bağlantı ayarlarında kapalı. Entegrasyonlar bölümünden açın.')
  })

  it('shows a delivery-only retry for an issued invoice that was not confirmed at the marketplace', () => {
    const issuedButNotDelivered = { platformCode: 'TRENDYOL', invoiceId: 'invoice-1', invoiceStatus: 'FATURA_PLATFORMA_AKTARILMADI', canCreateInvoice: false, invoiceCreationEnabled: true, panelInvoices: false }
    expect(isInvoiceCreationAvailable(issuedButNotDelivered, true)).toBe(true)
    expect(isInvoiceCreationAvailable({ ...issuedButNotDelivered, invoiceCreationEnabled: false }, false)).toBe(true)
  })
})
