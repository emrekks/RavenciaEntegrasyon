import { act, StrictMode, useState } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { pttStore, salePreview } from './sale-request.fixture'
import type { SalePreview } from './sale-request'

const calls: Array<{ path: string; body: unknown }> = []
const server: { preview: SalePreview; job: { status: string; lastErrorSummary: string | null } } = { preview: salePreview(), job: { status: 'SUCCEEDED', lastErrorSummary: null } }

vi.mock('../../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../../shared/api')>(),
  hubApi: vi.fn(async (path: string, init?: { body?: string }) => {
    calls.push({ path, body: JSON.parse(init?.body ?? '{}') })
    return path.endsWith('/preview') ? server.preview : { jobId: 'j1' }
  }),
  hubPoll: vi.fn(async () => ({ job: { id: 'j1', lastErrorCode: null, ...server.job }, variantResults: null }))
}))

import { ToastStackContext } from '../../../shared/components/toast-stack-context'
import { byText, cleanup, click, render, waitFor } from '../../../test/render'
import { ProductSaleFlow, type SaleIntent } from './ProductSaleFlow'

const oneModel = { ...pttStore, open: { ...pttStore.open, models: 1, cards: 4, variants: 24, extraCards: 0, alreadyModels: 0 } }
const shown: Array<{ kind: string; title: string; message?: string; lines?: string[] }> = []
const refresh = vi.fn()

function Harness({ close }: { close: boolean | undefined }) {
  const [intent, setIntent] = useState<SaleIntent | null>(null)
  return <><button type="button" onClick={() => setIntent({ productIds: ['p1', 'p2'], close, mark: { model: 'MZ036YNC', platformCode: 'PTTAVM' } })}>sor</button>
    {intent && <StrictMode><ProductSaleFlow intent={intent} refresh={refresh} onDone={() => setIntent(null)} /></StrictMode>}</>
}
const mount = (close: boolean | 'none' = false) => {
  const { host } = render(<QueryClientProvider client={new QueryClient()}>
    <ToastStackContext.Provider value={{ show: (toast: object) => { shown.push(toast as (typeof shown)[number]) }, dismiss: () => undefined } as never}><Harness close={close === 'none' ? undefined : close} /></ToastStackContext.Provider>
  </QueryClientProvider>)
  return byText(host, 'button', 'sor')
}
const dialog = () => document.querySelector<HTMLElement>('.rv-confirm-dialog')
const sent = () => calls.filter(call => !call.path.endsWith('/preview'))

beforeEach(() => { calls.length = 0; shown.length = 0; refresh.mockClear(); server.preview = salePreview(oneModel); server.job = { status: 'SUCCEEDED', lastErrorSummary: null } })
afterEach(cleanup)

describe('opening one model on one marketplace', () => {
  it('asks first, sends only after the yes, and tells the result once the job ended', async () => {
    click(mount())
    await waitFor(dialog)
    expect(dialog()!.textContent).toContain('PttAVM’de Satışa Açılsın mı?')
    expect(dialog()!.textContent).toContain('MZ036YNC: 4 renk kartındaki 24 varyant')
    expect(dialog()!.textContent).toContain('Diğer pazaryerleri')
    expect(sent()).toEqual([])
    click(byText(dialog()!, 'button', 'Satışa Aç'))
    await waitFor(() => shown.some(toast => toast.title === 'PttAVM’de Satışa Açıldı'))
    expect(sent()).toEqual([{ path: '/products/sale-status', body: { productIds: ['p1', 'p2'], connectionId: 'c-ptt', close: false, expected: { models: 1, cards: 4, variants: 24 } } }])
    expect(refresh).toHaveBeenCalledTimes(1)
  })

  it('sends nothing when the owner says no', async () => {
    click(mount())
    await waitFor(dialog)
    click(byText(dialog()!, 'button', 'Vazgeç'))
    await waitFor(() => !dialog())
    expect(sent()).toEqual([])
  })

  it('reads once for a double press and asks once', async () => {
    const button = mount()
    act(() => { button.click(); button.click() })
    await waitFor(dialog)
    expect(calls).toHaveLength(1)
    expect(document.querySelectorAll('.rv-confirm-dialog')).toHaveLength(1)
  })

  it('says why instead of asking when nothing would change or the store takes no request', async () => {
    server.preview = salePreview({ ...oneModel, open: { ...oneModel.open, models: 0, alreadyModels: 1 } })
    click(mount())
    await waitFor(() => shown.length > 0)
    expect(shown[0]).toMatchObject({ kind: 'info', message: 'MZ036YNC: PttAVM’de zaten satışa açık.' })
    cleanup()
    shown.length = 0
    server.preview = salePreview({ ...oneModel, ready: false, notReadyReason: 'Pazaryerine gönderim kapalı.' })
    click(mount())
    await waitFor(() => shown.length > 0)
    expect(shown[0]).toMatchObject({ kind: 'error', title: 'PttAVM’de Satışa Açılamadı', message: 'Pazaryerine gönderim kapalı.' })
    expect(dialog()).toBeNull()
    expect(sent()).toEqual([])
  })

  it('shows the marketplace’s own words when it refused', async () => {
    server.job = { status: 'BLOCKED', lastErrorSummary: 'PttAVM isteği reddetti: Ürün bulunamadı.' }
    click(mount(true))
    await waitFor(dialog)
    click(byText(dialog()!, 'button', 'Satışa Kapat'))
    const toast = await waitFor(() => shown.find(item => item.title === 'PttAVM’de Satışa Kapatılamadı'))
    expect(JSON.stringify(toast)).toContain('Ürün bulunamadı')
  })

  it('lets the owner pick when the marketplace has more than one store', async () => {
    server.preview = salePreview(oneModel, { ...oneModel, connectionId: 'c-ptt-2', displayName: 'PttAVM 2' })
    click(mount())
    await waitFor(() => document.querySelectorAll('.rr-sale-stores > li').length === 2)
    expect(dialog()).toBeNull()
  })

  // A mark's card offers one action, Satış Durumunu Güncelle (owner, 19 Dec 2026): the window on that marketplace, its store ticked
  // once the owner picks the direction, and nothing asked or sent before its own button.
  it('opens the window on the mark’s marketplace when no direction was chosen', async () => {
    server.preview = salePreview(oneModel, { ...oneModel, connectionId: 'c-pzr', platformCode: 'PAZARAMA', displayName: 'Pazarama' })
    click(mount('none'))
    await waitFor(() => document.querySelector('.rr-sale-stores > li'))
    expect(dialog()).toBeNull()
    expect(Array.from(document.querySelectorAll('.rr-sale-stores > li .rr-sale-name'), name => name.textContent)).toEqual(['PttAVM'])
    click(byText(document.body, 'button', 'Satışa Aç1 mağaza'))
    expect(document.querySelector<HTMLInputElement>('.rr-sale-stores > li input')!.checked).toBe(true)
    expect(sent()).toEqual([])
  })
})
