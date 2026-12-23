import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, settleWhileBusy } from '../../test/render'
import { bootLayoutKey } from '../../shared/boot'

const hub = vi.hoisted(() => ({ calls: [] as string[], performance: null as null | Promise<void>, matrix: 'stores' as 'stores' | 'none' | 'fails', problems: 0 }))
vi.mock('../../shared/api', async importOriginal => {
  const respond = async (path: string) => {
    hub.calls.push(path)
    if (path.startsWith('/dashboard/performance')) {
      await hub.performance
      return { from: '2026-12-22', to: '2026-12-22', previousFrom: '2026-12-21', previousTo: '2026-12-21', current: [], previous: [], channels: [], partialDay: false, currentEnd: '2026-12-22T09:00:00Z' }
    }
    if (path === '/dashboard/integration-matrix' && hub.matrix === 'fails') throw new Error('matrix failed')
    if (path === '/dashboard/integration-matrix') return hub.matrix === 'none' ? [] : ['ty', 'hb'].map(id => ({ connectionId: id, platformCode: id === 'ty' ? 'TRENDYOL' : 'HEPSIBURADA', displayName: 'Mağaza ' + id, externalStoreId: '1', status: 'ACTIVE', cells: {}, issue: null }))
    if (path.endsWith('/nightly')) return []
    if (path.endsWith('/instant-notifications')) return { state: 'UNSUPPORTED', endpoint: null, registeredAt: null, lastReceivedAt: null, receivedLast24Hours: 0, message: null }
    if (path === '/operational-issues/counts') return { open: hub.problems, seen: 0, connections: hub.problems ? [{ connectionId: 'ty', open: hub.problems, seen: 0 }] : [] }
    throw new Error('not part of this test')
  }
  return { ...await importOriginal<typeof import('../../shared/api')>(), hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(async () => ({ items: [], totalCount: 0 })) }
})

import { ApiHealthView } from '../operations/ApiHealthView'
import { DashboardPage } from './DashboardPage'

const panelReads = () => hub.calls.filter(path => /integration-matrix|instant-notifications|nightly/.test(path)).sort()
const allPanelReads = ['/connections/full-stock-reconcile/nightly', '/connections/hb/instant-notifications', '/connections/ty/instant-notifications', '/dashboard/integration-matrix']
let observed: Array<{ element: Element; root?: Element | Document | null; margin?: string; notify: (near: boolean) => void }> = []

const open = async (page = <DashboardPage />) => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter>{page}</MemoryRouter></QueryClientProvider>)
  const settle = () => settleWhileBusy(client, 1, 20)
  const panel = () => Array.from(host.querySelectorAll<HTMLElement>('section.rr-panel')).find(section => section.querySelector('h2')?.textContent === 'Entegrasyon Durumu')!
  return { host, settle, panel }
}

beforeEach(() => {
  hub.calls = []; hub.performance = null; hub.matrix = 'stores'; hub.problems = 0; observed = []
  vi.stubGlobal('IntersectionObserver', class {
    constructor(private readonly callback: (entries: Array<{ isIntersecting: boolean }>) => void, private readonly options?: IntersectionObserverInit) {}
    observe(element: Element) { observed.push({ element, root: this.options?.root, margin: this.options?.rootMargin, notify: near => this.callback([{ isIntersecting: near }]) }) }
    unobserve() {}
    disconnect() {}
  })
})
afterEach(() => { cleanup(); vi.unstubAllGlobals(); localStorage.clear() })

describe('Entegrasyon Durumu on the overview', () => {
  it('reads its stores, webhooks and nightly check only when it comes near the screen', async () => {
    const { panel, settle } = await open()
    await settle()
    expect(panelReads()).toEqual([])
    // Not read is not "no store" and not "all is well".
    expect(panel().textContent).toContain('Bağlantılar yükleniyor…')
    expect(panel().querySelector('.rr-hpill')?.textContent).toBe('Kontrol ediliyor…')
    const watch = observed.find(item => item.element === panel())!
    expect(watch.margin).toBe('300px 0px')
    expect(watch.root).toBeNull()
    expect(panel().hasAttribute('data-waits-near')).toBe(true)
    act(() => watch.notify(false))
    await settle()
    expect(panelReads()).toEqual([])
    act(() => watch.notify(true))
    await settle()
    expect(panelReads()).toEqual(allPanelReads)
    expect(panel().hasAttribute('data-waits-near')).toBe(false)
    expect(panel().textContent).toContain('Mağaza ty')
    expect(panel().querySelector('.rr-hpill')?.textContent).toBe('Her şey yolunda')
  })

  const openNear = async () => {
    const { panel, settle } = await open()
    await settle()
    act(() => observed.find(item => item.element === panel())!.notify(true))
    await settle()
    return panel()
  }

  it('says the connections could not be read when the matrix fails, neither "no store" nor "all is well"', async () => {
    hub.matrix = 'fails'
    const panel = await openNear()
    expect(panel.querySelector('tbody')?.textContent).toBe('Pazar yeri bağlantıları okunamadı.')
    expect(panel.querySelector('.rr-hpill')?.textContent).toBe('Bağlantılar okunamadı')
  })

  it('still counts the open problems when only the matrix fails', async () => {
    hub.matrix = 'fails'; hub.problems = 2
    const panel = await openNear()
    expect(panel.querySelector('tbody')?.textContent).toBe('Pazar yeri bağlantıları okunamadı.')
    expect(panel.querySelector('.rr-hpill .rr-lbl-long')?.textContent).toBe('2 konu dikkatinizi bekliyor')
  })

  it('says there is no active connection only when the matrix was read and holds none', async () => {
    hub.matrix = 'none'
    const panel = await openNear()
    expect(panel.querySelector('tbody')?.textContent).toBe('Aktif pazar yeri bağlantısı bulunmuyor.')
  })

  it('looks ahead from the element that scrolls: the window\'s margin does not reach into a scrolling content area', async () => {
    const { panel, settle } = await open(<main style={{ overflowY: 'auto' }}><DashboardPage /></main>)
    await settle()
    expect((observed.find(item => item.element === panel())!.root as Element).tagName).toBe('MAIN')
  })

  it('is not looked at while the performance card above it still waits for its figures', async () => {
    let answer = () => {}
    hub.performance = new Promise(resolve => { answer = resolve })
    const { panel, settle } = await open()
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    expect(observed.some(item => item.element === panel())).toBe(false)
    answer()
    await settle()
    expect(observed.some(item => item.element === panel())).toBe(true)
  })

  it('holds the height it had on the last visit until its rows are read', async () => {
    localStorage.setItem(bootLayoutKey, JSON.stringify({ [location.pathname + location.search]: { width: window.innerWidth, pinned: true, blocks: [[0, 49], [10, 744], [10, 1475.5]] } }))
    const { panel, settle } = await open()
    await settle()
    expect(panel().style.minHeight).toBe('1475.5px')
    act(() => observed.find(item => item.element === panel())!.notify(true))
    await settle()
    expect(panel().style.minHeight).toBe('')
  })

  it('still reads at once on API Sağlık, whose Sorunlu Bağlantı card counts from the same answers', async () => {
    const { settle } = await open(<ApiHealthView onFeedback={() => {}} />)
    await settle()
    expect(panelReads()).toEqual(allPanelReads)
  })
})
