import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { BulkHandlers } from './bulk-actions'
import type { BulkTarget, FilterBulkFilters, FilterBulkOptions } from './bulk-selection'

// The list head's Toplu İşlemler (owner, 19 Dec 2026): the selection bar's panel over every product of the filter, read from the
// server when it is pressed; its panel loads on the first press (FilterBulkPanel.tsx) and sets the page's filter from its top line.
const card = (index: number) => {
  const id = `p${index}`
  const modelCode = `RYP${String(index).padStart(3, '0')}`
  return {
    id, title: `Ürün ${index}`, description: '', brandId: 'b1', categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-11-01T00:00:00Z', version: 3,
    variants: [{ id: `${id}-v1`, sku: `${modelCode}-S`, modelCode, optionSignature: 'Beden:S', status: 'ACTIVE', version: 1, onHand: 4, available: 4, salePrice: 450, listPrice: 500, currency: 'TRY', options: { Beden: 'S' }, productId: id }],
    primaryImageUrl: null, totalStock: 4, startingPrice: 450, currency: 'TRY', modelCode, activePlatforms: [], platformStatuses: [], categoryPath: 'Giyim', hasCustomMediaOrder: false
  }
}
const answer = vi.hoisted(() => ({ items: [] as unknown[], fail: false, hold: null as Promise<void> | null }))
const loadAll = vi.hoisted(() => vi.fn<(path: string) => Promise<{ items: unknown[]; nextCursor: null; hasMore: false }>>())
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  loadAll.mockImplementation(async () => { if (answer.hold) await answer.hold; if (answer.fail) throw new Error('Sunucuya ulaşılamadı.'); return { items: answer.items, nextCursor: null, hasMore: false } })
  // The Etiket field's list of tags.
  const hubApi = vi.fn(async (path: string) => { if (path === '/catalog/product-tags') return { items: [], untaggedModelCount: 0 }; throw new Error(`Test API fixture does not handle ${path}`) })
  return { ...original, hubApi, loadAllPages: loadAll }
})

import { ProductFilterBulk } from './ProductSelectionBar'

let container: HTMLDivElement
let root: Root
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  answer.items = Array.from({ length: 60 }, (_, index) => card(index + 1))
  answer.fail = false
  answer.hold = null
  loadAll.mockClear()
  container = document.createElement('div')
  container.className = 'rr-panel-h'
  document.body.append(container)
  root = createRoot(container)
})
afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

const handlers = (): BulkHandlers => ({
  publish: vi.fn(), update: vi.fn(), resendStock: vi.fn(), compare: vi.fn(), editPrice: vi.fn(), editStock: vi.fn(), assignField: vi.fn(),
  activate: vi.fn(), archive: vi.fn(), remove: vi.fn(), updateSale: vi.fn()
})
const filters = (): FilterBulkFilters => ({ status: '', setStatus: vi.fn(), stock: '', setStock: vi.fn(), tags: '', setTags: vi.fn(), platform: '', setPlatform: vi.fn(), search: '', setSearch: vi.fn(), platforms: [] })
function options(overrides: Partial<FilterBulkOptions> = {}) {
  const opened: Array<{ target: BulkTarget; open: BulkHandlers }> = []
  const panel: FilterBulkOptions = { elevatedDenied: false, connections: [], notify: vi.fn(), open: target => { const open = handlers(); opened.push({ target, open }); return open }, filters: filters(), ...overrides }
  return { panel, opened }
}
const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
type Head = { count?: number; active?: boolean; phone?: boolean; filterKey?: string; panel: FilterBulkOptions; onOpen?: (open: boolean) => void }
const draw = ({ count = 60, active = true, phone, filterKey = 'tags=t1', panel, onOpen }: Head) =>
  act(() => root.render(<QueryClientProvider client={client}><ProductFilterBulk count={count} active={active} phone={phone} filterKey={filterKey} panel={panel} onOpen={onOpen} /></QueryClientProvider>))
const button = () => container.querySelector<HTMLButtonElement>('.pbulk-open')!
const items = () => Array.from(container.querySelectorAll<HTMLButtonElement>('.pbulk-mega [role="menuitem"]'))
const item = (action: string) => items().find(entry => entry.dataset.action === action)!
const foot = () => container.querySelector('.pbulk-foot [role="status"]')?.textContent
async function until(test: () => boolean, timeoutMs = 3000) {
  const started = Date.now()
  while (!test()) {
    if (Date.now() - started > timeoutMs) throw new Error('Timed out waiting for the panel.')
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 10)) })
  }
}

