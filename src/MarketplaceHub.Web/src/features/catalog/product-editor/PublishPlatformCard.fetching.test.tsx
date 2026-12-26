import { testConnection } from '../../../test/connection'
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// The mapping check right after a category mapping save: the mapped category's attribute list is fetched by a reference job the save
// queued, so the first rechecks answer 422 REFERENCE_SNAPSHOT_UNAVAILABLE. The card says it is being fetched, looks again by itself and
// then shows the real result; a failed recheck never shows what the answer before it found.
const state = vi.hoisted(() => ({ mapped: false, listReady: false, attributeCalls: 0, saveDialog: null as null | (() => void), requireRequired: false }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    if (path === '/products/publication-readiness') return (await import('../../../test/publication-readiness-answers')).everyCardReady(init)
    if (path.startsWith('/mappings/categories/')) return state.mapped ? { status: 'VERIFIED', externalId: 'X1', snapshotId: 's1', version: 1 } : null
    if (path.startsWith('/reference-data/categories?')) return { snapshotId: 's1', items: [{ externalId: 'X1', isActive: true, isLeaf: true }] }
    if (path.startsWith('/mappings/attributes')) return []
    if (path.startsWith('/reference-data/categories/') && path.includes('/attributes?connectionId=')) {
      state.attributeCalls += 1
      if (!state.listReady) throw new original.ApiRequestError('Liste yok', 422, 'REFERENCE_SNAPSHOT_UNAVAILABLE')
      return { snapshotId: 's1', items: [] }
    }
    if (path.includes('/attribute-defaults')) return []
    return null
  }
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond) }
})
// The dialog itself is not under test: its Eşlemeyi Kaydet is a button that reports a save.
vi.mock('../CategoryMappingDialog', async () => {
  const { useQueryClient } = await import('@tanstack/react-query')
  const { queryKeys } = await import('../../../shared/api/query-keys')
  return {
    CategoryMappingDialog: ({ onSaved, onClose }: { onSaved: (message: string) => void; onClose: () => void }) => {
      const queryClient = useQueryClient()
      return <button type="button" data-testid="save-mapping" onClick={async () => {
        state.mapped = true
        await queryClient.invalidateQueries({ queryKey: queryKeys.publicationAttributeReadiness() })
        onSaved('Giyim kategorisi Trendyol kategorisiyle eşlendi.'); onClose()
      }}>Eşlemeyi Kaydet</button>
    }
  }
})

import { PublishPlatformCard } from './ProductEditorPages'
import { queryKeys } from '../../../shared/api/query-keys'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let container: HTMLDivElement
let root: Root
let client: QueryClient
const connection = testConnection({ id: 'c1', platformCode: 'HEPSIBURADA', displayName: 'Mağaza', externalStoreId: '930112', status: 'ACTIVE' })
const card = { code: 'hepsiburada', name: 'Hepsiburada', initial: 'H', tone: 'hepsiburada', mode: 'PUBLISH' as const, connection }

function tree(onDeselect = vi.fn()) {
  return <QueryClientProvider client={client}><MemoryRouter>
    <PublishPlatformCard card={card} selected={false} categoryId="cat1" categoryName="Giyim" productChecks={[]} selectedAttributes={[]} onSelect={vi.fn()} onDeselect={onDeselect} onFeedback={vi.fn()} />
  </MemoryRouter></QueryClientProvider>
}
const text = () => container.textContent ?? ''
const head = () => container.querySelector<HTMLButtonElement>('.publish-platform-card-head')!
const advance = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms) })
async function openCard(element = tree()) {
  await act(async () => { root.render(element) })
  await advance(150)
}
// The category gap's chip opens the mapping dialog (here the stub); its save is what makes the panel expect the list.
async function saveMapping() {
  await act(async () => { container.querySelector<HTMLButtonElement>('.publish-steps-trigger')!.click() })
  await advance(0)
  const chip = [...container.querySelectorAll<HTMLElement>('.publish-issue-chip')].find(item => /Kategori/.test(item.textContent ?? ''))!
  await act(async () => { chip.click() })
  await act(async () => { container.ownerDocument.querySelector<HTMLButtonElement>('[data-testid="save-mapping"]')!.click() })
  await advance(150)
}

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: false })
  state.mapped = false; state.listReady = false; state.attributeCalls = 0
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
})
afterEach(() => {
  act(() => root.unmount())
  container.remove()
  vi.useRealTimers()
})

