import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, render, waitFor } from '../../../../test/render'

const recordShippingLabelsPrinted = vi.hoisted(() => vi.fn(async () => undefined))
vi.mock('../label-printed', () => ({ recordShippingLabelsPrinted }))
const detail = vi.hoisted(() => ({ id: 'o1', customerName: 'Alıcı', customerEmail: null, shipmentAddress: null, shipmentAddressJson: '{}' }))
vi.mock('../../../../shared/api', async importOriginal => ({
  ...(await importOriginal<typeof import('../../../../shared/api')>()),
  hubApi: vi.fn(async () => detail)
}))

import { defaultShippingLabelSettings } from '../../../shipping'
import type { Order } from '../../shared'
import { ShippingLabelBatchModal, ShippingLabelModal } from './OrderShippingModals'

const order = {
  id: 'o1', labelPrintedAt: null, orderNumber: 'N-1', platformCode: 'TRENDYOL', customerName: 'Alıcı', cargoProviderName: 'Aras', cargoTrackingNumber: 'T-1',
  packages: [], lines: [], shipmentAddress: null
} as unknown as Order
const windows = {
  single: <ShippingLabelModal item={order} settings={defaultShippingLabelSettings} format="sticker" onClose={() => undefined} />,
  batch: <ShippingLabelBatchModal items={[order]} settings={defaultShippingLabelSettings} format="sticker" onClose={() => undefined} onPrinted={() => undefined} />
}
const pagePrint = vi.fn()
const shellPrint = vi.fn(async () => undefined)
const stubShell = (plugin: Record<string, unknown>) => vi.stubGlobal('Capacitor', { Plugins: { RavenciaShell: plugin }, isNativePlatform: () => true })
// The toast words its message as a title.
const failure = 'Yazdırma Başlatılamadı'

beforeEach(() => vi.stubGlobal('print', pagePrint))
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.clearAllMocks() })

async function pressPrint(name: keyof typeof windows) {
  render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>{windows[name]}</QueryClientProvider>)
  const button = await waitFor(() => { const found = byText<HTMLButtonElement>(document.body, 'button.rr-primary', 'Yazdır'); return found.disabled ? null : found })
  await act(async () => { button.click() })
}

describe.each(['single', 'batch'] as const)('Yazdır in the %s label window', name => {
  it('records the label as printed after the print dialog of a browser', async () => {
    recordShippingLabelsPrinted.mockImplementationOnce(async () => { expect(pagePrint).toHaveBeenCalledOnce() })
    await pressPrint(name)
    await waitFor(() => recordShippingLabelsPrinted.mock.calls.length === 1)
    expect(recordShippingLabelsPrinted).toHaveBeenCalledWith(['o1'], 'sticker', expect.any(Function), expect.any(QueryClient))
    expect(document.body.textContent).not.toContain(failure)
  })
  it('records it in the app once the print sheet is open', async () => {
    let opened!: () => void
    shellPrint.mockImplementationOnce(() => new Promise<undefined>(resolve => { opened = () => resolve(undefined) }))
    stubShell({ print: shellPrint, printHtml: shellPrint })
    await pressPrint(name)
    expect(shellPrint).toHaveBeenCalledOnce()
    expect(recordShippingLabelsPrinted).not.toHaveBeenCalled()
    await act(async () => { opened() })
    await waitFor(() => recordShippingLabelsPrinted.mock.calls.length === 1)
    expect(pagePrint).not.toHaveBeenCalled()
  })
  it('does nothing on a second press while the print sheet is opening', async () => {
    let opened!: () => void
    shellPrint.mockImplementationOnce(() => new Promise<undefined>(resolve => { opened = () => resolve(undefined) }))
    stubShell({ print: shellPrint, printHtml: shellPrint })
    await pressPrint(name)
    await act(async () => { byText<HTMLButtonElement>(document.body, 'button.rr-primary', 'Yazdır').click() })
    expect(shellPrint).toHaveBeenCalledOnce()
    expect(document.body.textContent).not.toContain(failure)
    await act(async () => { opened() })
    await waitFor(() => recordShippingLabelsPrinted.mock.calls.length > 0)
    expect(recordShippingLabelsPrinted).toHaveBeenCalledOnce()
    expect(document.body.textContent).not.toContain(failure)
    await act(async () => { byText<HTMLButtonElement>(document.body, 'button.rr-primary', 'Yazdır').click() })
    expect(shellPrint).toHaveBeenCalledTimes(2)
  })
  it('records nothing and says so when the app could not print', async () => {
    shellPrint.mockRejectedValueOnce(new Error('no printer'))
    stubShell({ print: shellPrint, printHtml: shellPrint })
    await pressPrint(name)
    await waitFor(() => document.body.textContent?.includes(failure))
    expect(recordShippingLabelsPrinted).not.toHaveBeenCalled()
  })
  it('records nothing and says so in an app build that cannot print', async () => {
    stubShell({})
    await pressPrint(name)
    await waitFor(() => document.body.textContent?.includes(failure))
    expect(recordShippingLabelsPrinted).not.toHaveBeenCalled()
  })
})

// L49-4: with Sticker as the default label, A4 Etiketi Yazdır printed a sticker all the same.
it.each([['a4', 'A4 Kargo Etiketi'], ['sticker', 'Sticker Kargo Etiketi']] as const)('opens the %s label that was asked for, whatever the default is', async (format, title) => {
  const defaultFormat = format === 'a4' ? 'sticker' : 'a4'
  render(<QueryClientProvider client={new QueryClient()}><ShippingLabelModal item={order} settings={{ ...defaultShippingLabelSettings, defaultFormat }} format={format} onClose={() => undefined} /></QueryClientProvider>)
  await waitFor(() => document.body.textContent?.includes(title))
  expect(document.querySelector(`.shipping-label-modal.format-${format}`)).not.toBeNull()
})
