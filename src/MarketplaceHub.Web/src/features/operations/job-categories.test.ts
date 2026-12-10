import { describe, expect, it } from 'vitest'
import { jobCategoryOf, jobCategoryTabs, jobTypesForCategoryTab, knownJobTypes } from './job-categories'

// The server source sits outside Vite's allowed root, so it is read with Node's fs (the web build has no Node types).
// The edge image build copies only the web folder; there the check is skipped (CI's frontend job runs it).
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { existsSync(path: URL): boolean; readFileSync(path: URL, encoding: 'utf8'): string }
const testFileUrl = import.meta.url
const serverFile = (file: string) => new URL('../../../../MarketplaceHub.Application/' + file, testFileUrl)
const serverSourceAvailable =
  fs.existsSync(serverFile('MarketplaceContracts.cs'))
  && fs.existsSync(serverFile('InvoicingContracts.cs'))
  && fs.existsSync(serverFile('PanelFactoryResetContracts.cs'))
  && fs.existsSync(serverFile('ProductMediaArchiveContracts.cs'))

function constantsOf(file: string, className: string) {
  const source = fs.readFileSync(serverFile(file), 'utf8')
  const start = source.indexOf(`public static class ${className}`)
  const end = source.indexOf('\n}', start)
  return [...source.slice(start, end).matchAll(/public const string \w+ = "([A-Z0-9_]+)";/g)].map(match => match[1])
}

describe('job category tabs (G22)', () => {
  it.skipIf(!serverSourceAvailable)('know every job type the server defines', () => {
    const serverTypes = [
      ...constantsOf('MarketplaceContracts.cs', 'MarketplaceJobTypes'),
      ...constantsOf('InvoicingContracts.cs', 'InvoicingJobTypes'),
      ...constantsOf('PanelFactoryResetContracts.cs', 'PanelJobTypes'),
      ...constantsOf('ProductMediaArchiveContracts.cs', 'ProductMediaJobTypes')
    ]
    expect(serverTypes.length).toBeGreaterThan(50)
    expect(serverTypes.filter(type => !knownJobTypes.includes(type))).toEqual([])
  })

  it('derive each tab’s types from the fixed catalogue, the same list on every call', () => {
    expect(jobTypesForCategoryTab('ALL')).toBeNull()
    const orders = jobTypesForCategoryTab('ORDERS')!
    expect(orders).toContain('TRENDYOL_ORDER_SYNC')
    expect(orders).toContain('SHIPMENT_ACTION')
    expect(orders).not.toContain('PRICE_INVENTORY_SYNC')
    expect(jobTypesForCategoryTab('ORDERS')).toBe(orders)
    expect(jobTypesForCategoryTab('INVOICES')).toContain('INVOICE_SUBMIT')
    expect(jobTypesForCategoryTab('CATALOG')).toContain('IMPORT_PREVIEW')
    expect(jobTypesForCategoryTab('CATALOG')).not.toContain('TRENDYOL_REFERENCE_SYNC')
  })

  it('put every known type in exactly one tab besides Tüm İşlemler', () => {
    const tabs = jobCategoryTabs.filter(item => item.key !== 'ALL')
    for (const type of knownJobTypes) expect(tabs.filter(tab => tab.match(type)).map(tab => tab.key), type).toEqual([jobCategoryOf(type)])
  })

  it('keep unrelated work apart: product imports, category and brand lists, questions and finance each in their own tab', () => {
    for (const type of ['PRODUCT_SYNC', 'HEPSIBURADA_PRODUCT_SYNC', 'PRODUCT_CREATE', 'PRODUCT_UPDATE', 'LISTING_VERIFY', 'CATALOG_STRUCTURE_IMPORT', 'IMPORT_APPLY']) expect(jobCategoryOf(type), type).toBe('CATALOG')
    for (const type of ['TRENDYOL_REFERENCE_SYNC', 'HEPSIBURADA_REFERENCE_SYNC', 'N11_REFERENCE_SYNC', 'PAZARAMA_REFERENCE_SYNC', 'PTTAVM_REFERENCE_SYNC']) expect(jobCategoryOf(type), type).toBe('LISTS')
    expect(jobCategoryOf('MARKETPLACE_QUESTION_SYNC')).toBe('QUESTIONS')
    for (const type of ['TRENDYOL_FINANCE_SYNC', 'PAZARAMA_FINANCE_SYNC', 'N11_SETTLEMENT_SYNC', 'HEPSIBURADA_FINANCE_SYNC']) expect(jobCategoryOf(type), type).toBe('FINANCE')
    for (const type of ['TRENDYOL_WEBHOOK_INGEST', 'SHOPIFY_WEBHOOK_INGEST', 'HEPSIBURADA_WEBHOOK_INGEST', 'TRENDYOL_COMMON_LABEL']) expect(jobCategoryOf(type), type).toBe('ORDERS')
    for (const type of ['TRENDYOL_CONNECTION_TEST', 'EFATURAM_CONNECTION_TEST', 'TRENDYOL_CAPABILITY_PROBE', 'EXTERNAL_EFFECT_RECONCILE', 'PANEL_FACTORY_RESET', 'CONNECTION_FULL_RESET']) expect(jobCategoryOf(type), type).toBe('SYSTEM')
    expect(jobCategoryOf('SOME_UNKNOWN_JOB')).toBe('SYSTEM')
  })

  it('count the invoice checks under Faturalar only', () => {
    for (const type of ['ORDER_INVOICE_RECONCILIATION', 'SHOPIFY_ORDER_INVOICE_RECONCILIATION', 'HEPSIBURADA_ORDER_INVOICE_RECONCILIATION', 'MANUAL_ORDER_INVOICE_DELIVERY', 'INVOICE_DUE_SCAN']) {
      expect(jobTypesForCategoryTab('INVOICES')).toContain(type)
      expect(jobTypesForCategoryTab('ORDERS')).not.toContain(type)
      expect(jobTypesForCategoryTab('SYSTEM')).not.toContain(type)
    }
  })

  it('give every tab except Tüm İşlemler at least one type', () => {
    for (const tab of jobCategoryTabs.filter(item => item.key !== 'ALL')) expect(jobTypesForCategoryTab(tab.key)!.length).toBeGreaterThan(0)
  })
})

describe('category segment labels', () => {
  it('are short enough for one line and keep the full name as the title', () => {
    expect(jobCategoryTabs.map(tab => tab.label)).toEqual(['Tümü', 'Sipariş/Kargo', 'Fiyat/Stok', 'Ürün/Yayın', 'Katalog', 'Sorular', 'Faturalar', 'Hakediş', 'İadeler', 'Sistem'])
    expect(jobCategoryTabs.find(tab => tab.key === 'ALL')!.title).toBe('Tüm İşlemler')
    expect(jobCategoryTabs.find(tab => tab.key === 'QUESTIONS')!.title).toBe('Müşteri Soruları')
    for (const tab of jobCategoryTabs) expect(tab.title.length).toBeGreaterThanOrEqual(tab.label.length)
  })
})
