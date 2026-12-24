// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ToastStackContext } from '../../shared/components/toast-stack-context'
import { MarketplaceComparison } from './MarketplaceComparison'
import { until } from '../../test/render'

const hubPoll = vi.fn()
const hubApi = vi.fn()
const toastShow = vi.fn()
vi.mock('../../shared/api', () => ({ hubPoll: (...args: unknown[]) => hubPoll(...args), hubApi: (...args: unknown[]) => hubApi(...args) }))

;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
let container: HTMLDivElement
let root: Root
beforeEach(() => { hubPoll.mockReset(); hubApi.mockReset(); toastShow.mockReset(); container = document.createElement('div'); document.body.appendChild(container) })
afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = '' })

// A click only changes local state, which act() has flushed by the time it returns.
async function settle() { await act(async () => { await Promise.resolve() }) }

const counts = { different: 1, skipped: 0, unmatched: 0, missing: 0, unreadable: 0, same: 0, passiveOffer: 0, secondListing: 0, notApproved: 0 }
const row = (
  id: string,
  size: string
) => (
  { id, size, sku: id === '2' ? `869${id}` : `SKU-${id}`, externalCode: null, barcode: `869${id}`, outcome: 'DIFFERENT', direction: 'MARKETPLACE_HIGHER', panelValue: '1', marketplaceValue: '2', difference: 1, cells: [], note: null }
)
const colour = (key: string, name: string, ids: string[], title: string | null = 'Kadın Bluz') => ({ key, colour: name, title, counts, panelTotal: 1, marketplaceTotal: 2, rows: ids.map(id => row(id, `B${id}`)) })
const model = (key: string, colours: ReturnType<typeof colour>[]) => ({ key, modelCode: key, brand: null, counts, panelTotal: 1, marketplaceTotal: 2, hasDifference: true, colours })
const groups = { models: [model('MZ1', [colour('siyah', 'Siyah', ['1', '2']), colour('beyaz', 'Beyaz', ['3'])]), model('MZ2', [colour('mavi', 'Mavi', ['4'])])], unmatched: [], rowCount: 4, truncated: false }
const run = {
  id: 'run-1',
  connectionId: 'c1',
  connectionName: 'Mağaza',
  platformCode: 'HEPSIBURADA',
  status: 'COMPLETED',
  statusLabel: 'Tamamlandı',
  fields: ['STOCK'],
  createdAt: '2026-12-02T08:00:00Z',
  pagesRead: 1,
  listingsRead: 4,
  scope: 'ALL',
  scopeModelCount: 0,
  rowsPurged: false,
  previous: null,
  error: null,
  cancelRequested: false,
  same: 0,
  different: 4,
  skipped: 0,
  unmatched: 0,
  missing: 0,
  unreadable: 0,
  passiveOffer: 0,
  secondListing: 0,
  notApproved: 0
}

async function openResult(shownRun: object = run, shownGroups: object = groups) {
  hubPoll.mockImplementation(async (path: string) => path.includes('/groups') ? shownGroups : [shownRun])
  root = createRoot(container)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () => {
    root.render(<ToastStackContext.Provider value={
      { show: toastShow, dismiss: vi.fn(), dismissKey: vi.fn(), dismissWhere: vi.fn() }
    }>
      <QueryClientProvider client={client}><MemoryRouter><MarketplaceComparison /></MemoryRouter></QueryClientProvider>
    </ToastStackContext.Provider>)
  })
  await until(() => container.querySelector('.mpc-card-open'), 'the run card')
  await act(async () => { container.querySelector<HTMLButtonElement>('.mpc-card-open')!.click() })
  await until(() => container.querySelector('tbody.mpc-model, td.mpc-empty, .mpc-result-head'), 'the result view')
  await until(() => !container.textContent?.includes('yükleniyor'), 'the result reads')
}
const click = async (element: Element) => { await act(async () => { (element as HTMLElement).click() }); await settle() }
const sizes = () => Array.from(container.querySelectorAll('tr.mpc-row .mpc-variant strong')).map(cell => cell.textContent)
const colourToggles = () => Array.from(container.querySelectorAll<HTMLButtonElement>('tr.mpc-colour-head button.mpc-toggle'))

