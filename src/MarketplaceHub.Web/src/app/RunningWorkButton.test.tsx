import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { queryKeys } from '../shared/api/query-keys'
import { RunningWorkButton } from './RunningWorkButton'
import { NotificationPanel } from './NotificationPanel'
import { startedSendsEvent } from '../shared/started-sends'
import { startedRunsEvent } from '../shared/background-runs'

// node:fs without @types/node, as bottom-nav.test.tsx does.
const nodeFs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
// The URL is built from a variable so the bundler does not turn it into an asset address.
const read = (path: string) => nodeFs.readFileSync(new URL(path, import.meta.url), 'utf8')
const buttonCss = read('./running-work-button.css')

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

// Owner, 18 Dec 2026: Çalışanlar is an icon of its own right of the bell, not a tab of the bell's panel.
let root: Root | undefined
let host: HTMLDivElement | undefined
afterEach(() => {
  if (root) act(() => root?.unmount())
  host?.remove()
  root = undefined
  host = undefined
})

const now = new Date().toISOString()
const run = { id: 'r1', kind: 'RETURN_BULK_APPROVE', title: 'Toplu İade Kabulü', status: 'RUNNING', total: 12, succeeded: 4, failed: 1, unknown: 0, running: 1, queued: 6, startedAt: now, platformCodes: ['TRENDYOL'], completedAt: null }

const send = { key: 'j1', platformCode: 'TRENDYOL', operation: 'UPDATE', state: 'AWAITING_RESULT', subject: 'MZ048', products: 1, productId: 'p1', startedAt: now }

function render(runs: unknown, onNavigate = vi.fn(), extra: (client: QueryClient) => void = () => undefined, sends: unknown = []) {
  // The runs and the sends are read from the cache (GET /notifications/background-runs, /notifications/running-sends), never fetched here.
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } })
  client.setQueryData(queryKeys.backgroundRuns(), runs)
  client.setQueryData(queryKeys.jobs('running-sends'), sends)
  extra(client)
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  act(() => root?.render(<QueryClientProvider client={client}><RunningWorkButton onNavigate={onNavigate} /></QueryClientProvider>))
  return host
}
const trigger = () => host!.querySelector<HTMLButtonElement>('button[aria-label="Çalışanlar"]')!