describe('a category mapping save and the attribute list it queues', () => {
  it('a failed recheck shows only the failed check, never the gaps of the answer before it', async () => {
    await openCard()
    expect(text()).toContain('Zorunlu Eksik')
    state.mapped = true
    await act(async () => { void client.invalidateQueries({ queryKey: queryKeys.publicationAttributeReadiness() }) })
    await advance(150)
    // No fresh save in this panel: the code keeps its meaning of today (a failed check), and the old "Kategori eşlemesi" gap is gone.
    await act(async () => { container.querySelector<HTMLButtonElement>('.publish-steps-trigger')!.click() })
    await advance(0)
    const chips = [...container.querySelectorAll('.publish-issue-chip')].map(item => item.textContent)
    expect(chips.join(' ')).toContain('Hepsiburada özellik kontrolü')
    expect(chips.join(' ')).not.toContain('Kategori eşlemesi')
    expect(text()).not.toContain('kategori özellikleri alınıyor')
  })

  it('says it is fetching, cannot be selected, checks again every 3 s and shows the real result when the list is there', async () => {
    await openCard()
    await saveMapping()
    expect(text()).toContain('Hepsiburada kategori özellikleri alınıyor…')
    expect(head().disabled).toBe(true)
    expect(text()).not.toContain('Zorunlu Eksik')
    const calls = state.attributeCalls
    await advance(3000)
    expect(state.attributeCalls).toBe(calls + 1)
    expect(text()).toContain('kategori özellikleri alınıyor')
    await advance(3000)
    expect(state.attributeCalls).toBe(calls + 2)
    state.listReady = true
    await advance(3000)
    // The send is asked again with it, a moment later.
    await advance(150)
    expect(text()).not.toContain('kategori özellikleri alınıyor')
    expect(head().disabled).toBe(false)
    expect(text()).not.toContain('Zorunlu Eksik')
    // Nothing is asked for any more.
    const after = state.attributeCalls
    await advance(30_000)
    expect(state.attributeCalls).toBe(after)
  })

  it('after 90 s without the list it shows the failure text again, with how to retry, and stops asking', async () => {
    await openCard()
    await saveMapping()
    await advance(90_000)
    expect(text()).not.toContain('kategori özellikleri alınıyor')
    await act(async () => { container.querySelector<HTMLButtonElement>('.publish-steps-trigger')!.click() })
    await advance(0)
    const tooltip = container.querySelector('.publish-issue-tooltip')?.textContent ?? ''
    expect(tooltip).toContain('Hepsiburada özellik kontrolü')
    expect(text()).toContain('yeniden kontrol edin')
    const after = state.attributeCalls
    await advance(30_000)
    expect(state.attributeCalls).toBe(after)
  })

  it('stops asking when the window closes (the card unmounts)', async () => {
    await openCard()
    await saveMapping()
    await advance(3000)
    act(() => root.unmount())
    const after = state.attributeCalls
    await advance(30_000)
    expect(state.attributeCalls).toBe(after)
    root = createRoot(container)
  })

  it('the toast after a category mapping is titled Kategori Eşlemesi Kaydedildi', async () => {
    await openCard()
    await saveMapping()
    expect(document.body.textContent).toContain('Kategori Eşlemesi Kaydedildi')
    expect(document.body.textContent).not.toContain('Değer Eşlemeleri Kaydedildi')
  })
})