describe('Pazaryeri Karşılaştırması colour groups', () => {
  it('starts closed, lists the colours when a model opens and the sizes when a colour opens', async () => {
    await openResult()
    expect(container.querySelectorAll('tr.mpc-colour-head')).toHaveLength(0)
    await click(container.querySelector('tbody.mpc-model .mpc-toggle')!)
    // The two-colour model lists both colours closed; the one-colour model is still closed.
    expect(colourToggles().map(button => button.getAttribute('aria-expanded'))).toEqual(['false', 'false'])
    expect(sizes()).toEqual([])
    await click(colourToggles()[0])
    expect(colourToggles()[0].getAttribute('aria-expanded')).toBe('true')
    expect(sizes()).toEqual(['B1', 'B2'])
    await click(colourToggles()[0])
    expect(sizes()).toEqual([])
  })

  it('a model with one colour shows its sizes under the model without a colour level', async () => {
    await openResult()
    await click(container.querySelectorAll('tbody.mpc-model .mpc-toggle')[1])
    expect(container.querySelectorAll('tr.mpc-colour-head')).toHaveLength(0)
    expect(container.querySelector('tr.mpc-row.is-first')).not.toBeNull()
    expect(sizes()).toEqual(['B4'])
  })

  it('keeps a picked row picked and counted on its closed colour, and Tümünü Aç opens the colours too', async () => {
    await openResult()
    await click(container.querySelector('tbody.mpc-model .mpc-toggle')!)
    await click(colourToggles()[0])
    await click(container.querySelector('tr.mpc-row input[type=checkbox]')!)
    await click(colourToggles()[0])
    expect(container.querySelector('tr.mpc-colour-head .mpc-picked')?.textContent).toBe('1 seçili')
    expect(container.querySelector('.mpc-selected')?.textContent).toContain('1 satır seçildi')
    await click(container.querySelector('.mpc-open-all')!)
    expect(sizes()).toEqual(['B1', 'B2', 'B3', 'B4'])
    await click(container.querySelector('.mpc-open-all')!)
    expect(container.querySelectorAll('tr.mpc-colour-head')).toHaveLength(0)
  })

  it('names the product once in the model header, drops a stock code equal to the barcode, and puts the totals in the number columns', async () => {
    await openResult()
    // The row is the toggle: a click on a total cell opens the model too.
    await click(container.querySelector('tr.mpc-model-head .mpc-total-cell')!)
    expect(container.querySelector('tr.mpc-model-head .mpc-model-title')?.textContent).toBe('Kadın Bluz')
    expect(container.querySelector('tr.mpc-colour-head .mpc-colour-name')?.textContent).toBe('Siyah')
    const head = container.querySelector('tr.mpc-model-head')!
    expect(Array.from(head.querySelectorAll('td.mpc-total-cell')).map(cell => cell.textContent)).toEqual(['1', '2', '+1'])
    await click(colourToggles()[0])
    const variants = Array.from(container.querySelectorAll('tr.mpc-row .mpc-variant'))
    expect(variants[0].querySelector('small')?.textContent).toBe('SKU-1')
    expect(variants[1].querySelector('small')).toBeNull()
    expect(container.querySelector('thead th:nth-last-child(2)')?.textContent).toBe('Farklı Alanlar (Panel → Pazaryeri)')
  })

  // PRF-011: an hourly check's read keeps no "same" rows; the totals would miss them, so the cells stay empty, Aynı is
  // counted but cannot be listed, and a line says why.
  it('shows no stock totals and keeps Aynı off for a read that kept no same rows', async () => {
    await openResult({ ...run, same: 3900, sameRowsDropped: true })
    const head = container.querySelector('tr.mpc-model-head')!
    expect(Array.from(head.querySelectorAll('td.mpc-total-cell')).map(cell => cell.textContent)).toEqual(['', '', ''])
    expect(container.querySelector('.mpc-totals')).toBeNull()
    expect(container.textContent).toContain('Aynı çıkan satırlar saklanmaz; yalnız sayısı tutulur.')
    const same = Array.from(container.querySelectorAll<HTMLButtonElement>('.mpc-chip')).find(chip => chip.textContent?.startsWith('Aynı'))!
    expect([same.disabled, same.textContent]).toEqual([true, 'Aynı 3.900'])
    await click(container.querySelector('tbody.mpc-model .mpc-toggle')!)
    expect(colourToggles()).toHaveLength(2)
    expect(container.querySelector('.mpc-totals')).toBeNull()
    expect(Array.from(container.querySelectorAll('tr.mpc-colour-head td.mpc-total-cell')).every(cell => cell.textContent === '')).toBe(true)
  })

  it('spreads the empty state across every column, gutters included', async () => {
    await openResult(run, { models: [], unmatched: [], rowCount: 0, truncated: false })
    const columns = container.querySelectorAll('table.mpc-grouped colgroup col').length
    expect(container.querySelector<HTMLTableCellElement>('td.mpc-empty')?.colSpan).toBe(columns)
  })
})

describe('Pazaryeri Karşılaştırması Durdur', () => {
  it('locks Durdur at the first press, sends one stop, a new one after a failure, and says the stop was asked for', async () => {
    let answer: (value: unknown) => void = () => undefined
    let refuse: (reason: Error) => void = () => undefined
    hubApi.mockImplementation(() => new Promise((resolve, reject) => { answer = resolve; refuse = reject }))
    await openResult({ ...run, status: 'RUNNING', statusLabel: 'Sürüyor' })
    const stop = () => Array.from(container.querySelectorAll<HTMLButtonElement>('.mpc-result-head button')).find(button => /Durdur/.test(button.textContent ?? ''))!
    await act(async () => { stop().click(); stop().click() })
    expect(stop().disabled).toBe(true)
    expect(stop().textContent).toBe('Durduruluyor…')
    await act(async () => { stop().click() })
    expect(hubApi).toHaveBeenCalledTimes(1)
    const [path, init] = hubApi.mock.calls[0] as [string, RequestInit]
    expect(path).toBe('/marketplace-comparisons/run-1/cancel')
    // L104-4: the server answers 409 for good to a key whose outcome it does not know, so the next press takes another one.
    const firstKey = new Headers(init.headers).get('Idempotency-Key')
    await act(async () => { refuse(new Error('Sunucu yanıt vermedi.')) })
    await until(() => !stop().disabled, 'Durdur open again')
    await act(async () => { stop().click() })
    expect(hubApi).toHaveBeenCalledTimes(2)
    expect(new Headers((hubApi.mock.calls[1] as [string, RequestInit])[1].headers).get('Idempotency-Key')).not.toBe(firstKey)
    await act(async () => { answer({}) })
    await until(() => toastShow.mock.calls.length > 0, 'the stop toast')
    expect(toastShow).toHaveBeenCalledWith(expect.objectContaining({ title: 'Durdurma İstendi' }))
  })
})
