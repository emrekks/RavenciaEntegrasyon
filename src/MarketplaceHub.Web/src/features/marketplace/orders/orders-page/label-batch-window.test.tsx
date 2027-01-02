import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, render, waitFor } from '../../../../test/render'

const recordShippingLabelsPrinted = vi.hoisted(() => vi.fn(async () => undefined))
vi.mock('../label-printed', () => ({ recordShippingLabelsPrinted }))
const fresh = vi.hoisted(() => ({ status: {} as Record<string, string> }))
vi.mock('../../../../shared/api', async importOriginal => ({
  ...(await importOriginal<typeof import('../../../../shared/api')>()),
  hubApi: vi.fn(async (path: string) => {
    const id = path.split('/').at(-1)!
    return { id, derivedStatus: fresh.status[id] ?? 'NEW', customerName: 'Alıcı', customerEmail: null, shipmentAddress: null, shipmentAddressJson: '{}' }
  })
}))

import { defaultShippingLabelSettings, type ShippingLabelFormat } from '../../../shipping'
import type { Order } from '../../shared'
import { ShippingLabelBatchModal, ShippingLabelModal } from './OrderShippingModals'

const order = (id: string) => ({
  id, labelPrintedAt: null, orderNumber: `N-${id}`, derivedStatus: 'NEW', platformCode: 'TRENDYOL', customerName: 'Alıcı', cargoProviderName: 'Aras', cargoTrackingNumber: `T-${id}`,
  packages: [], lines: [], shipmentAddress: null
}) as unknown as Order

const printPage = vi.fn()
beforeEach(() => vi.stubGlobal('print', printPage))
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.restoreAllMocks(); vi.clearAllMocks(); fresh.status = {} })

const body = () => document.body.textContent ?? ''
const printButton = () => byText<HTMLButtonElement>(document.body, 'button.rr-primary', 'Yazdır')
async function open(ids: string[], format: ShippingLabelFormat = 'sticker') {
  const items = ids.map(order)
  render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <ShippingLabelBatchModal items={items} settings={defaultShippingLabelSettings} format={format} onClose={() => undefined} onPrinted={() => undefined} />
  </QueryClientProvider>)
  await waitFor(() => !body().includes('Alıcı bilgileri yükleniyor'))
}

describe('the bulk label window', () => {
  // The labels are measured where they stand: nothing measures inside display:none, and no text was fitted in the bulk print.
  it('lays its labels out on screen, out of the accessibility tree, not hidden with display:none', async () => {
    await open(['1', '2'])
    const labels = document.querySelector('.shipping-label-batch-preview')!
    expect(labels.querySelectorAll('.lbl-sheet')).toHaveLength(2)
    expect(labels.closest('.rr-print-only')).toBeNull()
    expect(labels.getAttribute('aria-hidden')).toBe('true')
  })

  it('names the orders and the blocks whose text is cut', async () => {
    const address = defaultShippingLabelSettings.layout.sticker.find(block => block.kind === 'address')!
    vi.spyOn(Element.prototype, 'scrollWidth', 'get').mockImplementation(function (this: Element) { return this.getAttribute('data-block-id') === address.id ? 50 : 0 })
    await open(['1', '2'])
    const notice = await waitFor(() => byText(document.body, '[role="status"]', 'Sığmayan Yazı:'))
    expect(notice.textContent).toContain('2 etikette (#N-1: Teslimat Adresi; #N-2: Teslimat Adresi)')
  })

  it('says nothing about cut text when every text fits', async () => {
    await open(['1', '2'])
    expect(body()).not.toContain('Sığmayan Yazı')
  })

  it('leaves out an order cancelled meanwhile, names it, and prints and marks the others', async () => {
    fresh.status = { 2: 'CANCELLED', 3: 'PARTIALLY_CANCELLED' }
    await open(['1', '2', '3'])
    expect(byText(document.body, '[role="status"]', 'İptal Edildi, Etiketi Basılmaz:').textContent).toMatch(/: #?N-2$/u)
    expect(document.querySelectorAll('.shipping-label-batch-preview .lbl-sheet')).toHaveLength(2)
    expect(body()).toContain('2 etiket yazdırılmaya hazır.')
    await act(async () => { printButton().click() })
    await waitFor(() => recordShippingLabelsPrinted.mock.calls.length === 1)
    expect(recordShippingLabelsPrinted).toHaveBeenCalledWith(['1', '3'], 'sticker', expect.any(Function), expect.any(QueryClient))
  })

  it('the single window prints no order cancelled meanwhile either, but a partly cancelled one', async () => {
    fresh.status = { 2: 'CANCELLED', 3: 'PARTIALLY_CANCELLED' }
    for (const [id, off] of [['2', true], ['3', false]] as const) {
      render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <ShippingLabelModal item={order(id)} settings={defaultShippingLabelSettings} format="sticker" onClose={() => undefined} />
      </QueryClientProvider>)
      await waitFor(() => !body().includes('Alıcı bilgileri yükleniyor'))
      expect([printButton().disabled, body().includes('İptal Edildi, Etiketi Basılmaz:')]).toEqual([off, off])
      cleanup()
    }
  })

  it('prints nothing when every picked order was cancelled', async () => {
    fresh.status = { 1: 'CANCELLED' }
    await open(['1'])
    await waitFor(() => body().includes('İptal Edildi'))
    expect(printButton().disabled).toBe(true)
  })

  it.each([['a4', 'A4 Kargo Etiketlerini Yazdır'], ['sticker', 'Kargo Stickerlarını Yazdır']] as const)('is titled by the %s label it prints', async (format, title) => {
    await open(['1'], format)
    expect(body()).toContain(title)
    expect(body()).not.toContain(format === 'a4' ? 'Stickerlarını' : 'A4 Kargo')
  })
})
