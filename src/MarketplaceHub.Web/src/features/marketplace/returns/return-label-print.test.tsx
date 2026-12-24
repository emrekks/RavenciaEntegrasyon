import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, render, waitFor } from '../../../test/render'

// A rejected return without a package back to the customer: the one whose label can be printed.
const rejected = vi.hoisted(() => ({
  id: 'r1', externalClaimId: 'CL-1', orderNumber: '#1', status: 'REJECTED', rawStatus: 'Rejected', reasonText: 'Beden küçük', reasonCode: null, actionDueAt: null, version: 1,
  customerName: 'Ali <b>', orderedAt: '2026-10-10T08:00:00Z', orderAmount: 100, currency: 'TRY', cargoProviderName: 'Aras Kargo', cargoTrackingNumber: null, primaryImageUrl: null,
  productCount: 1, primaryBarcode: null, lines: [], packageNumber: null, invoiceStatus: 'FATURA_BILINMIYOR', grossAmount: 100, discountAmount: 0, isMicroExport: false,
  connectionId: 'c', platformCode: 'TRENDYOL', platformDisplayName: 'Trendyol', lineStatuses: {}, returnAmounts: null, rowKey: null
}))
vi.mock('../../../shared/api', async importOriginal => {
  const hubApi = vi.fn(async (path: string) => path.startsWith('/returns/summary')
    ? { tabCounts: {}, platforms: [], cargoProviders: [], reasons: [], invoiceStatuses: [], unfilteredCount: 1, metrics: {} }
    : path.startsWith('/returns?') ? { items: [rejected], nextCursor: null, hasMore: false, totalCount: 1 } : [])
  return { ...(await importOriginal<typeof import('../../../shared/api')>()), hubApi, hubPoll: hubApi, loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})

import { ReturnsPage } from './ReturnPages'

const steps: string[] = []
const popup = { document: { write: (html: string) => { steps.push(html) }, close: () => { steps.push('close') } }, focus: () => { steps.push('focus') }, print: () => { steps.push('print') } }
const open = vi.fn((): typeof popup | null => popup)
const printHtml = vi.fn(async (_options: { html: string }) => undefined)
// The toast words its message as a title.
const failure = 'Yazdırma Başlatılamadı'
const windowOpen = () => document.body.textContent?.includes('Yazdırma Önizlemesi')

beforeEach(() => vi.stubGlobal('open', open))
afterEach(() => { cleanup(); steps.length = 0; vi.clearAllMocks(); vi.unstubAllGlobals() })

async function printLabel() {
  const { host } = render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><MemoryRouter initialEntries={['/returns']}><ReturnsPage /></MemoryRouter></QueryClientProvider>)
  const menu = await waitFor(() => byText<HTMLButtonElement>(host, 'button.rr-trigger', 'İşlemler'))
  act(() => { menu.click() })
  act(() => { byText<HTMLButtonElement>(document.body, '[role="menuitem"]', 'İade Etiketi Yazdır').click() })
  await act(async () => { byText<HTMLButtonElement>(document.body, 'button.rr-primary', 'Yazdır').click() })
}

describe('printing a return label', () => {
  it('prints from a popup in a browser and closes the window', async () => {
    await printLabel()
    expect(open).toHaveBeenCalledExactlyOnceWith('', '_blank', 'popup,width=760,height=650')
    expect(steps[0]).toMatch(/^<!doctype html>.*İade Etiketi.*<\/html>$/su)
    expect(steps[0]).not.toContain('<b>')
    expect(steps.slice(1)).toEqual(['close', 'focus', 'print'])
    expect(windowOpen()).toBe(false)
  })
  // F3-2: the window closed without a word and no label came out.
  it('stays open and says so when a browser blocks the popup, and prints on the next press', async () => {
    open.mockReturnValueOnce(null)
    await printLabel()
    expect(windowOpen()).toBe(true)
    expect(document.body.textContent).toContain(failure)
    expect(document.body.textContent).toContain('açılır pencere izni')
    await act(async () => { byText<HTMLButtonElement>(document.body, 'button.rr-primary', 'Yazdır').click() })
    expect(windowOpen()).toBe(false)
    expect(steps.at(-1)).toBe('print')
  })
  it('hands the same document to the shell in the app; a failure keeps the window open and says so', async () => {
    vi.stubGlobal('Capacitor', { Plugins: { RavenciaShell: { print: printHtml, printHtml } }, isNativePlatform: () => true })
    printHtml.mockRejectedValueOnce(new Error('no printer'))
    await printLabel()
    expect(printHtml.mock.calls[0][0].html).toMatch(/^<!doctype html>.*<\/html>$/su)
    expect(document.body.textContent).toContain(failure)
    expect(windowOpen()).toBe(true)
    await act(async () => { byText<HTMLButtonElement>(document.body, 'button.rr-primary', 'Yazdır').click() })
    expect(windowOpen()).toBe(false)
    expect(open).not.toHaveBeenCalled()
  })
})