describe('the Çalışanlar button', () => {
  it('is still and has no count when nothing runs', () => {
    render([])
    expect(trigger().classList.contains('is-running')).toBe(false)
    expect(host!.querySelector('.rv-topbar-running-count')).toBeNull()
    expect(trigger().getAttribute('aria-expanded')).toBe('false')
    expect(trigger().title).toBe('Çalışan iş yok')
    expect(host!.querySelector('.rv-running-ring')).toBeNull()
  })

  it('shows the ring and counts the runs that are going on, not the ones that ended', () => {
    render([run, { ...run, id: 'r2', status: 'RUNNING' }, { ...run, id: 'r3', status: 'COMPLETED' }])
    expect(trigger().classList.contains('is-running')).toBe(true)
    expect(host!.querySelector('.rv-topbar-running-count')?.textContent).toBe('2')
    expect(trigger().title).toBe('Çalışanlar: 2 iş sürüyor')
    expect(host!.querySelector('.rv-running-ring circle.rv-running-ring-arc')).not.toBeNull()
    expect(trigger().querySelector('.ui-icon-tasks')).not.toBeNull()
  })

  it('counts none for a failed or odd answer', () => {
    render({ items: [], totalCount: 0 })
    expect(trigger().classList.contains('is-running')).toBe(false)
    expect(host!.querySelector('.rv-topbar-running-count')).toBeNull()
  })

  // Owner, 27 Dec 2026: an invoice being issued is listed like any other background work.
  const invoiceRun = { ...run, id: 'i1', kind: 'INVOICE_ISSUE', title: 'Fatura Kesiliyor', total: 1, succeeded: 0, failed: 0, unknown: 0, running: 1, queued: 0, platformCodes: ['HEPSIBURADA'], label: 'TEST-1', step: 'AWAITING_PROVIDER' }
  const cards = async () => {
    act(() => trigger().click())
    await vi.waitFor(() => { if (!document.querySelector('.rv-work-card')) throw new Error('not loaded yet') })
    return Array.from(document.querySelectorAll<HTMLElement>('.rv-work-card'))
  }

  it('shows one invoice with its order, marketplace and step, and leads to it', async () => {
    const onNavigate = vi.fn()
    render([invoiceRun, { ...invoiceRun, id: 'i2', step: 'ISSUING' }, { ...invoiceRun, id: 'i3', kind: 'INVOICE_DELIVERY', title: 'Fatura İletiliyor', step: 'DELIVERING' }, { ...invoiceRun, id: 'i4', step: null }], onNavigate)
    const shown = await cards()
    expect(shown.map(card => [card.querySelector('strong')?.textContent, card.querySelector('.rv-work-state')?.textContent])).toEqual([
      ['Fatura Kesiliyor', 'E-Faturam Onayı Bekleniyor'], ['Fatura Kesiliyor', 'Kesiliyor'], ['Fatura İletiliyor', 'Pazaryerine İletiliyor'], ['Fatura Kesiliyor', 'Tamamlanıyor']])
    expect(shown[0].querySelector('.rv-work-counts')?.textContent).toBe('#TEST-1, Hepsiburada')
    expect(shown[0].querySelector('progress')).toBeNull()
    act(() => shown[0].querySelector<HTMLButtonElement>('.rv-work-go')!.click())
    expect(onNavigate).toHaveBeenCalledWith('/invoices?tab=ALL&q=TEST-1')
  })

  it('counts a bulk of invoices and opens on them', async () => {
    const bulk = { ...invoiceRun, title: '4 Fatura Kesiliyor', total: 4, succeeded: 1, failed: 1, unknown: 1, label: null, step: null, platformCodes: ['HEPSIBURADA', 'N11'] }
    render([bulk], vi.fn(), client => client.setQueryData(queryKeys.backgroundRuns('detail', 'i1'), { run: bulk, items: [
      { id: 'a', subjectId: 's', label: 'TEST-1', platformCode: 'N11', status: 'FAILED', message: 'Fatura kesilmedi.', jobId: null, completedAt: now }] }))
    const [card] = await cards()
    expect(Array.from(card.querySelectorAll('.rv-work-counts')).map(line => line.textContent)).toEqual(['3 / 4 fatura sonuçlandı, 1 tamamlanamadı, 1 sonucu bilinmiyor', 'Hepsiburada, N11'])
    const more = card.querySelector<HTMLButtonElement>('.rv-work-more')!
    expect(more.textContent).toBe('Ayrıntı')
    act(() => more.click())
    expect(card.querySelector('.rv-work-items')?.textContent).toBe('#TEST-1TamamlanamadıFatura kesilmedi.')
  })

  it('reads the runs again when a screen says it started one', () => {
    let spy: ReturnType<typeof vi.spyOn> | undefined
    render([], vi.fn(), client => { spy = vi.spyOn(client, 'invalidateQueries') })
    act(() => { window.dispatchEvent(new Event(startedRunsEvent)) })
    expect(spy).toHaveBeenCalledWith({ queryKey: queryKeys.backgroundRuns(), exact: true })
  })

  it('opens a popover with the runs, closes on Escape and on a press outside', async () => {
    render([run])
    act(() => trigger().click())
    expect(trigger().getAttribute('aria-expanded')).toBe('true')
    const dialog = document.querySelector('[role="dialog"][aria-label="Çalışanlar"]')!
    expect(dialog.querySelector('.rv-running-title strong')?.textContent).toBe('Çalışanlar')
    const card = await vi.waitFor(() => { const found = dialog.querySelector('.rv-work-card'); if (!found) throw new Error('not loaded yet'); return found })
    expect(card.textContent).toContain('Toplu İade Kabulü')
    expect(card.textContent).toContain('Çalışıyor')
    expect(card.querySelector('.rv-work-counts')?.textContent).toBe('5 / 12 iade sonuçlandı, 1 hata')
    expect(card.textContent).not.toContain('·')
    act(() => { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) })
    expect(trigger().getAttribute('aria-expanded')).toBe('false')
    expect(document.querySelector('[role="dialog"][aria-label="Çalışanlar"]')).toBeNull()
    act(() => trigger().click())
    expect(document.querySelector('[role="dialog"][aria-label="Çalışanlar"]')).not.toBeNull()
    act(() => { document.body.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true })); document.body.dispatchEvent(new MouseEvent('mousedown', { bubbles: true })) })
    expect(document.querySelector('[role="dialog"][aria-label="Çalışanlar"]')).toBeNull()
  })

  it('says plainly that nothing runs', async () => {
    render([])
    act(() => trigger().click())
    await vi.waitFor(() => { if (!document.querySelector('.rv-work-empty')) throw new Error('not loaded yet') })
    expect(document.querySelector('.rv-work-empty')?.textContent).toContain('Çalışan İşlem Yok')
    expect(document.querySelector('.rv-work-empty')?.textContent).not.toContain('toplu')
  })

  // Owner, 20 Dec 2026: "sonuçlar bildirim kutusunda olsun, buradan kalksın": a run that ended is not listed, an open card
  // leaves as its run ends, and an ended run alone is the empty list.
  it('lists only the work going on now and drops a card as its run ends', async () => {
    let client: QueryClient | undefined
    render([run, { ...run, id: 'r3', title: 'Toplu İade Reddi', status: 'COMPLETED' }], vi.fn(), created => { client = created })
    act(() => trigger().click())
    const cards = await vi.waitFor(() => { const found = document.querySelectorAll('.rv-work-card'); if (!found.length) throw new Error('not loaded yet'); return Array.from(found) })
    expect(cards.map(card => card.querySelector('.rv-work-top strong')?.textContent)).toEqual(['Toplu İade Kabulü'])
    expect(document.querySelector('#rv-running-popover')?.textContent).not.toContain('Tamamlandı')
    await act(async () => { client!.setQueryData(queryKeys.backgroundRuns(), [{ ...run, status: 'COMPLETED' }]) })
    await vi.waitFor(() => { if (document.querySelector('.rv-work-card')) throw new Error('still listed') })
    expect(document.querySelector('.rv-work-empty')?.textContent).toContain('Çalışan İşlem Yok')
    expect(host!.querySelector('.rv-topbar-running-count')).toBeNull()
  })

  // Owner, 19 Dec 2026: MZ048's Trendyol update waited for Trendyol's result while the popover said nothing runs.
  it('counts and lists a marketplace send a person started, and opens its product', async () => {
    const onNavigate = vi.fn()
    render([], onNavigate, undefined, [send])
    expect(host!.querySelector('.rv-topbar-running-count')?.textContent).toBe('1')
    expect(trigger().title).toBe('Çalışanlar: 1 iş sürüyor')
    act(() => trigger().click())
    const card = await vi.waitFor(() => { const found = document.querySelector('.rv-work-card'); if (!found) throw new Error('not loaded yet'); return found })
    expect(card.querySelector('.rv-work-top strong')?.textContent).toBe('MZ048')
    expect(card.querySelector('.rv-work-state')?.textContent).toBe('Trendyol Sonucu Bekleniyor')
    expect(card.querySelector('.rv-work-counts')?.textContent).toBe('Trendyol, Ürün Bilgileri Güncelleniyor')
    expect(card.querySelector('time')?.textContent).toMatch(/^Başlama: \d{2}:\d{2}$/u)
    expect(card.textContent).not.toContain('·')
    expect(card.textContent).not.toContain('…')
    const go = card.querySelector<HTMLButtonElement>('.rv-work-go')!
    expect(go.textContent).toBe('Ürünü Aç')
    act(() => go.click())
    expect(onNavigate).toHaveBeenCalledWith('/products/p1')
    expect(trigger().getAttribute('aria-expanded')).toBe('false')
  })

  it('reads the sends again at once when a screen starts following a send', () => {
    let invalidate: ReturnType<typeof vi.spyOn> | undefined
    render([], vi.fn(), client => { invalidate = vi.spyOn(client, 'invalidateQueries').mockResolvedValue(undefined) })
    act(() => { window.dispatchEvent(new Event(startedSendsEvent)) })
    expect(invalidate).toHaveBeenCalledWith({ queryKey: queryKeys.jobs('running-sends'), exact: true })
  })

  it('names each operation and state in the panel\'s words, and a send of several products by their count', async () => {
    const onNavigate = vi.fn()
    render([run], onNavigate, undefined, [
      { ...send, key: 'j2', platformCode: 'HEPSIBURADA', operation: 'PICTURES', state: 'QUEUED' },
      { ...send, key: 'j3', operation: 'PUBLISH', state: 'AWAITING_APPROVAL' },
      { ...send, key: 'j4', platformCode: 'N11', operation: 'PRICE_STOCK', state: 'RETRYING' },
      { ...send, key: 'j5', platformCode: 'PTTAVM', operation: 'SALE_CLOSE', state: 'SENDING', subject: null, products: 3, productId: null }
    ])
    expect(host!.querySelector('.rv-topbar-running-count')?.textContent).toBe('5')
    act(() => trigger().click())
    const cards = await vi.waitFor(() => { const found = document.querySelectorAll('.rv-work-card'); if (found.length < 5) throw new Error('not loaded yet'); return Array.from(found) })
    // The background run first, then the sends.
    expect(cards[0].textContent).toContain('Toplu İade Kabulü')
    expect(cards.slice(1).map(card => [card.querySelector('.rv-work-top strong')?.textContent, card.querySelector('.rv-work-state')?.textContent, card.querySelector('.rv-work-counts')?.textContent])).toEqual([
      ['MZ048', 'Sırada', 'Hepsiburada, Görseller Gönderiliyor'],
      ['MZ048', 'Trendyol Onayı Bekleniyor', 'Trendyol, Ürün Yayınlanıyor'],
      ['MZ048', 'Yeniden Denenecek', 'N11, Stok ve Fiyat Gönderiliyor'],
      ['3 Ürün', 'Gönderiliyor', 'PttAVM, Satışa Kapatılıyor']
    ])
    const go = cards[4].querySelector<HTMLButtonElement>('.rv-work-go')!
    expect(go.textContent).toBe('İşlem Takibi')
    act(() => go.click())
    expect(onNavigate).toHaveBeenCalledWith('/jobs?durum=calisiyor')
  })

  it('opens a card on its returns with where each stands and why one could not be done', async () => {
    render([{ ...run, id: 'r2', total: 2, succeeded: 1, failed: 1, running: 0, queued: 0 }], vi.fn(), client => client.setQueryData(queryKeys.backgroundRuns('detail', 'r2'), { run, items: [
      { id: 'i1', subjectId: 's1', label: '#100', platformCode: 'TRENDYOL', status: 'SUCCEEDED', message: null, jobId: null, completedAt: now },
      { id: 'i2', subjectId: 's2', label: '#200', platformCode: 'TRENDYOL', status: 'FAILED', message: 'İade artık karar beklemiyor.', jobId: null, completedAt: now }
    ] }))
    act(() => trigger().click())
    const opener = await vi.waitFor(() => { const found = document.querySelector<HTMLButtonElement>('.rv-work-card .rv-work-more'); if (!found) throw new Error('not loaded yet'); return found })
    expect(opener.textContent).toBe('İadeler')
    act(() => opener.click())
    expect(Array.from(document.querySelectorAll('.rv-work-items > li')).map(row => row.textContent)).toEqual(['#100Tamamlandı', '#200Hataİade artık karar beklemiyor.'])
  })

  it('goes to İşlem Takibi from a card and closes', async () => {
    const onNavigate = vi.fn()
    render([run], onNavigate)
    act(() => trigger().click())
    const go = await vi.waitFor(() => { const found = document.querySelector<HTMLButtonElement>('.rv-work-card .rv-work-go'); if (!found) throw new Error('not loaded yet'); return found })
    act(() => go.click())
    expect(onNavigate).toHaveBeenCalledWith('/jobs?durum=calisiyor')
    expect(trigger().getAttribute('aria-expanded')).toBe('false')
  })
})

