// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryKeys } from '../../shared/api/query-keys'
import { statusExtras } from '../marketplace/integrations/PriceStockMonitorPanel'
import { attentionSummary } from '../dashboard/IntegrationStatusPanel'
import { connectionProblems, type ProblemCounts } from './problem-counts'
import { PROBLEM_KINDS, problemKindName, problemSpan, problemSubject } from './problems'
import ProblemsView, { ProblemsDialog } from './ProblemsView'
import { settleWhileBusy } from '../../test/render'

const hubPoll = vi.fn()
const hubApi = vi.fn()
vi.mock('../../shared/api', () => ({ hubPoll: (...args: unknown[]) => hubPoll(...args), hubApi: (...args: unknown[]) => hubApi(...args), backgroundPollHeaders: {} }))

;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
let container: HTMLDivElement
let root: Root
beforeEach(() => { hubPoll.mockReset(); hubApi.mockReset(); container = document.createElement('div'); document.body.appendChild(container) })
afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = '' })

async function mount(node: React.ReactNode, role: string, address = '/') {
  root = createRoot(container)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role })
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[address]}>{node}</MemoryRouter></QueryClientProvider>) })
  await settleWhileBusy(client, 5, 10)
}

const counts: ProblemCounts = { open: 3, seen: 1, history: 4, connections: [{ connectionId: 'hb', open: 3, seen: 1 }] }
const problem = (patch: Record<string, unknown>) => ({
  id: 'i1', connectionId: 'hb', platformCode: 'HEPSIBURADA', connectionName: 'Hepsiburada Mağaza', kind: 'JOB_FAILED', subject: 'PRICE_INVENTORY_SYNC',
  headline: 'İş tamamlanamadı; pazaryerinin ya da panelin yanıtı İşi Aç\'ta.', status: 'Open', firstSeenAt: '2026-12-01T12:00:00Z', lastSeenAt: '2026-12-02T12:00:00Z',
  occurrenceCount: 4, reopenedAt: null, resolvedAt: null, resolutionKind: null, acknowledgedAt: null, acknowledgedByName: null, lastJobId: 'job-1', errorCode: 'PRICE_INVENTORY_REJECTED',
  productId: null, productTitle: null, variantLabel: null, sku: null, linkHealth: null, canResolve: false, ...patch
})
const page = (items: unknown[]) => ({ items, page: 1, pageSize: 50, totalCount: items.length, counts })