describe('the list head’s Toplu İşlemler', () => {
  it('is always on: without a filter it opens with the filter line, reads nothing and keeps the actions off until a filter is picked', async () => {
    const { panel } = options()
    draw({ active: false, panel })
    expect(button().textContent).toBe('Toplu İşlemler (60)')
    expect(button().disabled).toBe(false)
    act(() => button().click())
    await until(() => Boolean(container.querySelector('.pbulk-mega .pbulk-filters')))
    expect(Array.from(container.querySelectorAll('.pbulk-filters .rr-fld > small')).map(label => label.textContent)).toEqual(['Durum', 'Stok Durumu', 'Etiket', 'Platform', 'Ürün Ara'])
    expect(foot()).toBe('Önce Filtre Seçin')
    expect(items().length).toBeGreaterThan(0)
    expect(items().every(entry => entry.disabled)).toBe(true)
    expect(loadAll).not.toHaveBeenCalled()
    // A pick in the panel sets the page's filter (one filter for the list and the panel).
    const durum = container.querySelectorAll<HTMLButtonElement>('.pbulk-filters .rr-trigger')[0]
    act(() => durum.click())
    act(() => Array.from(container.querySelectorAll<HTMLButtonElement>('.pbulk-filters [role="radio"]')).find(entry => entry.textContent === 'Satışa Açık')!.click())
    expect(panel.filters.setStatus).toHaveBeenCalledWith('ACTIVE')
    // The page answers with its filter: the panel, still open, reads it and the actions come on.
    draw({ panel, filterKey: 'status=ACTIVE' })
    await until(() => foot() === 'Filtredeki 60 model için 12 işlem')
    expect(loadAll.mock.calls.map(([path]) => path)).toEqual(['/products?status=ACTIVE'])
    expect(item('status.archive').disabled).toBe(false)
  })

  it('reads every product of the filter and works on all of them, naming the filter and its limits', async () => {
    const { panel, opened } = options()
    const onOpen = vi.fn()
    draw({ panel, onOpen })
    act(() => button().click())
    expect(button().getAttribute('aria-busy')).toBe('true')
    await until(() => foot() === 'Filtredeki 60 model için 12 işlem')
    expect(loadAll.mock.calls.map(([path]) => path)).toEqual(['/products?tags=t1'])
    expect(button().getAttribute('aria-busy')).toBeNull()
    expect(button().getAttribute('aria-expanded')).toBe('true')
    expect(onOpen).toHaveBeenLastCalledWith(true)
    expect(container.querySelectorAll('.pbulk-col')).toHaveLength(4)
    expect(item('marketplace.send').disabled).toBe(true)
    expect(item('marketplace.send').querySelector('small')!.textContent).toBe('En çok 50 model; filtrede 60 model var')
    expect(item('more.delete').querySelector('b')!.textContent).toBe('Filtredeki Ürünleri Sil')
    expect(item('more.delete').disabled).toBe(true)
    act(() => item('status.archive').click())
    const archived = opened.find(entry => (entry.open.archive as ReturnType<typeof vi.fn>).mock.calls.length > 0)!
    expect(archived.target.scope).toBe('filter')
    expect(archived.target.ids).toHaveLength(60)
    expect(archived.target.cardCount).toBe(60)
    expect(container.querySelector('.pbulk-mega')).toBeNull()
    expect(onOpen).toHaveBeenLastCalledWith(false)
  })

  it('stays open, saying so, when the filter could not be read or holds nothing', async () => {
    const failed = options()
    answer.fail = true
    draw({ panel: failed.panel })
    act(() => button().click())
    await until(() => foot() === 'Filtredeki ürünler okunamadı')
    expect(failed.panel.notify).toHaveBeenCalledWith('Ürünler Okunamadı', 'Sunucuya ulaşılamadı.', 'error')
    expect(items().every(entry => entry.disabled)).toBe(true)
    expect(button().getAttribute('aria-busy')).toBeNull()
    answer.fail = false
    answer.items = []
    draw({ panel: failed.panel, filterKey: 'tags=t2' })
    await until(() => foot() === 'Filtrede ürün yok')
    expect(items().every(entry => entry.disabled)).toBe(true)
  })

  it('reads again when the filter changes; the actions are off until the new read is in', async () => {
    const { panel } = options()
    draw({ panel })
    act(() => button().click())
    await until(() => foot() === 'Filtredeki 60 model için 12 işlem')
    let release = () => {}
    answer.hold = new Promise<void>(resolve => { release = resolve })
    answer.items = answer.items.slice(0, 20)
    draw({ panel, filterKey: 'tags=t2' })
    expect(container.querySelector('.pbulk-mega')).not.toBeNull()
    expect(button().getAttribute('aria-expanded')).toBe('true')
    await until(() => foot() === 'Filtredeki ürünler okunuyor')
    expect(items().every(entry => entry.disabled)).toBe(true)
    await act(async () => { release() })
    await until(() => foot() === 'Filtredeki 20 model için 12 işlem')
    expect(loadAll.mock.calls.map(([path]) => path)).toEqual(['/products?tags=t1', '/products?tags=t2'])
  })

  it('is its icon and the count on a phone, and opens the filter line and the groups as the bottom sheet', async () => {
    const { panel } = options()
    draw({ panel, phone: true })
    expect(button().textContent).toBe('60')
    expect(button().getAttribute('aria-label')).toBe('Toplu İşlemler (60)')
    act(() => button().click())
    await until(() => Boolean(document.body.querySelector('.rr-layer > .pbulk-sheet [role="menuitem"]:not(:disabled)')))
    const sheet = document.body.querySelector('.rr-layer > .pbulk-sheet')!
    expect(sheet.querySelector('[role="menu"]')!.getAttribute('aria-label')).toBe('Filtredeki 60 model için toplu işlemler')
    expect(sheet.querySelector('[role="menu"] > .pbulk-filters')).not.toBeNull()
    act(() => Array.from(sheet.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(entry => entry.textContent?.includes('Satışa Kapat'))!.click())
    expect(document.body.querySelector('.rr-layer > .pbulk-sheet')).toBeNull()
  })

  it('says on a phone that a filter comes first', async () => {
    const { panel } = options()
    draw({ panel, phone: true, active: false })
    act(() => button().click())
    await until(() => Boolean(document.body.querySelector('.rr-layer > .pbulk-sheet .pbulk-fnote')))
    expect(document.body.querySelector('.pbulk-sheet .pbulk-fnote')!.textContent).toBe('Önce Filtre Seçin')
    expect(Array.from(document.body.querySelectorAll<HTMLButtonElement>('.pbulk-sheet [role="menuitem"]')).every(entry => entry.disabled)).toBe(true)
  })
})
