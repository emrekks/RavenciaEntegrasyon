import { act, type ComponentProps } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

vi.mock('../../shared/hooks/useCanSendInvoices', () => ({ invoiceSendDeniedReason: '', useCanSendInvoices: () => true }))

import { InvoiceReferenceActionsMenu } from './InvoiceReferenceActionsMenu'

type MenuProps = ComponentProps<typeof InvoiceReferenceActionsMenu>

// A delivered invoice reads "Faturası Mevcut", or "İnceleme Gerekli" while it waits for the owner: the same action on both.
describe('InvoiceReferenceActionsMenu of a delivered invoice', () => {
  let container: HTMLDivElement
  let root: Root
  beforeEach(() => { container = document.createElement('div'); document.body.append(container); root = createRoot(container) })
  afterEach(() => { act(() => root.unmount()); container.remove() })

  it.each(['FATURA_KONTROLDE', 'FATURA_INCELEME_GEREKLI'])('offers the portal cancellation for %s', invoiceStatus => {
    const item = { platformCode: 'TRENDYOL', orderNumber: 'TY-1', invoiceId: 'invoice-1', invoiceNumber: 'GIB2026000000001', invoiceStatus, invoiceCreationEnabled: true } as MenuProps['item']
    const replace = vi.fn()
    act(() => root.render(<InvoiceReferenceActionsMenu {...({ item, onReplaceCancelledInvoice: replace } as unknown as MenuProps)} />))
    act(() => container.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
    const entry = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(button => button.textContent === 'Portalda İptal Ettim, Yeni Fatura Kes')!
    act(() => entry.click())
    expect(replace).toHaveBeenCalledTimes(1)
  })

  // The connection's switch off: the server refuses every new invoice, so nothing in the menu offers one.
  it.each([true, false])('offers a new invoice of a returned order and after a cancellation only where the switch is on: %s', invoiceCreationEnabled => {
    const show = (item: object) => {
      act(() => root.render(<InvoiceReferenceActionsMenu key={JSON.stringify(item)} {...({ item: { platformCode: 'TRENDYOL', orderNumber: 'TY-2', invoiceCreationEnabled, ...item } } as unknown as MenuProps)} />))
      act(() => container.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
      return Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
    }
    const create = show({ invoiceId: null, invoiceStatus: 'FATURA_BEKLIYOR', noInvoiceDue: 'RETURNED' }).find(entry => entry.textContent === 'Fatura Oluştur')!
    expect(create.disabled).toBe(!invoiceCreationEnabled)
    if (!invoiceCreationEnabled) expect(create.title).toContain('Fatura oluşturma bu bağlantı ayarlarında kapalı')
    const labels = show({ invoiceId: 'invoice-2', invoiceNumber: 'GIB2026000000002', invoiceStatus: 'FATURA_KONTROLDE' }).map(entry => entry.textContent)
    expect(labels).toContain(invoiceCreationEnabled ? 'Portalda İptal Ettim, Yeni Fatura Kes' : 'Portalda İptal Ettim')
  })
})
