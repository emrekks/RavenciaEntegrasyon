import { testConnection } from '../../../test/connection'
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider, type Query } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// Each status request waits until the test answers it, so the first frames can be read before the data is in.
// A job's detail is answered from `jobs` at once; a POST is answered from `accepted`; every path asked is kept in `calls`.
const apiState = vi.hoisted(() => ({ pending: new Map<string, (value: unknown) => void>(), jobs: new Map<string, unknown>(), accepted: new Map<string, unknown>(), calls: [] as string[], readiness: null as unknown[] | null }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    apiState.calls.push(path)
    if (path === '/products/publication-readiness') return apiState.readiness ? { items: apiState.readiness } : (await import('../../../test/publication-readiness-answers')).everyCardReady(init)
    if (path.startsWith('/jobs/')) return Promise.resolve(apiState.jobs.get(path) ?? null)
    if (apiState.accepted.has(path)) return Promise.resolve(apiState.accepted.get(path))
    if (path.includes('/publication-status/') || path.startsWith('/mappings/categories/')) return new Promise(resolve => apiState.pending.set(path, resolve))
    return Promise.resolve(null)
  }
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond) }
})

import { PublishPlatformCard } from './ProductEditorPages'
import { queryKeys } from '../../../shared/api/query-keys'
import { noteWriteEnded } from '../../../shared/api/writes'
import { busyExcept, settleWhileBusy, until } from '../../../test/render'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let container: HTMLDivElement
let root: Root
let client: QueryClient

const card = { code: 'trendyol', name: 'Trendyol', initial: 'T', tone: 'trendyol', mode: 'PUBLISH' as const, connection: testConnection({ id: 'c1', platformCode: 'TRENDYOL', displayName: 'Mağaza', externalStoreId: '930112', status: 'ACTIVE' }) }

async function render(props: {
  onSelect?: () => void;
  variantLinks?: { linked: number; total: number; missing?: number; offSale?: number; offSaleStockZero?: number; offSaleReasons?: Record<string, number> };
  familyProductIds?: string[];
  settling?: boolean;
  selected?: boolean;
  onDeselect?: () => void;
  onBlockedChange?: (gaps: number) => void;
  productChecks?: Array<{ title: string; detail: string; ok: boolean }>;
  categoryId?: string;
  onFeedback?: (feedback: { title?: string; kind: string }) => void
} = {
  }) {
  await act(async () => {
    root.render(<QueryClientProvider client={client}><MemoryRouter>
      <PublishPlatformCard card={
        card
      }
        selected={
        props.selected ?? false
      }
        settling={
        props.settling
      }
        productId="p1"
        familyProductIds={
        props.familyProductIds
      }
        variantLinks={
        props.variantLinks
      }
        categoryId={
        props.categoryId ?? ''
      }
        productChecks={
        props.productChecks ?? []
      }
        selectedAttributes={
        []
      }
        onSelect={
        props.onSelect ?? vi.fn()
      }
        onDeselect={
        props.onDeselect ?? vi.fn()
      }
        onBlockedChange={
        props.onBlockedChange
      }
        onFeedback={
        props.onFeedback ?? vi.fn()
      } />
    </MemoryRouter></QueryClientProvider>)
  })
}

// The reads the fixture holds until the test answers them (a card's status, the mapping check that the readiness reads
// wait on) do not count as busy: the settle waits for everything else.
function held(query: Query) {
  const paths = [...apiState.pending.keys()]
  const [root, productId] = query.queryKey
  if (root === queryKeys.publicationStatus.root) return paths.some(path => path.startsWith(`/products/${String(productId)}/publication-status/`))
  return root === queryKeys.publicationAttributeReadiness.root && paths.some(path => path.startsWith('/mappings/categories/'))
}
// Two rounds first: the send's own answer is asked only after a card's status is in.
// A refresh (a mutation) is itself held when its POST hangs, and otherwise waits for the status read it starts.
const settle = () => settleWhileBusy(busyExcept(client, { queries: [{ predicate: held }], mutations: [{ predicate: () => apiState.pending.size > 0 }] }), 2)

async function answer(productId: string, status: Record<string, unknown>) {
  const pendingKey = () => [...apiState.pending.keys()].find(path => path.startsWith(`/products/${productId}/publication-status/`))
  await until(pendingKey, `a pending status request for ${productId}`)
  const key = pendingKey()!
  await act(async () => { apiState.pending.get(key)!(status); apiState.pending.delete(key) })
  await settle()
}

