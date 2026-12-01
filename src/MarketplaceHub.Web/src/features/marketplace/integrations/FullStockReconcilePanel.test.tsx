import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'
import { durationText, runFigures, scheduleText, summaryFigures } from './full-stock-reconcile'

// Made-up store and numbers; nothing reaches a marketplace.
const summary = {
  connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağazam', eligible: true, skipReason: null, toSend: 3140, zero: 1949, positive: 1191, neverSent: 3060,
  units: 3140, batchSize: 500, expectedMinutes: 105, priceNote: 'Fiyatlar değişmez; yalnız stok gönderilir.', excluded: [{ reason: 'Taslak kart; taslak hiçbir pazaryerine gönderilmez.', count: 4 }], activeRunId: null
}
const preview = { warning: 'Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur ve satıştan düşer.', toSend: 3140, zero: 1949, confirmText: 'Gönder: 3.140 teklif, 1.949 tanesi 0', connections: [summary] }
const overview = (run: unknown) => [{ connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağazam', automaticWritesOpen: true, schedule: { frequency: 'OFF', hour: 3, dayOfWeek: 1, lastStartedAt: null, version: 0 }, run }]

const state = vi.hoisted(() => ({ calls: [] as Array<{ path: string; key: string | null }>, run: null as unknown }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string, init?: RequestInit) => {
    state.calls.push({ path, key: new Headers(init?.headers).get('Idempotency-Key') })
    if (path.startsWith('/connections/full-stock-reconcile?')) return overview(state.run)
    if (path === '/connections/full-stock-reconcile/preview') return preview
    if (path === '/connections/full-stock-reconcile/runs') return { runs: [], skipped: [], replayed: false }
    if (path.endsWith('/resume')) return { ...(state.run as object), status: 'RUNNING' }
    if (path.endsWith('/end')) return { ...(state.run as object), status: 'CANCELLED' }
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer) }
})

import { FullStockReconcilePanel } from './FullStockReconcilePanel'

describe('full stock reconcile text', () => {
  it('says the schedule, the duration and the run figures', () => {
    expect(durationText(105)).toBe('1 saat 45 dakika')
    expect(durationText(15)).toBe('15 dakika')
    expect(scheduleText({ frequency: 'OFF', hour: 3, dayOfWeek: 1, lastStartedAt: null, version: 0 })).toBe('Kapalı: yalnız siz başlatınca çalışır.')
    expect(scheduleText({ frequency: 'WEEKLY', hour: 4, dayOfWeek: 1, lastStartedAt: null, version: 1 })).toBe('Her Pazartesi 04:00')
    expect(summaryFigures(summary).map(figure => figure.value)).toEqual(['3.140', '1.949', '1.191', '3.060', '1 saat 45 dakika'])
    expect(runFigures({ id: 'r', connectionId: 'c1', status: 'RUNNING', trigger: 'MANUAL', planned: 10, zero: 2, neverSent: 3, units: 10, processed: 5, sent: 5, applied: 4, rejected: 1, unknown: 0, skipped: 0, remainingMinutes: 15, pauseReason: null, createdAt: '', completedAt: null })[0].value).toBe('5 / 10')
  })
})

