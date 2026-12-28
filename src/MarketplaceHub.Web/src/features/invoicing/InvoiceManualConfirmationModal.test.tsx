import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { InvoiceManualConfirmationModal } from './InvoiceManualConfirmationModal'
import type { InvoiceWorkspace } from './invoice-workspace-model'

const item = { orderId: 'o1', packageId: 'p1', orderNumber: 'TY-1001', platformCode: 'TRENDYOL', platformDisplayName: 'Trendyol', customerName: 'Test Alıcı', invoiceStatus: 'FATURA_REDDEDILDI', invoiceErrorCode: 'INVOICE_PRE_ISSUE_RECEIVER_UNCERTAIN', invoiceNumber: null } as unknown as InvoiceWorkspace
let container: HTMLDivElement
let root: Root
const button = (label: string) => Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).find(entry => entry.textContent === label)

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  container = document.body.appendChild(document.createElement('div'))
  root = createRoot(container)
})
afterEach(() => { act(() => root.unmount()); container.remove() })

// Owner, 23 Dec 2026 ("Onayımla Yeniden Açılsın"): the statement is his own tick, and the dialog says what he takes on.
describe('Sağlayıcıda Fatura Yok, Yeniden Gönder', () => {
  it('opens only after the owner ticks that he looked at E-Faturam, and says a wrong word makes two invoices', async () => {
    const confirm = vi.fn()
    await act(async () => { root.render(<InvoiceManualConfirmationModal kind="noRemote" item={item} onCancel={() => {}} onConfirm={confirm} />) })
    expect(document.body.textContent).toContain('E-Faturam’da baktım, bu fatura kesilmemiş.')
    expect(document.body.textContent).toContain('iki fatura kesilmiş olur')
    expect(document.body.textContent).toContain('onaylamadan hiçbir şey gönderilmez')
    expect(button('Yeniden Gönderilebilir Yap')!.disabled).toBe(true)
    await act(async () => { document.body.querySelector<HTMLInputElement>('input[type="checkbox"]')!.click() })
    await act(async () => { button('Yeniden Gönderilebilir Yap')!.click() })
    expect(confirm).toHaveBeenCalledTimes(1)
  })

  // K2-5: where the panel cannot read E-Faturam by its own id, the dialog says so and asks for the search by the order number.
  it('says the panel cannot read E-Faturam on such a connection and asks for the search by order number', async () => {
    await act(async () => { root.render(<InvoiceManualConfirmationModal kind="noRemote" item={item} orderNumberSearch onCancel={() => {}} onConfirm={() => {}} />) })
    expect(document.body.textContent).toContain('E-Faturam’dan okuyamıyor')
    expect(document.body.textContent).toContain('TY-1001 sipariş numarasıyla aradım, fatura yok.')
    expect(document.body.textContent).not.toContain('E-Faturam’da baktım')
  })

  it('promises a new invoice after closing the old one only while the invoice switch is on', async () => {
    for (const invoiceCreationEnabled of [true, false]) for (const kind of ['replace', 'replaceRejected'] as const) {
      await act(async () => { root.render(<InvoiceManualConfirmationModal kind={kind} item={{ ...item, invoiceCreationEnabled }} onCancel={() => {}} onConfirm={() => {}} />) })
      expect(document.body.textContent?.includes('yeni fatura kesebilirsiniz')).toBe(invoiceCreationEnabled)
      expect(document.body.textContent?.includes('yenisi panelden kesilemez')).toBe(!invoiceCreationEnabled)
    }
  })

  it('asks no tick for the other confirmations', async () => {
    await act(async () => { root.render(<InvoiceManualConfirmationModal kind="delivered" item={item} onCancel={() => {}} onConfirm={() => {}} />) })
    expect(button('Faturayı Tamamla')!.disabled).toBe(false)
  })
})