const article = () => container.querySelector('article.publish-platform-card')!
const subtitle = () => container.querySelector('.publish-platform-card-head small')?.textContent
const fact = () => container.querySelector('.publish-platform-fact-publication')!
const pill = () => fact().querySelector<HTMLButtonElement>('button.publish-steps-trigger')!
const steps = () => [...pill().querySelectorAll('.publish-step')].map(step => step.className.replace('publish-step is-', ''))
// Each corner badge as "<tone> <count> @<step index>".
const counts = () => [...pill().querySelectorAll('.publish-step')].flatMap((step, index) => [...step.querySelectorAll('.publish-step-badge')].map(badge => `${badge.className.match(/is-(red|yellow|green)/)![1]} ${badge.textContent} @${index}`))
// The red and yellow counts beside the steps, as "<tone> <words>".
const chips = () => [...pill().querySelectorAll('.publish-steps-chip')].map(chip => `${chip.className.match(/is-(red|yellow)/)![1]} ${chip.textContent}`)
const popover = () => fact().querySelector<HTMLElement>('.publish-issue-tooltip')!
const ok = [{ title: 'Temel Ürün Verileri', detail: 'Eksiksiz.', ok: true }]
const gap = [{ title: 'Temel Ürün Verileri', detail: 'Eksik alanlar: açıklama.', ok: false }]