describe('FullStockReconcilePanel', () => {
  let container: HTMLDivElement
  let root: Root

  beforeEach(() => {
    state.calls.length = 0
    state.run = null
    container = document.createElement('div')
    document.body.appendChild(container)
  })

  afterEach(() => {
    act(() => root.unmount())
    container.remove()
    document.body.innerHTML = ''
  })

  async function render() {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(queryKeys.me(), { role: 'OWNER' })
    root = createRoot(container)
    await act(async () => { root.render(<QueryClientProvider client={client}><FullStockReconcilePanel connectionId="c1" /></QueryClientProvider>) })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
  }

  it('shows the server summary before anything is sent and starts once with one key', async () => {
    await render()
    expect(document.body.textContent).toContain('Kapalı: yalnız siz başlatınca çalışır.')
    const startButton = [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Tam Stok Uzlaştırmayı Başlat')!
    await act(async () => { startButton.click() })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    expect(state.calls.map(call => call.path)).not.toContain('/connections/full-stock-reconcile/runs')
    const text = document.body.textContent ?? ''
    expect(text).toContain(preview.warning)
    expect(text).toContain('Taslak kart; taslak hiçbir pazaryerine gönderilmez.')
    expect(text).toContain('Excel’e Aktar')
    const confirm = [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Gönder: 3.140 teklif, 1.949 tanesi 0')!
    await act(async () => { confirm.click() })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    const starts = state.calls.filter(call => call.path === '/connections/full-stock-reconcile/runs')
    expect(starts).toHaveLength(1)
    expect(starts[0].key).toMatch(/\S/)
  })

  it('shows a running run with its progress and Durdur, and no second start', async () => {
    state.run = { id: 'r1', connectionId: 'c1', status: 'RUNNING', trigger: 'MANUAL', planned: 3140, zero: 1949, neverSent: 3060, units: 3140, processed: 1000, sent: 1000, applied: 990, rejected: 4, unknown: 6, skipped: 0, remainingMinutes: 75, pauseReason: null, createdAt: '2026-11-30T12:00:00Z', completedAt: null }
    await render()
    expect(document.body.textContent).toContain('Elle başlatılan uzlaştırma sürüyor')
    expect(document.body.textContent).toContain('1.000 / 3.140')
    expect(document.querySelector('[role=progressbar]')!.getAttribute('aria-valuenow')).toBe('32')
    expect([...document.querySelectorAll<HTMLButtonElement>('button')].some(button => button.textContent === 'Durdur')).toBe(true)
    expect([...document.querySelectorAll<HTMLButtonElement>('button')].some(button => button.textContent === 'Çalışmayı Bitir')).toBe(false)
    expect([...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Tam Stok Uzlaştırmayı Başlat')!.disabled).toBe(true)
  })

  it('continues a paused run only after Devam Et shows what is left', async () => {
    state.run = { id: 'r1', connectionId: 'c1', status: 'PAUSED', trigger: 'MANUAL', planned: 3140, zero: 1949, neverSent: 3060, units: 3140, processed: 1000, sent: 1000, applied: 990, rejected: 4, unknown: 6, skipped: 0, remainingMinutes: 75, pauseReason: 'Otomatik fiyat-stok yazması kapalı.', createdAt: '2026-11-30T12:00:00Z', completedAt: null }
    await render()
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Devam Et')!.click() })
    expect(state.calls.some(call => call.path.endsWith('/resume'))).toBe(false)
    expect(document.body.textContent).toContain('Kalan 2.140 teklifin panel stoğu gönderilecek')
    const confirm = [...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent === 'Devam Et')!
    await act(async () => { confirm.click() })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    expect(state.calls.filter(call => call.path.endsWith('/resume'))).toHaveLength(1)
  })

  // Scan of 1 Dec 2026 (O-6): a paused run has no Durdur; Çalışmayı Bitir ends it after saying what stays unsent.
  it('ends a paused run only after Çalışmayı Bitir says what stays unsent, and offers no Durdur', async () => {
    state.run = { id: 'r1', connectionId: 'c1', status: 'PAUSED', trigger: 'MANUAL', planned: 3140, zero: 1949, neverSent: 3060, units: 3140, processed: 1000, sent: 1000, applied: 990, rejected: 4, unknown: 6, skipped: 0, remainingMinutes: 75, pauseReason: 'Sizin tarafınızdan durduruldu.', createdAt: '2026-11-30T12:00:00Z', completedAt: null }
    await render()
    expect([...document.querySelectorAll<HTMLButtonElement>('button')].some(button => button.textContent === 'Durdur')).toBe(false)
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Çalışmayı Bitir')!.click() })
    expect(state.calls.some(call => call.path.endsWith('/end'))).toBe(false)
    expect(document.body.textContent).toContain('1.000 teklif gönderildi; 2.140 teklif gönderilmeden kalır')
    const confirm = [...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent === 'Çalışmayı Bitir')!
    await act(async () => { confirm.click() })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    expect(state.calls.filter(call => call.path === '/connections/full-stock-reconcile/runs/r1/end')).toHaveLength(1)
  })
})
