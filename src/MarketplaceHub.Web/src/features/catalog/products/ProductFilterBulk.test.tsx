import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { BulkHandlers } from './bulk-actions'
import type { BulkTarget, FilterBulkOptions } from './bulk-selection'

// The list head's Toplu İşlemler (owner, 19 Dec 2026): the selection bar's panel over every product of the filter, read from the
// server when it is pressed; its panel loads on the first press (FilterBulkPanel.tsx).
const card = (index: number) => {
  const id = `p${index}`
  const modelCode = `RYP${String(index).padStart(3, '0')}`
  return {
    id, title: `Ürün ${index}`, description: '', brandId: 'b1', categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-11-01T00:00:00Z', version: 3,
    variants: [{ id: `${id}-v1`, sku: `${modelCode}-S`, modelCode, optionSignature: 'Beden:S', status: 'ACTIVE', version: 1, onHand: 4, available: 4, salePrice: 450, listPrice: 500, currency: 'TRY', options: { Beden: 'S' }, productId: id }],
    primaryImageUrl: null, totalStock: 4, startingPrice: 450, currency: 'TRY', modelCode, activePlatforms: [], platformStatuses: [], categoryPath: 'Giyim', hasCustomMediaOrder: false
  }
}
const answer = vi.hoisted(() => ({ items: [] as unknown[], fail: false }))
const loadAll = vi.hoisted(() => vi.fn<(path: string) => Promise<{ items: unknown[]; nextCursor: null; hasMore: false }>>())
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  loadAll.mockImplementation(async () => { if (answer.fail) throw new Error('Sunucuya ulaşılamadı.'); return { items: answer.items, nextCursor: null, hasMore: false } })
  return { ...original, loadAllPages: loadAll }
})

import { ProductFilterBulk } from './ProductSelectionBar'

let container: HTMLDivElement
let root: Root
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  answer.items = Array.from({ length: 60 }, (_, index) => card(index + 1))
  answer.fail = false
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
function options(overrides: Partial<FilterBulkOptions> = {}) {
  const opened: Array<{ target: BulkTarget; open: BulkHandlers }> = []
  const panel: FilterBulkOptions = { elevatedDenied: false, connections: [], notify: vi.fn(), open: target => { const open = handlers(); opened.push({ target, open }); return open }, ...overrides }
  return { panel, opened }
}
type Head = { count?: number; active?: boolean; phone?: boolean; filterKey?: string; panel: FilterBulkOptions; onOpen?: (open: boolean) => void }
const draw = ({ count = 60, active = true, phone, filterKey = 'tags=t1', panel, onOpen }: Head) =>
  act(() => root.render(<ProductFilterBulk count={count} active={active} phone={phone} filterKey={filterKey} panel={panel} onOpen={onOpen} />))
const button = () => container.querySelector<HTMLButtonElement>('.pbulk-open')!
const items = () => Array.from(container.querySelectorAll<HTMLButtonElement>('.pbulk-mega [role="menuitem"]'))
const item = (action: string) => items().find(entry => entry.dataset.action === action)!
async function until(test: () => boolean, timeoutMs = 3000) {
  const started = Date.now()
  while (!test()) {
    if (Date.now() - started > timeoutMs) throw new Error('Timed out waiting for the panel.')
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 10)) })
  }
}

describe('the list head’s Toplu İşlemler', () => {
  it('is off without a filter or with an empty one, says why and reads nothing', async () => {
    const { panel } = options()
    draw({ active: false, panel })
    expect(button().textContent).toBe('Toplu İşlemler (60)')
    expect(button().disabled).toBe(true)
    expect(button().title).toBe('Önce Filtre Seçin')
    draw({ count: 0, panel })
    expect(button().title).toBe('Filtrede Ürün Yok')
    act(() => button().click())
    expect(loadAll).not.toHaveBeenCalled()
  })

  it('reads every product of the filter, then opens the same panel over all of them, naming the filter and its limits', async () => {
    const { panel, opened } = options()
    const onOpen = vi.fn()
    draw({ panel, onOpen })
    act(() => button().click())
    expect(button().getAttribute('aria-busy')).toBe('true')
    await until(() => items().length > 0)
    expect(loadAll.mock.calls.map(([path]) => path)).toEqual(['/products?tags=t1'])
    expect(button().getAttribute('aria-busy')).toBeNull()
    expect(button().getAttribute('aria-expanded')).toBe('true')
    expect(onOpen).toHaveBeenLastCalledWith(true)
    expect(container.querySelectorAll('.pbulk-col')).toHaveLength(4)
    expect(container.querySelector('.pbulk-foot')!.textContent).toBe('Filtredeki 60 ürün için 12 işlemEsc Kapat')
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

  it('says why and opens nothing when the filter could not be read or holds nothing any more', async () => {
    const failed = options()
    answer.fail = true
    draw({ panel: failed.panel })
    act(() => button().click())
    await until(() => (failed.panel.notify as ReturnType<typeof vi.fn>).mock.calls.length > 0)
    expect(failed.panel.notify).toHaveBeenCalledWith('Ürünler Okunamadı', 'Sunucuya ulaşılamadı.', 'error')
    expect(container.querySelector('.pbulk-mega')).toBeNull()
    expect(button().getAttribute('aria-busy')).toBeNull()
    const empty = options()
    answer.fail = false
    answer.items = []
    draw({ panel: empty.panel })
    act(() => button().click())
    await until(() => (empty.panel.notify as ReturnType<typeof vi.fn>).mock.calls.length > 0)
    expect(empty.panel.notify).toHaveBeenCalledWith('Filtrede Ürün Yok', 'Filtreye uyan ürün kalmadı.', 'info')
    expect(container.querySelector('.pbulk-mega')).toBeNull()
  })

  it('closes when the filter changes', async () => {
    const { panel } = options()
    draw({ panel })
    act(() => button().click())
    await until(() => items().length > 0)
    draw({ panel, filterKey: 'tags=t2' })
    expect(container.querySelector('.pbulk-mega')).toBeNull()
    expect(button().getAttribute('aria-expanded')).toBe('false')
  })

  it('is its icon and the count on a phone, and opens the groups as the bottom sheet', async () => {
    const { panel } = options()
    draw({ panel, phone: true })
    expect(button().textContent).toBe('60')
    expect(button().getAttribute('aria-label')).toBe('Toplu İşlemler (60)')
    act(() => button().click())
    await until(() => Boolean(document.body.querySelector('.rr-layer > .pbulk-sheet')))
    const sheet = document.body.querySelector('.rr-layer > .pbulk-sheet')!
    expect(sheet.querySelector('[role="menu"]')!.getAttribute('aria-label')).toBe('Filtredeki 60 ürün için toplu işlemler')
    act(() => Array.from(sheet.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(entry => entry.textContent?.includes('Satışa Kapat'))!.click())
    expect(document.body.querySelector('.rr-layer > .pbulk-sheet')).toBeNull()
  })
})
