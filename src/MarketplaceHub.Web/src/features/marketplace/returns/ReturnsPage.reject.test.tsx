import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, render, type, waitFor } from '../../../test/render'
import { ApiRequestError } from '../../../shared/api'

const line = { id: 'l1', orderLineId: 'ol1', sku: 'SKU', barcode: null, title: 'Gömlek', quantity: 1, remainingQuantity: 1, status: 'ACTION_REQUIRED', unitPrice: 100, imageUrl: null, returnAmounts: null, hasInventoryMapping: false }
const claim = {
  id: 'r1', externalClaimId: 'CL-1', orderNumber: '#1', status: 'ACTION_REQUIRED', rawStatus: 'WaitingInAction', reasonText: 'Beden küçük', reasonCode: null, actionDueAt: null, version: 1,
  customerName: 'Alıcı', orderedAt: '2026-10-10T08:00:00Z', orderAmount: 100, currency: 'TRY', cargoProviderName: 'Aras Kargo', cargoTrackingNumber: null, primaryImageUrl: null, productCount: 1, primaryBarcode: null,
  lines: [], packageNumber: null, invoiceStatus: 'FATURA_BILINMIYOR', grossAmount: 100, discountAmount: 0, isMicroExport: false, connectionId: 'c', platformCode: 'TRENDYOL', platformDisplayName: 'Trendyol', returnAmounts: null, rowKey: null
}
const api = vi.hoisted(() => ({ uploads: 0, decisions: [] as Array<{ evidenceAssetIds: string[] }>, failure: null as Error | null, uploadFailure: null as Error | null, held: null as Promise<void> | null }))
vi.mock('../../../shared/api', async importOriginal => {
  const hubApi = vi.fn(async (path: string, init?: RequestInit) => {
    if (path === '/files/return-evidence') { if (api.held) await api.held; if (api.uploadFailure) throw api.uploadFailure; return { id: `asset-${++api.uploads}` } }
    if (path === '/returns/r1/actions') { api.decisions.push(JSON.parse(String(init!.body))); if (api.failure) throw api.failure; return { ...claim, status: 'REJECTED' } }
    if (path === '/returns/r1/rejection-reasons') return [{ id: '1', name: 'Kusurlu', evidenceRequired: true }]
    if (path === '/returns/r1') return { ...claim, lines: [line], allowedActions: ['APPROVE', 'REJECT'], externalWritesEnabled: true, decisionPending: false, wholeClaimDecision: false, rejectNeedsReturnShipment: false, customerRequest: null }
    if (path.startsWith('/returns/summary')) return { tabCounts: {}, platforms: [], cargoProviders: [], reasons: [], invoiceStatuses: [], unfilteredCount: 1, metrics: null }
    if (path.startsWith('/returns?')) return { items: [claim], nextCursor: null, hasMore: false, totalCount: 1 }
    return []
  })
  return { ...(await importOriginal<typeof import('../../../shared/api')>()), hubApi, hubPoll: hubApi, loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})

import { ReturnsPage } from './ReturnPages'

beforeEach(() => { api.uploads = 0; api.decisions = []; api.failure = null; api.uploadFailure = null; api.held = null; localStorage.clear() })
afterEach(cleanup)

const press = (selector: string, text: string) => act(async () => { byText<HTMLButtonElement>(document.body, selector, text).click() })
const kept = () => [...document.querySelectorAll('button[title="Dosyayı Kaldır"]')].map(button => button.textContent)
async function upload(name: string) {
  const input = document.querySelector<HTMLInputElement>('.rr-drop input[type="file"]')!
  Object.defineProperty(input, 'files', { configurable: true, value: [new File(['x'], name, { type: 'image/png' })] })
  await act(async () => { input.dispatchEvent(new Event('change', { bubbles: true })) })
  await waitFor(() => kept().includes(name))
}
async function openReject() {
  const { host } = render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><MemoryRouter initialEntries={['/returns']}><ReturnsPage /></MemoryRouter></QueryClientProvider>)
  const menu = await waitFor(() => byText<HTMLButtonElement>(host, 'button.rr-trigger', 'İşlemler'))
  act(() => { menu.click() })
  await press('[role="menuitem"]', 'İade Ret Talebi')
  const reason = await waitFor(() => { const found = document.querySelector<HTMLButtonElement>('button[aria-label^="Trendyol Ret Nedeni"]'); return found && !found.disabled ? found : null })
  act(() => { reason.click() })
  await press('[role="option"]', 'Kusurlu')
  type(document.querySelector<HTMLTextAreaElement>('textarea[name="explanation"]')!, 'Ürün kullanılmış')
}
async function send() {
  await press('button[type="submit"]', 'Ret Kararını Gönder')
  await press('button', 'Kararı Onayla')
}

