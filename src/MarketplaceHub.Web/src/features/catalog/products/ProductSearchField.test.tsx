import { act } from 'react'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const listReads = vi.hoisted(() => [] as string[])
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string) => {
    if (path.startsWith('/products/summary')) return { totalCount: 0, activeCount: 0, outOfStockCount: 0, lowStockCount: 0, platforms: [] }
    if (path.startsWith('/products?')) { listReads.push(path); return { items: [], nextCursor: null, hasMore: false, totalCount: 0 } }
    if (path.startsWith('/jobs')) return []
    if (path.startsWith('/connections')) return { items: [], nextCursor: null, hasMore: false }
    if (path === '/catalog/product-tags') return { items: [], untaggedModelCount: 0 }
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})

import { ProductSearchField } from './ProductSearchField'
import { ProductsPage } from './ProductsPage'
import { ToastStackContext, type ToastStackApi } from '../../../shared/components/toast-stack-context'
import { cleanup, flush, render, settleWhileBusy, until } from '../../../test/render'

const scan = vi.fn()
const onChange = vi.fn()
const onSearch = vi.fn()
const show = vi.fn<ToastStackApi['show']>()
const enterApp = (methods: Record<string, unknown> = { scanBarcode: scan }) =>
  vi.stubGlobal('Capacitor', { Plugins: { CapacitorBarcodeScanner: methods }, isNativePlatform: () => true })
const refuseWith = (code: string) => scan.mockRejectedValue(Object.assign(new Error('plugin message'), { code }))

beforeEach(() => { listReads.length = 0 })
afterEach(() => { cleanup(); vi.unstubAllGlobals(); for (const mock of [scan, onChange, onSearch, show]) mock.mockReset() })

function open() {
  const toasts: ToastStackApi = { show, dismiss: () => undefined, dismissKey: () => undefined, dismissWhere: () => undefined }
  return render(<ToastStackContext value={toasts}><ProductSearchField value="" onChange={onChange} onSearch={onSearch} /></ToastStackContext>).host
}
const scanButton = (host: HTMLElement) => host.querySelector<HTMLButtonElement>('button[aria-label="Barkod Oku"]')
async function press(host: HTMLElement) { act(() => scanButton(host)!.click()); await flush(5) }

describe('Barkod Oku in the product search', () => {
  it('is not rendered in a browser or in an app build without the scanner', () => {
    const browser = open()
    expect(scanButton(browser)).toBeNull()
    expect(browser.querySelector('input[aria-label="Ürün ara"]')).not.toBeNull()
    enterApp({})
    expect(scanButton(open())).toBeNull()
  })

  it.each(['0123456789012', 'AB 12'])('puts %s in the field and searches it, unchanged', async text => {
    enterApp()
    scan.mockResolvedValue({ ScanResult: text, format: 9 })
    await press(open())
    expect(onChange).toHaveBeenCalledExactlyOnceWith(text)
    expect(onSearch).toHaveBeenCalledExactlyOnceWith(text)
    expect(show).not.toHaveBeenCalled()
  })

  it('does nothing when the scanner is closed', async () => {
    enterApp()
    refuseWith('OS-PLUG-BARC-0006')
    await press(open())
    expect(scan).toHaveBeenCalledTimes(1)
    for (const mock of [onChange, onSearch, show]) expect(mock).not.toHaveBeenCalled()
  })

  it.each([
    ['OS-PLUG-BARC-0007', "Kamera izni kapalı. iPhone Ayarlar'dan Ravencia için kamerayı açın."],
    ['OS-PLUG-BARC-0004', 'Barkod okunamadı.']
  ])('tells a failure once and searches nothing (%s)', async (code, message) => {
    enterApp()
    refuseWith(code)
    await press(open())
    expect(show).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ kind: 'error', message }))
    expect(onChange).not.toHaveBeenCalled()
    expect(onSearch).not.toHaveBeenCalled()
  })

  it('opens one scanner for two quick taps, and again after it closed', async () => {
    enterApp()
    let close = (_text: { ScanResult: string }) => undefined as void
    scan.mockReturnValueOnce(new Promise(resolve => { close = resolve }))
    const host = open()
    await press(host)
    await press(host)
    expect(scan).toHaveBeenCalledTimes(1)
    close({ ScanResult: '1' })
    await flush(5)
    scan.mockResolvedValue({ ScanResult: '2' })
    await press(host)
    expect(scan).toHaveBeenCalledTimes(2)
  })
})

describe('ProductsPage › Barkod Oku', () => {
  it('fills the search field and reads the list with the scanned barcode', async () => {
    enterApp()
    scan.mockResolvedValue({ ScanResult: '0123456789012', format: 9 })
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const { host } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/products']}><ProductsPage /></MemoryRouter></QueryClientProvider>)
    await settleWhileBusy(client)
    listReads.length = 0
    await press(host)
    expect(host.querySelector<HTMLInputElement>('.rr-filters input[aria-label="Ürün ara"]')!.value).toBe('0123456789012')
    await until(() => listReads.length, 'the search')
    expect(new URLSearchParams(listReads[0].split('?')[1]).get('search')).toBe('0123456789012')
  })
})
