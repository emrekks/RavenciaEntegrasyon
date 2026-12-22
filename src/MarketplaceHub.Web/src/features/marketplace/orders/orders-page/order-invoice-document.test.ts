import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { subscribeNativeFailures } from '../../../../shared/native-windows'
import { hasOrderInvoiceDocument, openOrderInvoiceDocument } from './order-invoice-document'
import type { ApiAnswer } from '../../../../shared/api/api-answer'

type Detail = ApiAnswer<'getOrdersById'>
const tab = () => ({ opener: {} as unknown, location: { replace: vi.fn() }, close: vi.fn() })

// PRF-006: the order list no longer carries the marketplace's invoice link (a bearer secret); "Faturayı Gör" still opens
// it on a direct click, from the order detail.
describe('the order invoice document', () => {
  it('is offered for the panel invoice and for a marketplace link, and not without either', () => {
    expect(hasOrderInvoiceDocument({ id: 'o1', invoiceId: 'i1' })).toBe(true)
    expect(hasOrderInvoiceDocument({ id: 'o1', invoiceId: null, hasInvoiceDocumentLink: true })).toBe(true)
    expect(hasOrderInvoiceDocument({ id: 'o1', invoiceId: null, hasInvoiceDocumentLink: false })).toBe(false)
    expect(hasOrderInvoiceDocument({ id: 'o1', invoiceId: null })).toBe(false)
  })

  it('opens the panel invoice at once, without reading the order', () => {
    const open = vi.fn()
    const load = vi.fn()
    openOrderInvoiceDocument({ id: 'o1', invoiceId: 'i1', hasInvoiceDocumentLink: true }, open, load)
    expect(open).toHaveBeenCalledWith('/api/v1/invoices/i1/documents/latest/content', '_blank', 'noopener')
    expect(load).not.toHaveBeenCalled()
  })

  it('opens the tab in the click itself and sends it to the link the order detail gives', async () => {
    const opened = tab()
    const open = vi.fn(() => opened as unknown as Window)
    const load = vi.fn(async () => ({ invoiceDocumentUrl: 'https://marketplace.example/invoice/abc' }) as Detail)
    openOrderInvoiceDocument({ id: 'o1', invoiceId: null, hasInvoiceDocumentLink: true }, open, load)
    // Synchronously, before the read: no pop-up blocker refuses a window opened by the click.
    expect(open).toHaveBeenCalledWith('', '_blank')
    expect(opened.opener).toBeNull()
    expect(load).toHaveBeenCalledWith('o1')
    await vi.waitFor(() => expect(opened.location.replace).toHaveBeenCalledWith('https://marketplace.example/invoice/abc'))
    expect(opened.close).not.toHaveBeenCalled()
  })

  it('closes the tab again when the detail gives no usable link or cannot be read', async () => {
    for (const load of [vi.fn(async () => ({ invoiceDocumentUrl: null }) as Detail), vi.fn(async () => ({ invoiceDocumentUrl: 'javascript:alert(1)' }) as Detail), vi.fn(async () => { throw new Error('403') })]) {
      const opened = tab()
      openOrderInvoiceDocument({ id: 'o1', invoiceId: null, hasInvoiceDocumentLink: true }, () => opened as unknown as Window, load)
      await vi.waitFor(() => expect(opened.close).toHaveBeenCalled())
      expect(opened.location.replace).not.toHaveBeenCalled()
    }
  })

  it('opens nothing for an order without a document', () => {
    const open = vi.fn()
    openOrderInvoiceDocument({ id: 'o1', invoiceId: null, hasInvoiceDocumentLink: false }, open, vi.fn())
    expect(open).not.toHaveBeenCalled()
  })
})

// The app has no second window: a blank one opened first would only be lost.
describe('the order invoice document in the iOS app', () => {
  const open = vi.fn(() => null)
  const told = vi.fn()
  const writeFile = vi.fn(async (_options: { path: string }) => ({ uri: 'file:///x' }))
  const server = vi.fn(async (_url: string) => new Response('%PDF', { headers: { 'Content-Disposition': 'attachment; filename="RAV2026.pdf"' } }))
  const marketplaceOrder = { id: 'o1', invoiceId: null, hasInvoiceDocumentLink: true }
  let stop: () => void
  beforeEach(() => {
    const done = async () => undefined
    vi.stubGlobal('Capacitor', { Plugins: { Filesystem: { writeFile, deleteFile: done, rmdir: done }, Share: { share: done } }, isNativePlatform: () => true })
    vi.stubGlobal('open', open); vi.stubGlobal('fetch', server)
    stop = subscribeNativeFailures(told)
  })
  afterEach(() => { stop(); vi.unstubAllGlobals(); vi.clearAllMocks() })

  it('reads the panel invoice with the session and saves it', async () => {
    const load = vi.fn()
    openOrderInvoiceDocument({ id: 'o1', invoiceId: 'i1', hasInvoiceDocumentLink: true }, undefined, load)
    await vi.waitFor(() => expect(writeFile).toHaveBeenCalledOnce())
    expect(server.mock.calls[0][0]).toBe('/api/v1/invoices/i1/documents/latest/content')
    expect(writeFile.mock.calls[0][0].path).toMatch(/\/RAV2026\.pdf$/)
    expect(load).not.toHaveBeenCalled()
    expect(open).not.toHaveBeenCalled()
  })
  it('reads the order first and then hands the marketplace link to the system browser', async () => {
    let answer!: (detail: Detail) => void
    const load = vi.fn(() => new Promise<Detail>(resolve => { answer = resolve }))
    openOrderInvoiceDocument(marketplaceOrder, undefined, load)
    expect(load).toHaveBeenCalledWith('o1')
    expect(open).not.toHaveBeenCalled()
    answer({ invoiceDocumentUrl: 'https://marketplace.example/invoice/abc' } as Detail)
    await vi.waitFor(() => expect(open).toHaveBeenCalledExactlyOnceWith('https://marketplace.example/invoice/abc', '_blank', 'noopener'))
    expect(told).not.toHaveBeenCalled()
  })
  it('opens nothing and says so when there is no usable link or the order cannot be read', async () => {
    for (const load of [vi.fn(async () => ({ invoiceDocumentUrl: null }) as Detail), vi.fn(async () => ({ invoiceDocumentUrl: 'javascript:alert(1)' }) as Detail), vi.fn(async () => { throw new Error('403') })]) {
      told.mockClear()
      openOrderInvoiceDocument(marketplaceOrder, undefined, load)
      await vi.waitFor(() => expect(told).toHaveBeenCalledExactlyOnceWith('Belge açılamadı.'))
    }
    expect(open).not.toHaveBeenCalled()
  })
  it('opens nothing for an order without a document', () => {
    openOrderInvoiceDocument({ id: 'o1', invoiceId: null, hasInvoiceDocumentLink: false }, undefined, vi.fn())
    expect(open).not.toHaveBeenCalled()
    expect(server).not.toHaveBeenCalled()
  })
})