beforeEach(() => {
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  apiState.pending.clear()
  apiState.jobs.clear()
  apiState.accepted.clear()
  apiState.calls.length = 0
  apiState.readiness = null
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

describe('PublishPlatformCard first frames', () => {
  it('does not show a status cached from an earlier open before this open has read it again', async () => {
    client.setQueryData(['publication-status', 'p1', 'c1'], { actualStatus: 'LIVE' })
    const onDeselect = vi.fn()
    await render({ onDeselect })
    expect(article().classList.contains('is-settling')).toBe(true)
    expect(container.textContent).not.toContain('Zaten yayında')
    expect(container.querySelector<HTMLButtonElement>('.publish-platform-card-head')!.disabled).toBe(true)
    expect(onDeselect).not.toHaveBeenCalled()
    await answer('p1', { actualStatus: 'UNKNOWN' })
    expect(article().classList.contains('is-settling')).toBe(false)
    expect(subtitle()).toBe('Yayın için seçilmedi')
  })

  it('waits for the colour family before saying the card is live', async () => {
    await render({ familyProductIds: ['p1', 'p2'] })
    await answer('p1', { actualStatus: 'LIVE' })
    // The sibling is still being read: not "Zaten yayında" (it may be only partly live).
    expect(article().classList.contains('is-settling')).toBe(true)
    expect(container.textContent).not.toContain('Zaten yayında')
    await answer('p2', { actualStatus: 'UNKNOWN' })
    expect(article().classList.contains('is-settling')).toBe(false)
    expect(container.textContent).toContain('1/2 renk yayında')
  })

  it('stays masked until the mapping check is in, then shows its state once', async () => {
    await render({ categoryId: 'c1' })
    await answer('p1', { actualStatus: 'UNKNOWN' })
    // The status is in but the mapping check is not: no provisional state ("Yayın için seçilmedi") to change later.
    expect(article().classList.contains('is-settling')).toBe(true)
    expect(subtitle()).toBe('Yayın durumu yükleniyor')
    const mappingKey = [...apiState.pending.keys()].find(path => path.startsWith('/mappings/categories/c1'))!
    await act(async () => { apiState.pending.get(mappingKey)!(null); apiState.pending.delete(mappingKey) })
    await settle()
    expect(article().classList.contains('is-settling')).toBe(false)
    expect(subtitle()).toBe('Zorunlu eksikler giderilmeden seçilemez')
    expect(steps()).toEqual(['fail', 'idle', 'idle', 'idle'])
    expect(pill().getAttribute('aria-label')).toBe('Trendyol: Zorunlu Eksik; 1 zorunlu eksik')
  })

  it('stays masked while the product itself is loading', async () => {
    await render({ settling: true })
    await answer('p1', { actualStatus: 'LIVE' })
    expect(article().classList.contains('is-settling')).toBe(true)
    expect(container.querySelector('.publish-platform-toggle.on')).toBeNull()
    await render({ settling: false })
    expect(subtitle()).toBe('Zaten yayında, yeniden seçilemez')
  })
})

describe('PublishPlatformCard required gaps', () => {
  it('turns a picked card off once its gap is known and tells the page how many gaps it has', async () => {
    const onDeselect = vi.fn()
    const onBlockedChange = vi.fn()
    await render({ selected: true, onDeselect, onBlockedChange, productChecks: [{ title: 'Temel Ürün Verileri', detail: 'Eksik alanlar: açıklama.', ok: false }] })
    // Still reading the status: nothing is said yet.
    expect(onDeselect).not.toHaveBeenCalled()
    expect(onBlockedChange).not.toHaveBeenCalledWith(1)
    await answer('p1', { actualStatus: 'UNKNOWN' })
    expect(onDeselect).toHaveBeenCalled()
    expect(onBlockedChange).toHaveBeenLastCalledWith(1)
  })

  it('reports no gap for a card that has none', async () => {
    const onBlockedChange = vi.fn()
    await render({ onBlockedChange, productChecks: [{ title: 'Temel Ürün Verileri', detail: 'Eksiksiz.', ok: true }] })
    await answer('p1', { actualStatus: 'UNKNOWN' })
    expect(onBlockedChange).toHaveBeenLastCalledWith(0)
  })
})

describe('PublishPlatformCard status steps', () => {
  it('reads a never sent, ready card as Hazırlık done and Gönderim next, with no count', async () => {
    await render({ productChecks: ok })
    await answer('p1', { actualStatus: 'UNKNOWN' })
    // The product checks settle a moment after the status on a loaded CI runner: wait for them instead of a fixed delay.
    await vi.waitFor(() => expect(steps()).toEqual(['done', 'next', 'idle', 'idle']))
    expect(counts()).toEqual([])
    expect(pill().querySelector('.publish-steps-label')?.textContent).toBe('Yayına Hazır')
    expect(pill().getAttribute('aria-label')).toBe('Trendyol: Yayına Hazır')
    expect([...pill().querySelectorAll('.publish-step')].map(step => step.getAttribute('title'))).toEqual(['Hazırlık, Tamam', 'Gönderim, Sırada', 'Onay, Bekliyor', 'Yayında, Bekliyor'])
    // The pill is the cell's one control: no refresh icon beside it, no job line under it.
    expect(fact().querySelectorAll('button')).toHaveLength(1 + popover().querySelectorAll('button').length)
    expect(fact().querySelector('small')).toBeNull()
    expect(popover().querySelector('.publish-issue-empty')?.textContent).toBe('Eksik kalmadı.')
  })

  it('reads a fully live card as four done steps', async () => {
    await render({ familyProductIds: ['p1', 'p2'] })
    await answer('p1', { actualStatus: 'LIVE', profileId: 'pr1' })
    await answer('p2', { actualStatus: 'LIVE' })
    expect(subtitle()).toBe('Zaten yayında, yeniden seçilemez')
    expect(steps()).toEqual(['done', 'done', 'done', 'done'])
    expect(counts()).toEqual([])
    expect(popover().querySelector('.publish-issue-empty')).toBeNull()
  })

  it('shows the live share of a partly live card whose rest is ready, and says so in the popover', async () => {
    await render({ familyProductIds: ['p1', 'p2'], productChecks: ok })
    await answer('p1', { actualStatus: 'LIVE' })
    await answer('p2', { actualStatus: 'UNKNOWN' })
    expect(steps()).toEqual(['done', 'next', 'idle', 'half'])
    expect(counts()).toEqual(['green 1 @3'])
    expect(pill().querySelector<HTMLElement>('.publish-steps')?.style.getPropertyValue('--publish-step-share')).toBe('50')
    expect(pill().getAttribute('aria-label')).toBe('Trendyol: Kısmen Yayında, 1/2 renk yayında')
    expect(popover().querySelector('.publish-issue-lead')?.textContent).toBe('1/2 renk yayındaKalan 1 renk yayına hazır')
  })

  it('shows the gap count of a partly live card whose rest is blocked, and a press pins the gap chips', async () => {
    await render({ familyProductIds: ['p1', 'p2'], productChecks: gap })
    await answer('p1', { actualStatus: 'LIVE' })
    await answer('p2', { actualStatus: 'UNKNOWN' })
    expect(steps()).toEqual(['fail', 'idle', 'idle', 'half'])
    expect(counts()).toEqual(['green 1 @3'])
    expect(chips()).toEqual(['red 1 Eksik'])
    expect(pill().getAttribute('aria-label')).toBe('Trendyol: Kısmen Yayında, 1/2 renk yayında; 1 zorunlu eksik')
    await act(async () => { pill().click() })
    expect(pill().getAttribute('aria-expanded')).toBe('true')
    expect(popover().classList.contains('is-open')).toBe(true)
    expect(popover().querySelector('.publish-issue-lead')?.textContent).toContain('Kalan 1 renkte 1 eksik')
    expect(popover().querySelector('.publish-issue-required .publish-issue-chip')?.textContent).toBe('Temel Ürün Verileri')
  })

  it('reads a card with nothing live and a required gap as Hazırlık failed', async () => {
    await render({ familyProductIds: ['p1', 'p2'], productChecks: gap })
    await answer('p1', { actualStatus: 'UNKNOWN' })
    // This card is not out there: the sibling's status would change nothing, so it is not read.
    expect(apiState.calls.some(path => path.startsWith('/products/p2/'))).toBe(false)
    expect(steps()).toEqual(['fail', 'idle', 'idle', 'idle'])
    expect(counts()).toEqual([])
    expect(chips()).toEqual(['red 1 Eksik'])
    // The count is on the icon, not a chip beside the steps.
    expect(pill().querySelector('.publish-steps-counts')).toBeNull()
  })

  it('puts the refresh icon in the header beside the toggle and İş Ayrıntısı in the popover of a card awaiting approval', async () => {
    const onSelect = vi.fn()
    await render({ productChecks: ok, onSelect })
    await answer('p1', { actualStatus: 'APPROVAL_PENDING', profileId: 'pr1', lastJobId: 'j1', lastJobStatus: 'SUCCEEDED' })
    expect(steps()).toEqual(['done', 'done', 'now', 'idle'])
    expect([...popover().querySelectorAll('.publish-issue-actions > button')].map(action => action.textContent)).toEqual(['İş Ayrıntısı'])
    const head = container.querySelector<HTMLButtonElement>('button.publish-platform-card-head')!
    const refresh = container.querySelector<HTMLButtonElement>('.publish-platform-card-top > button.publish-platform-card-refresh')!
    // A sibling of the selection button, never inside it.
    expect(head.contains(refresh)).toBe(false)
    expect(head.querySelector('button')).toBeNull()
    expect(refresh.getAttribute('aria-label')).toBe('Trendyol yayın durumunu yenile')
    expect(refresh.title).toBe('Platformdaki mevcut durumu yeniden sorgula')
    await act(async () => { refresh.click() })
    await settle()
    expect(apiState.calls).toContain('/products/p1/publication-status/c1/refresh')
    expect(onSelect).not.toHaveBeenCalled()
  })

  it('says when the refresh it started has ended, not only when it failed', async () => {
    const onFeedback = vi.fn()
    apiState.accepted.set('/products/p1/publication-status/c1/refresh', { jobId: 'r1' })
    apiState.jobs.set('/jobs/r1', { job: { id: 'r1', jobType: 'PRODUCT_APPROVAL_RECONCILE', status: 'SUCCEEDED', progressCurrent: 0, progressTotal: null, progressPercent: null, progressLabel: null, lastErrorCode: null, lastErrorSummary: null } })
    await render({ productChecks: ok, onFeedback })
    await answer('p1', { actualStatus: 'APPROVAL_PENDING', profileId: 'pr1', lastJobId: 'j1', lastJobStatus: 'SUCCEEDED' })
    const refresh = container.querySelector<HTMLButtonElement>('button.publish-platform-card-refresh')!
    await act(async () => { refresh.click() })
    await settle()
    // The start and the end each read the card's status again before they speak.
    for (let round = 0; round < 4 && [...apiState.pending.keys()].some(path => path.startsWith('/products/p1/publication-status/')); round++)
      await answer('p1', { actualStatus: 'APPROVAL_PENDING', profileId: 'pr1', lastJobId: 'j1', lastJobStatus: 'SUCCEEDED' })
    expect(onFeedback.mock.calls.map(([feedback]) => `${feedback.kind} ${feedback.title}`)).toEqual(['info Durum Sorgulanıyor', 'success Sorgu Tamamlandı'])
  })

  it('follows every colour card of a refresh started here, each read once, without masking the card', async () => {
    apiState.accepted.set('/products/p1/publication-status/c1/refresh', { jobId: 'r1' })
    apiState.jobs.set('/jobs/r1', { job: { id: 'r1', jobType: 'PRODUCT_APPROVAL_RECONCILE', status: 'RUNNING', progressCurrent: 0, progressTotal: null, progressPercent: null, progressLabel: null, lastErrorCode: null, lastErrorSummary: null } })
    await render({ productChecks: ok, familyProductIds: ['p1', 'p2'] })
    const waiting = { actualStatus: 'APPROVAL_PENDING', profileId: 'pr1', lastJobId: 'j1', lastJobStatus: 'SUCCEEDED' }
    await answer('p1', waiting)
    await act(async () => { container.querySelector<HTMLButtonElement>('button.publish-platform-card-refresh')!.click() })
    await until(() => apiState.pending.has('/products/p2/publication-status/c1'), 'the sibling read of the refresh')
    expect(article().classList.contains('is-settling')).toBe(false)
    await answer('p1', waiting)
    await answer('p2', { ...waiting, lastJobStatus: 'SUCCEEDED' })
    expect(apiState.calls.filter(path => path === '/products/p2/publication-status/c1')).toHaveLength(1)
  })

  it('marks the step a failed job stopped at and moves its reason into the popover', async () => {
    apiState.jobs.set(
      '/jobs/j1',
      { job: { id: 'j1', jobType: 'PRODUCT_CREATE', status: 'DEAD', progressCurrent: 0, progressTotal: null, progressPercent: null, progressLabel: null, lastErrorCode: 'X', lastErrorSummary: 'Web Color değeri eşlenmemiş.' } }
    )
    await render({ productChecks: ok })
    await answer('p1', { actualStatus: 'UNKNOWN', lastJobId: 'j1', lastJobStatus: 'DEAD' })
    // The failed job's detail is read after the status.
    await until(() => apiState.calls.includes('/jobs/j1'), 'the failed job read')
    await settle()
    expect(steps()).toEqual(['done', 'fail', 'idle', 'idle'])
    expect(popover().querySelector('.publish-issue-lead span.is-danger')?.textContent).toContain('Web Color değeri eşlenmemiş.')
    expect(fact().querySelector('small')).toBeNull()
  })

  it('reads a refused card as Onay failed', async () => {
    await render({ productChecks: ok })
    await answer('p1', { actualStatus: 'CREATE_REJECTED', profileId: 'pr1' })
    expect(steps()).toEqual(['done', 'done', 'fail', 'idle'])
  })

  it('reads a card the marketplace no longer knows as Yayında failed, with the count of the vanished variants', async () => {
    await render({ productChecks: ok, variantLinks: { linked: 0, total: 2, missing: 2 } })
    await answer('p1', { actualStatus: 'LIVE', profileId: 'pr1' })
    expect(steps()).toEqual(['done', 'done', 'done', 'fail'])
    expect(counts()).toEqual([])
    expect(chips()).toEqual(['red 2 Bulunamadı'])
  })

  // SG5001 on Hepsiburada, 22 Dec 2026: the frame was yellow and the card did not say why.
  it('says in its head that a published card is yellow for its closed variants', async () => {
    await render({ productChecks: ok, variantLinks: { linked: 3, total: 3, missing: 0, offSale: 1, offSaleReasons: { BY_SELLER: 1 } } })
    await answer('p1', { actualStatus: 'LIVE', profileId: 'pr1' })
    expect(subtitle()).toBe('Zaten yayında, 1/3 varyant satışa kapalı')
  })

  it('keeps the plain line on a published card with nothing closed but stock', async () => {
    await render({ productChecks: ok, variantLinks: { linked: 3, total: 3, missing: 0, offSale: 1, offSaleStockZero: 1 } })
    await answer('p1', { actualStatus: 'LIVE', profileId: 'pr1' })
    expect(subtitle()).toBe('Zaten yayında, yeniden seçilemez')
  })
})

// Owner, 22 Dec 2026: Pazarama could be chosen and then refused the send for its brand. The card asks what the send itself would answer.
describe('PublishPlatformCard and the send\'s own answer', () => {
  const brand = { code: 'BRAND_MAPPING_REQUIRED', severity: 'BLOCK', scope: 'MAPPING', field: 'brandMapping', title: 'Marka Eşlemesi', message: "Pazarama markası eşlenmemiş: 'Ravencia' markasını yayın kartındaki Marka Eşle penceresinde ya da Eşleştirmeler › Marka Eşleme'de eşleyin.", fix: 'BRAND_MAPPING', brandId: 'b1', categoryId: null, externalAttributeId: null }
  const barcode = { ...brand, code: 'BARCODE_DUPLICATE', scope: 'VARIANT', field: 'barcode', title: 'Barkod', message: 'Barkod başka bir üründe kullanılıyor.', fix: 'PRODUCT_FIELD' }
  const item = (productId: string, gaps: unknown[]) => ({ productId, connectionId: 'c1', state: gaps.length ? 'BLOCKED' : 'READY', gaps })
  const head = () => container.querySelector<HTMLButtonElement>('.publish-platform-card-head')!
  const chipOf = (title: string) => [...popover().querySelectorAll<HTMLElement>('.publish-issue-chip')].find(chip => chip.textContent === title)!

  it('cannot be chosen while the send would refuse the brand, says why and takes a picked card off', async () => {
    apiState.readiness = [item('p1', [brand, barcode])]
    const onDeselect = vi.fn()
    const onBlockedChange = vi.fn()
    await render({ productChecks: ok, selected: true, onDeselect, onBlockedChange })
    await answer('p1', { actualStatus: 'UNKNOWN' })
    expect(onDeselect).toHaveBeenCalled()
    expect(onBlockedChange).toHaveBeenLastCalledWith(2)
    // Every reason, each with the send's own sentence.
    expect(chipOf('Marka Eşlemesi').getAttribute('aria-label')).toContain(brand.message)
    expect(chipOf('Barkod').getAttribute('aria-label')).toContain(barcode.message)
    expect(chipOf('Barkod').getAttribute('href')).toBe('/products/p1?alan=barcode')
    // What a screen reader hears: the sentences keep their own full stop, never two.
    const spoken = container.querySelector('.sr-only[id$="-required"]')!.textContent!
    expect(spoken).toContain(`${brand.message} Barkod: `)
    expect(spoken).not.toContain('..')
  })

  it('opens the brand mapping over the window, never a page', async () => {
    apiState.readiness = [item('p1', [brand])]
    await render({ productChecks: ok })
    await answer('p1', { actualStatus: 'UNKNOWN' })
    expect(head().disabled).toBe(true)
    expect(subtitle()).toBe('Zorunlu eksikler giderilmeden seçilemez')
    const chip = chipOf('Marka Eşlemesi')
    expect(chip.tagName).toBe('BUTTON')
    act(() => chip.click())
    expect(document.querySelector('.brand-mapping-dialog')?.textContent).toContain('Marka Eşle')
    act(() => document.querySelector<HTMLButtonElement>('.brand-mapping-dialog button[aria-label^="Kapat"], .brand-mapping-dialog .rr-btn')!.click())
    expect(document.querySelector('.brand-mapping-dialog')).toBeNull()
  })

  it('can be chosen once nothing is refused', async () => {
    apiState.readiness = [item('p1', [])]
    await render({ productChecks: ok })
    await answer('p1', { actualStatus: 'UNKNOWN' })
    expect(head().disabled).toBe(false)
  })

  it('cannot be chosen while a colour has no answer: Durum Okunamadı, with a retry', async () => {
    apiState.readiness = [item('p1', [])]
    await render({ productChecks: ok, familyProductIds: ['p1', 'p2'] })
    await answer('p1', { actualStatus: 'UNKNOWN' })
    expect(head().disabled).toBe(true)
    apiState.readiness = [item('p1', []), item('p2', [])]
    await act(async () => { chipOf('Durum Okunamadı').click() })
    await settleWhileBusy(client, 4)
    expect(head().disabled).toBe(false)
  })

  it('is asked again after any save of the panel, whichever window made it', async () => {
    apiState.readiness = [item('p1', [barcode])]
    await render({ productChecks: ok })
    await answer('p1', { actualStatus: 'UNKNOWN' })
    expect(head().disabled).toBe(true)
    apiState.readiness = [item('p1', [])]
    act(() => { noteWriteEnded(); noteWriteEnded() })
    await until(() => !head().disabled, 'the card to be asked again')
    expect(apiState.calls.filter(path => path === '/products/publication-readiness')).toHaveLength(2)
  })

  it('stays choosable when only some colours are refused and says how many stay back', async () => {
    apiState.readiness = [item('p1', []), item('p2', [barcode])]
    await render({ productChecks: ok, familyProductIds: ['p1', 'p2'] })
    await answer('p1', { actualStatus: 'UNKNOWN' })
    expect(head().disabled).toBe(false)
    expect(chipOf('Barkod').getAttribute('aria-label')).toContain('1 renk kartı gönderilmez')
  })
})