describe('the bell panel without Çalışanlar', () => {
  it('has three tabs only', () => {
    host = document.createElement('div')
    document.body.append(host)
    root = createRoot(host)
    act(() => root?.render(<NotificationPanel notifications={[]} onNavigate={vi.fn()} onCleared={() => undefined} />))
    expect(Array.from(host.querySelectorAll('.rv-notification-filters > button')).map(tab => tab.textContent)).toEqual(['Tümü0', 'Okunmamış0', 'Hatalar0'])
    expect(host.textContent).not.toContain('Çalışanlar')
  })
})

describe('the ring turns only where motion is allowed', () => {
  it('puts the turning and the count pop inside prefers-reduced-motion: no-preference and nowhere else', () => {
    const turns = [...buttonCss.matchAll(/animation:\s*rv-running-ring-turn/g)]
    const pops = [...buttonCss.matchAll(/animation:\s*rv-running-count-pop/g)]
    expect(turns).toHaveLength(1)
    expect(pops).toHaveLength(1)
    const media = buttonCss.indexOf('@media (prefers-reduced-motion: no-preference)')
    expect(media).toBeGreaterThan(-1)
    expect(turns[0]!.index!).toBeGreaterThan(media)
    expect(pops[0]!.index!).toBeGreaterThan(media)
    // Without motion the ring is a static partial arc (a dash shorter than the circle) and the count stays.
    expect(buttonCss).toMatch(/\.rv-running-ring-arc \{[^}]*stroke-dasharray: 28 66\.2/)
    expect(buttonCss).toMatch(/\.rv-topbar-running-count \{/)
  })
})