describe('İşlem Takibi › Sorunlar', () => {
  it('lists every kind with its Turkish name, what it is, how often and since when, and the actions each kind allows', async () => {
    hubPoll.mockResolvedValue(page([
      problem({ nextStep: 'Varyant varyant nedenler İşi Aç\'ta.' }),
      problem({ id: 'i2', kind: 'JOB_PARTIAL', canResolve: true, errorCode: null }),
      problem({
        id: 'i3',
        kind: 'LISTING_MISSING',
        subject: 'v1',
        productId: 'p1',
        productTitle: 'Tepsi',
        variantLabel: 'Mavi',
        sku: 'TP-1',
        linkHealth: 'NOT_FOUND',
        lastJobId: null,
        errorCode: null,
        headline: 'Hepsiburada bu varyantın ilanını bulamıyor.'
      }),
      problem({ id: 'i5', kind: 'OFFER_UNSENDABLE', subject: 'v2', productId: 'p2', productTitle: 'Gömlek', lastJobId: null, errorCode: null, headline: 'Pazarama barkodu geçersiz.' }),
      problem({ id: 'i4', kind: 'SYNC_FAILING', subject: 'ORDERS_HOT', occurrenceCount: 5, lastJobId: null, errorCode: null, headline: 'Sipariş okuma art arda 5 kez başarısız oldu.' })
    ]))
    hubApi.mockResolvedValue({})
    await mount(<ProblemsView />, 'OWNER')
    const tabs = Array.from(document.body.querySelectorAll('.md-tabs button')).map(tab => tab.textContent)
    // The Açık tab is the one count (the same as the menu badge, the pill and the Sorun cells).
    expect(tabs).toEqual(['Açık3', 'Görülenler1', 'Geçmiş4'])
    const rows = Array.from(document.body.querySelectorAll<HTMLTableRowElement>('.md-tbl tbody tr'))
    expect(rows.map(row => row.cells[1].textContent)).toEqual(['Tamamlanamayan İş', 'İnceleme Bekleyen İş', 'Bulunamayan İlan', 'Gönderilemeyen Teklif', 'Okuma Hatası'])
    expect(rows[0].cells[0].textContent).toBe('Hepsiburada Mağaza')
    // What happened, then what to do, each on its own line; a row without a next step has the one line.
    expect(Array.from(rows[0].querySelectorAll('.pb-what > span')).map(line => line.textContent)).toEqual(['İş tamamlanamadı; pazaryerinin ya da panelin yanıtı İşi Aç\'ta.', 'Varyant varyant nedenler İşi Aç\'ta.'])
    expect(rows[1].querySelectorAll('.pb-what > span')).toHaveLength(1)
    expect(rows[0].cells[2].textContent).toMatch(/4 kez, 01\.12\.2026 tarihinden beri, (\d+ gündür açık, )?PRICE_INVENTORY_REJECTED/)
    const buttons = (row: HTMLTableRowElement) => Array.from(row.querySelectorAll('.md-act button, .md-act a')).map(item => item.textContent || item.getAttribute('aria-label'))
    expect(buttons(rows[0])).toEqual(['Görüldü Olarak İşaretle', 'İşi Aç'])
    expect(buttons(rows[1])).toEqual(['Görüldü Olarak İşaretle', 'Çözüldü İşaretle', 'İşi Aç'])
    expect(buttons(rows[2])).toEqual(['Görüldü Olarak İşaretle', 'Eşleştirmeyi Kaldır', 'Ürünü Aç'])
    expect(buttons(rows[3])).toEqual(['Görüldü Olarak İşaretle', 'Sorun Yok', 'Ürünü Aç'])
    expect(buttons(rows[4])).toEqual(['Görüldü Olarak İşaretle', 'Bağlantıya Git'])
    await act(async () => { Array.from(rows[3].querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === 'Sorun Yok')!.click() })
    expect(hubApi.mock.calls[0][0]).toBe('/price-stock-monitor/hb/invalid-offers/no-problem')
    expect(JSON.parse(hubApi.mock.calls[0][1].body)).toEqual({ variantIds: ['v2'] })
    // "Görüldü" goes to the problem record (its jobs are marked with it on the server).
    await act(async () => { rows[0].querySelector<HTMLButtonElement>('.jobs-ack-mark')!.click() })
    expect(hubApi.mock.calls[1][0]).toBe('/operational-issues/i1/acknowledge')
  })

  it('reads the open list again every minute, as the menu badge does', async () => {
    hubPoll.mockResolvedValue(page([]))
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      await mount(<ProblemsView />, 'OWNER')
      hubPoll.mockResolvedValue(page([problem({})]))
      await act(async () => { await vi.advanceTimersByTimeAsync(61_000) })
      expect(document.body.querySelectorAll('.md-tbl tbody tr')).toHaveLength(1)
    } finally { vi.useRealTimers() }
  })

  it('keeps Geri Al until the undo went through, and the error line speaks of the last action only', async () => {
    hubPoll.mockResolvedValue(page([problem({ id: 'i3', kind: 'LISTING_MISSING', subject: 'v1', productId: 'p1', linkHealth: 'NOT_FOUND', lastJobId: null })]))
    hubApi.mockResolvedValue({})
    await mount(<ProblemsView />, 'OWNER')
    // Every step waits for what it brings, never for a number of milliseconds: the question's text is downloaded on the first press
    // (import('./problem-confirms')), and on a busy machine that took longer than the 20 ms this test once slept.
    const press = async (label: string) => {
      const pressed = Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).filter(button => button.textContent === label).at(-1)!
      await act(async () => { pressed.click() })
    }
    // React draws what a step brought when act() ends, so each look is an act of its own.
    const comes = async (check: () => void) => {
      for (let tries = 0; tries < 400; tries++) {
        try { check(); return } catch { await act(async () => { await new Promise(resolve => setTimeout(resolve, 5)) }) }
      }
      check()
    }
    const undo = () => document.body.querySelector('.md-undo button')
    const error = () => document.body.querySelector('.md-error')?.textContent
    await press('Eşleştirmeyi Kaldır')
    await comes(() => expect(document.body.querySelector('.rv-confirm-dialog')).not.toBeNull())
    await press('Eşleştirmeyi Kaldır')
    await comes(() => expect(undo()).not.toBeNull())
    expect(hubApi.mock.calls[0][0]).toBe('/price-stock-monitor/hb/lost-links/unlink')
    hubApi.mockRejectedValueOnce(new Error('Bağlantı kurulamadı.'))
    await press('Geri Al')
    await comes(() => expect(error()).toBe('Bağlantı kurulamadı.'))
    expect(undo()).not.toBeNull()
    hubApi.mockRejectedValueOnce(new Error('Sunucu meşgul.'))
    await act(async () => { document.body.querySelector<HTMLButtonElement>('.jobs-ack-mark')!.click() })
    await comes(() => expect(error()).toBe('Sunucu meşgul.'))
    await press('Geri Al')
    await comes(() => expect(undo()).toBeNull())
    expect(error()).toBeUndefined()
  })

  it('says so when a question cannot be downloaded, and sends nothing', async () => {
    hubPoll.mockResolvedValue(page([problem({ kind: 'JOB_PARTIAL', canResolve: true }), problem({ id: 'i3', kind: 'LISTING_MISSING', subject: 'v1', productId: 'p1', linkHealth: 'NOT_FOUND', lastJobId: null })]))
    await mount(<ProblemsView />, 'OWNER')
    vi.doMock('./problem-confirms', () => { throw new TypeError('Failed to fetch dynamically imported module') })
    try {
      for (const label of ['Çözüldü İşaretle', 'Eşleştirmeyi Kaldır']) {
        const pressed = Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === label)!
        await act(async () => { pressed.click(); await new Promise(resolve => setTimeout(resolve, 20)) })
        await vi.waitFor(() => expect(document.body.querySelector('.md-error')?.textContent).toBe('Pencere yüklenemedi. Bağlantını kontrol edip yeniden dene.'))
        expect(document.body.querySelector('[role="dialog"], [role="alertdialog"]')).toBeNull()
      }
      expect(hubApi).not.toHaveBeenCalled()
    } finally {
      vi.doUnmock('./problem-confirms')
    }
  })

  it('hides every action button from a role the server refuses and keeps the links', async () => {
    hubPoll.mockResolvedValue(page([problem({ kind: 'JOB_PARTIAL', canResolve: true }), problem({ id: 'i3', kind: 'LISTING_MISSING', subject: 'v1', productId: 'p1', lastJobId: null })]))
    await mount(<ProblemsView />, 'OPERATIONS')
    expect(document.body.querySelector('.jobs-ack-mark')).toBeNull()
    const labels = Array.from(document.body.querySelectorAll('.md-act button, .md-act a')).map(item => item.textContent)
    expect(labels).toEqual(['İşi Aç', 'Ürünü Aç'])
  })

  // "Diğer" (review 3 Dec 2026): the older writers' records, asked for by kind, listed with no action and never counted.
  it('lists the older records under Diğer without actions', async () => {
    hubPoll.mockResolvedValue(page([problem({ id: 'o1', kind: 'OTHER', subject: null, lastJobId: null, errorCode: null, headline: 'Trendyol fiyatı reddetti; stok fiyatsız gidiyor.' })]))
    await mount(<ProblemsView />, 'OWNER')
    const row = document.body.querySelector<HTMLTableRowElement>('.md-tbl tbody tr')!
    expect(row.cells[1].textContent).toBe('Diğer')
    expect(row.querySelectorAll('.md-act button, .md-act a')).toHaveLength(0)
  })

  // Owner, 1 Jan 2027: a listing the panel has no product for is information. The bell's link opens the store's list; each row leads to the card its code is typed on.
  it('opens the unmatched listings of a store from the bell, as information', async () => {
    const listing = (patch: Record<string, unknown>) => problem({ kind: 'UNMATCHED_LISTING', platformCode: 'N11', subject: null, lastJobId: null, errorCode: null, productTitle: 'Saten Etek', modelCode: 'EST26', headline: 'Stok kodu EST26-S, barkod yok. Panelde aynı stok kodu, barkod veya model kodu yok.', ...patch })
    hubPoll.mockResolvedValue(page([listing({ id: 'u1' }), listing({ id: 'u2', productTitle: null, modelCode: null, headline: 'Pazar yeri ürününün varyantları panelde 2 ayrı ürüne düştü.' })]))
    await mount(<ProblemsView />, 'OWNER', '/jobs?sekme=sorunlar&tur=eslesmeyen&pazaryeri=N11')
    expect(hubPoll.mock.calls.map(call => String(call[0])).filter(path => path.includes('kind=UNMATCHED_LISTING') && path.includes('platform=N11'))).not.toEqual([])
    expect(container.textContent).toContain('Bunlar sorun sayılmaz.')
    const rows = Array.from(container.querySelectorAll<HTMLTableRowElement>('.md-tbl tbody tr'))
    expect(rows.map(row => [row.cells[1].textContent, row.querySelector('.pb-what b')?.textContent, row.querySelector('.pb-cell-state')?.textContent])).toEqual([
      ['Eşleşmeyen Ürün', 'Saten Etek', 'Eşleşmedi'], ['Eşleşmeyen Ürün', 'Ürün', 'Eşleşmedi']
    ])
    expect(rows.map(row => Array.from(row.querySelectorAll('.md-act a, .md-act button'), act => [act.textContent, act.getAttribute('href')]))).toEqual([[['Panelde Ara', '/products?q=EST26']], []])
  })

  // Owner, 24 Dec 2026 ("Tek Satırda Toplansın"): MZ048 Siyah's three sizes with one error were three rows.
  it('joins the sizes of one product with the same error in one row that opens, marked seen by one button', async () => {
    const size = (id: string, label: string, patch: Record<string, unknown> = {}) => problem({
      id, kind: 'OFFER_UNSENDABLE', subject: `v-${id}`, productId: 'p1', productTitle: 'MZ048', variantLabel: `Siyah / ${label}`, sku: `MZ048-${label}`, lastJobId: null, errorCode: null,
      headline: `'MZ048-${label}': Satış fiyatı liste fiyatından yüksek.`, ...patch
    })
    hubPoll.mockResolvedValue(page([size('a', '2XL'), size('b', 'L', { firstSeenAt: '2026-11-20T12:00:00Z' }), size('c', 'M', { headline: 'Barkod boş.' }), size('d', 'XL'), size('e', 'S', { connectionId: 'ty', connectionName: 'Trendyol Mağaza' })]))
    hubApi.mockResolvedValue({})
    await mount(<ProblemsView />, 'OWNER')
    const rows = () => Array.from(document.body.querySelectorAll<HTMLTableRowElement>('.md-tbl tbody tr'))
    const names = () => rows().map(row => row.querySelector('.pb-what b')?.textContent)
    // Another error and another store stay on their own.
    expect(names()).toEqual(['MZ048, Siyah, 3 beden', 'MZ048, Siyah / M, MZ048-M', 'MZ048, Siyah / S, MZ048-S'])
    expect(rows()[0].querySelector('.pb-what > span')?.textContent).toBe('Satış fiyatı liste fiyatından yüksek.')
    expect(rows()[0].querySelector('.pb-what small')?.textContent).toMatch(/L, XL, 2XL; 20\.11\.2026 tarihinden beri/)
    const toggle = () => rows()[0].querySelector<HTMLButtonElement>('button[aria-expanded]')!
    expect(toggle().textContent).toBe('Bedenleri Göster')
    act(() => toggle().click())
    expect(names().slice(1, 4)).toEqual(['MZ048, Siyah / L, MZ048-L', 'MZ048, Siyah / XL, MZ048-XL', 'MZ048, Siyah / 2XL, MZ048-2XL'])
    expect(rows()[1].textContent).toContain('Sorun Yok')
    act(() => toggle().click())
    expect(names()).toHaveLength(3)
    // One refused size does not hold the others; its reason is said.
    hubApi.mockRejectedValueOnce(new Error('Bu sorun zaten kapandı.'))
    await act(async () => { rows()[0].querySelector<HTMLButtonElement>('.jobs-ack-mark')!.click(); await new Promise(resolve => setTimeout(resolve, 30)) })
    expect(hubApi.mock.calls.map(call => call[0])).toEqual(['b', 'd', 'a'].map(id => `/operational-issues/${id}/acknowledge`))
    expect(document.body.querySelector('.md-error')?.textContent).toBe('3 bedenden 1 tanesi işaretlenemedi: Bu sorun zaten kapandı.')
  })

  // L52-R1: the model code is said where the title and the stock code do not have it, and the foot counts the rows the server pages by.
  it('names the model of a joined row and counts rows, not sizes, in the foot', async () => {
    const size = (id: string, label: string) => problem({ id, kind: 'LISTING_MISSING', subject: `v-${id}`, productId: 'p1', productTitle: 'Kadın Yazlık Bluz', modelCode: 'MZ048', variantLabel: `Siyah / ${label}`, sku: `869-${label}`, lastJobId: null, errorCode: null, headline: 'İlan bulunamadı.' })
    hubPoll.mockResolvedValue({ ...page([size('a', 'L'), size('b', 'M'), { ...size('c', 'S'), headline: 'Kod reddedildi.' }]), totalCount: 2 })
    await mount(<ProblemsView />, 'OWNER')
    expect(Array.from(document.body.querySelectorAll('.md-tbl .pb-what b'), name => name.textContent)).toEqual(['Kadın Yazlık Bluz, MZ048, Siyah, 2 beden', 'Kadın Yazlık Bluz, MZ048, Siyah / S, 869-S'])
    expect(document.body.querySelector('.md-foot')?.textContent).toContain('1–2 / 2 kayıt')
  })

  // L52-R1: a refused price or stock and an empty Web Color are "Diğer" records, one per size too.
  it('joins the sizes of one product under Diğer as well, without an action button', async () => {
    const size = (id: string, label: string) => problem({ id, kind: 'OTHER', subject: null, productId: 'p1', productTitle: 'MZ048', variantLabel: `Siyah / ${label}`, sku: `869${label}`, lastJobId: null, errorCode: null, headline: `869${label} reddedildi.` })
    hubPoll.mockResolvedValue(page([size('a', 'L'), size('b', 'M')]))
    await mount(<ProblemsView />, 'OWNER')
    const rows = document.body.querySelectorAll<HTMLTableRowElement>('.md-tbl tbody tr')
    expect(Array.from(rows, row => row.querySelector('.pb-what b')?.textContent)).toEqual(['MZ048, Siyah, 2 beden'])
    expect(rows[0].querySelector('.pb-what > span')?.textContent).toBe('… reddedildi.')
    expect(Array.from(rows[0].querySelectorAll('.md-act button'), button => button.textContent)).toEqual(['Bedenleri Göster'])
  })

  it('opens a connection\'s window on its own numbers and reads only that connection', async () => {
    hubPoll.mockResolvedValue(page([problem({})]))
    await mount(<ProblemsDialog connectionId="hb" displayName="Hepsiburada Mağaza" onClose={() => undefined} />, 'OWNER')
    expect(document.body.querySelector('.rr-m-head h2')?.textContent).toBe('Sorunlar: Hepsiburada Mağaza')
    expect(hubPoll.mock.calls.map(call => String(call[0])).filter(path => path.startsWith('/operational-issues?'))).toEqual([expect.stringContaining('connectionId=hb')])
    expect(Array.from(document.body.querySelectorAll('.md-tabs button')).map(tab => tab.textContent)).toEqual(['Açık3', 'Görülenler1', 'Geçmiş'])
    // No marketplace column in a connection's window.
    expect(document.body.querySelector('.md-tbl thead')?.textContent).toBe('TürSorunDurum')
  })
})