describe('rejecting a return', () => {
  // L49-5: a file uploaded by mistake could not be taken back; both went to the marketplace.
  it('sends only the evidence that was kept', async () => {
    await openReject()
    await upload('yanlis.png')
    await upload('dogru.png')
    expect(kept()).toEqual(['yanlis.png', 'dogru.png'])
    await act(async () => { document.querySelector<HTMLButtonElement>('button[aria-label="yanlis.png dosyasını kaldır"]')!.click() })
    expect(kept()).toEqual(['dogru.png'])
    expect(document.body.textContent).toContain('1 kanıt hazır')
    await send()
    expect(api.decisions.map(decision => decision.evidenceAssetIds)).toEqual([['asset-2']])
  })

  it('shows why the server did not take an evidence file', async () => {
    const reason = 'Yüklediğiniz kanıtları iade kararıyla gönderin ya da 24 saat sonra yeniden deneyin.'
    api.uploadFailure = new ApiRequestError(reason, 409, 'EVIDENCE_UNATTACHED_LIMIT')
    await openReject()
    const input = document.querySelector<HTMLInputElement>('.rr-drop input[type="file"]')!
    Object.defineProperty(input, 'files', { configurable: true, value: [new File(['x'], 'kanit.png', { type: 'image/png' })] })
    await act(async () => { input.dispatchEvent(new Event('change', { bubbles: true })) })
    await waitFor(() => Object.values({ ...localStorage }).join(' ').includes(reason))
    expect(kept()).toEqual([])
  })

  it('holds the send while a file is still uploading', async () => {
    await openReject()
    await upload('dogru.png')
    let release!: () => void
    api.held = new Promise<void>(resolve => { release = resolve })
    const input = document.querySelector<HTMLInputElement>('.rr-drop input[type="file"]')!
    Object.defineProperty(input, 'files', { configurable: true, value: [new File(['x'], 'ikinci.png', { type: 'image/png' })] })
    await act(async () => { input.dispatchEvent(new Event('change', { bubbles: true })) })
    const submit = () => document.querySelector<HTMLButtonElement>('button[type="submit"]')!
    expect(submit().textContent).toBe('Yükleniyor…')
    expect(submit().disabled).toBe(true)
    await act(async () => { release() })
    await waitFor(() => kept().includes('ikinci.png'))
    expect(submit().textContent).toBe('Ret Kararını Gönder')
    expect(submit().disabled).toBe(false)
  })

  // L49-3: the title read "İletilemedi" over a text that said the marketplace's answer was not final.
  it('says the decision is being verified and closes when its result is not known yet', async () => {
    api.failure = new ApiRequestError('Pazaryerinin yanıtı kesinleşmedi.', 409, 'EXTERNAL_EFFECT_VERIFYING')
    await openReject()
    await upload('dogru.png')
    await send()
    await waitFor(() => !document.querySelector('.rr-modal'))
    expect(localStorage.length).toBeGreaterThan(0)
    const history = Object.values({ ...localStorage }).join(' ')
    expect(history).toContain('İade Kararı Doğrulanıyor')
    expect(history).toContain('iade kararı doğrulanıyor: Pazaryerinin yanıtı kesinleşmedi.')
    expect(history).not.toMatch(/iletilemedi/iu)
  })

  it('keeps the window and says "iletilemedi" for a refusal', async () => {
    api.failure = new ApiRequestError('Talep kapanmış.', 422, 'RETURN_ACTION_NOT_ALLOWED')
    await openReject()
    await upload('dogru.png')
    await send()
    expect(document.querySelector('.rr-modal')).not.toBeNull()
    expect(Object.values({ ...localStorage }).join(' ')).toContain('İade Kararı İletilemedi')
  })
})