// Stage 4: the same count gives every counter the same number: the Sorun cell, Sorunlu Bağlantı, the pill / menu badge.
describe('one problem count', () => {
  it('gives the Sorun cell, Sorunlu Bağlantı and the badge the same numbers', () => {
    const data: ProblemCounts = { open: 6, seen: 2, history: 0, connections: [{ connectionId: 'hb', open: 5, seen: 1 }, { connectionId: 'ty', open: 0, seen: 1 }] }
    const row = {
      connectionId: 'hb',
      invalidOffers: 0,
      lastSuccessfulPushAt: null,
      queuedJobs: 0,
      waitingForOrderRead: 0,
      masterSwitchOn: false,
      priceWriteEnabled: false,
      stockWriteEnabled: false,
      automaticWritesOpen: false,
      orderSource: 'POLLING',
      orderReadIntervalSeconds: null,
      lastNotificationAt: null
    } as unknown as Parameters<typeof statusExtras>[
      0
    ]
    expect(statusExtras(row, connectionProblems(data, 'hb')).problem?.text).toBe('5')
    expect(statusExtras({ ...row, connectionId: 'ty' }, connectionProblems(data, 'ty')).problem?.text).toBe('1 görüldü')
    // The pill and Sorunlu Bağlantı (review 3 Dec 2026): unseen problems plus the stores the matrix marks without a problem
    // of their own, nothing counted twice; "Her şey yolunda" only when both are zero.
    const health = (
      id: string,
      attention: boolean,
      signals: { auth?: unknown; webhook?: 'bad' | 'ok' } = {}
    ) => (
      { row: { connectionId: id, displayName: id.toUpperCase() }, attention, auth: signals.auth ?? null, webhook: { tone: signals.webhook ?? 'ok' } }
    ) as unknown as Parameters<typeof attentionSummary>[
      0
    ][
      number
    ]
    expect(attentionSummary([health('hb', true), health('ty', false), health('n11', true)], data)).toEqual({ topics: 7, stores: 2, names: ['HB', 'N11'] })
    expect(attentionSummary([health('ty', false)], { open: 0, seen: 0, history: 0, connections: [] })).toEqual({ topics: 0, stores: 0, names: [] })
    expect(attentionSummary([health('ty', true)], { open: 0, seen: 0, history: 0, connections: [] })).toMatchObject({ topics: 1, stores: 1 })
    expect(attentionSummary([], undefined)).toBeNull()
    // A store whose problems were all seen: a late or failing flow is that seen problem (no topic); its webhook signal still is.
    const allSeen: ProblemCounts = { open: 0, seen: 2, history: 0, connections: [{ connectionId: 'ty', open: 0, seen: 2 }] }
    expect(attentionSummary([health('ty', true)], allSeen)).toMatchObject({ topics: 0, stores: 0 })
    expect(attentionSummary([health('ty', true, { webhook: 'bad' })], allSeen)).toMatchObject({ topics: 1, stores: 1 })
    expect(connectionProblems(undefined, 'hb')).toBeNull()
    expect(connectionProblems(data, 'other')).toEqual({ open: 0, seen: 0 })
  })

  it('names what a problem is about and since when', () => {
    expect(problemSubject({ kind: 'LISTING_MISSING', subject: 'v', productTitle: 'Tepsi', variantLabel: 'Mavi', sku: 'TP-1' })).toBe('Tepsi, Mavi, TP-1')
    expect(problemSubject({ kind: 'SYNC_FAILING', subject: 'RETURNS', productTitle: null, variantLabel: null, sku: null })).toBe('İade Çekimi')
    expect(problemSpan({ kind: 'SYNC_FAILING', occurrenceCount: 3, firstSeenAt: '2026-11-30T09:00:00Z', reopenedAt: '2026-12-02T09:00:00Z' })).toBe('art arda 3 kez, 02.12.2026 tarihinden beri')
    expect(problemSpan({ kind: 'LISTING_MISSING', occurrenceCount: 1, firstSeenAt: '2026-12-01T09:00:00Z', reopenedAt: null })).toBe('01.12.2026 tarihinden beri')
    // The invoice check's unreadable orders: one counted record per store, with a Turkish name (no raw code).
    expect(problemSubject({ kind: 'INVOICE_READ_FAILING', subject: 'ORDER_INVOICE_RECONCILIATION', productTitle: null, variantLabel: null, sku: null })).toBe('Sipariş Fatura Kontrolü')
    expect(problemKindName('INVOICE_READ_FAILING')).toBe('Okunamayan Fatura Durumu')
    expect(PROBLEM_KINDS).toContain('INVOICE_RESEND_FAILED')
    expect(problemKindName('INVOICE_RESEND_FAILED')).toBe('Yeniden Gönderilemeyen Fatura')
    expect(problemSubject({ kind: 'INVOICE_RESEND_FAILED', subject: '4012', productTitle: null, variantLabel: null, sku: null })).toBe('4012')
    expect(problemKindName('RECONCILE_OPEN_DIFF')).toBe('Gece Kontrolünde Kapanmayan Fark')
    expect(problemSubject({ kind: 'RECONCILE_OPEN_DIFF', subject: 'r1', productTitle: null, variantLabel: null, sku: null })).toBe('Stok ve Fiyat Kontrolü')
    expect(PROBLEM_KINDS).toContain('RECONCILE_OPEN_DIFF')
    expect(PROBLEM_KINDS).toContain('INVOICE_READ_FAILING')
    // A stock and price check that paused or stopped completing, one record per store, without a count.
    expect(PROBLEM_KINDS).toContain('RECONCILE_STALLED')
    expect(problemKindName('RECONCILE_STALLED')).toBe('Duran Stok ve Fiyat Kontrolü')
    // An order the stock could not give: one record per model, named by its code, without a count.
    expect(PROBLEM_KINDS).toContain('ORDER_LINE_UNMATCHED')
    expect(problemKindName('ORDER_LINE_UNMATCHED')).toBe('Eşleşmeyen Satış')
    expect(problemSubject({ kind: 'ORDER_LINE_UNMATCHED', subject: 'KRL44118', productTitle: null, variantLabel: null, sku: null })).toBe('KRL44118')
    expect(problemSpan({ kind: 'ORDER_LINE_UNMATCHED', occurrenceCount: 2, firstSeenAt: '2026-12-20T21:07:00Z', reopenedAt: null })).not.toContain('kez')
    expect(PROBLEM_KINDS).toContain('STOCK_SHORTFALL')
    expect(problemKindName('STOCK_SHORTFALL')).toBe('Stok')
    expect(problemSubject({ kind: 'STOCK_SHORTFALL', subject: 'MZ035', productTitle: null, variantLabel: null, sku: null })).toBe('MZ035')
    expect(problemSpan({ kind: 'STOCK_SHORTFALL', occurrenceCount: 2, firstSeenAt: '2026-12-20T21:07:00Z', reopenedAt: null })).toBe('21.12.2026 tarihinden beri')
    expect(PROBLEM_KINDS).toContain('RECONCILE_CAPPED')
    expect(problemKindName('RECONCILE_CAPPED')).toBe('Fark Sınırında Duran Kontrol')
    expect(problemSubject({ kind: 'RECONCILE_CAPPED', subject: 'STOCK_CHECK_HOURLY', productTitle: null, variantLabel: null, sku: null })).toBe('Stok ve Fiyat Kontrolü')
    expect(problemSpan({ kind: 'RECONCILE_CAPPED', occurrenceCount: 150, firstSeenAt: '2026-12-20T21:07:00Z', reopenedAt: null })).toBe('150 teklif, 21.12.2026 tarihinden beri')
    expect(problemSubject({ kind: 'RECONCILE_STALLED', subject: 'STOCK_CHECK_HOURLY', productTitle: null, variantLabel: null, sku: null })).toBe('Stok ve Fiyat Kontrolü')
    expect(problemSpan({ kind: 'RECONCILE_STALLED', occurrenceCount: 2, firstSeenAt: '2026-12-20T21:07:00Z', reopenedAt: null })).toBe('21.12.2026 tarihinden beri')
    // OPS-010: a stalled new-order read, one record per store, without a count.
    expect(PROBLEM_KINDS).toContain('READ_STALLED')
    expect(problemKindName('READ_STALLED')).toBe('Duran Sipariş Okuması')
    expect(problemSubject({ kind: 'READ_STALLED', subject: 'ORDERS_HOT', productTitle: null, variantLabel: null, sku: null })).toBe('Sipariş Çekimi')
    expect(problemSpan({ kind: 'READ_STALLED', occurrenceCount: 4, firstSeenAt: '2026-12-06T09:00:00Z', reopenedAt: null })).toBe('06.12.2026 tarihinden beri')
    // QA-005/QA-006: an open problem waiting three days or more says how long; a fresh or a closed one does not.
    const now = Date.parse('2026-12-07T10:00:00Z')
    expect(problemSpan({ kind: 'JOB_PARTIAL', occurrenceCount: 6, firstSeenAt: '2026-12-01T13:32:00Z', reopenedAt: null, status: 'Open' }, now)).toBe('6 kez, 01.12.2026 tarihinden beri, 5 gündür açık')
    expect(problemSpan({ kind: 'OTHER', occurrenceCount: 1, firstSeenAt: '2026-11-14T00:48:00Z', reopenedAt: null, status: 'Open' }, now)).toBe('14.11.2026 tarihinden beri, 23 gündür açık')
    expect(problemSpan({ kind: 'JOB_FAILED', occurrenceCount: 1, firstSeenAt: '2026-12-05T10:00:00Z', reopenedAt: null, status: 'Open' }, now)).toBe('1 kez, 05.12.2026 tarihinden beri')
    expect(problemSpan({ kind: 'JOB_FAILED', occurrenceCount: 1, firstSeenAt: '2026-11-05T10:00:00Z', reopenedAt: null, status: 'Resolved' }, now)).toBe('1 kez, 05.11.2026 tarihinden beri')
  })
})
