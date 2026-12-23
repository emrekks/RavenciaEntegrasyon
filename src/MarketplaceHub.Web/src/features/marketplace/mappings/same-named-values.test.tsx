import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { busyExcept, cleanup, render, waitFor, settleWhileBusy } from '../../../test/render'
import { queryKeys } from '../../../shared/api/query-keys'

// 22 Dec 2026 (live, N11 Kadın Gömlek › Kol Tipi): the marketplace lists "Uzun Kol" (4258418) and "Uzun kol" (8855331). Both
// buttons left the panel's "Uzun Kol" open, and the two looked alike in the list.
type ValueMapping = { id: string; localId: string; externalId: string; version: number; snapshotId: string; status: string; scopeExternalId: string; connectionId: string }
const state = vi.hoisted(() => ({ valueMappings: [] as ValueMapping[], elsewhere: [] as string[], usageReads: 0, writes: [] as string[], conflictsFail: false, conflictsWait: false }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const gomlek = { id: 'gomlek', name: 'Gömlek', path: 'Gömlek', isActive: true, isLeaf: true }
  const kolTipi = { id: 'kol', name: 'Kol Tipi', code: 'attribute-kol', isActive: true, roles: [], values: [{ id: 'v-uzun', value: 'Uzun Kol', isActive: true }, { id: 'v-fakir', value: 'FAKİR KOL', isActive: true }, { id: 'v-duble', value: 'Duble Kol', isActive: true }] }
  const categoryMapping = { id: 'cm', connectionId: 'n11', localId: 'gomlek', externalId: '1209211', scopeExternalId: '', status: 'VERIFIED', snapshotId: 'cats', version: 1 }
  const respond = async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    if (method === 'PUT' && path.startsWith('/mappings/attribute-values/')) {
      const localId = path.split('/')[3]
      const body = JSON.parse(String(init?.body)) as { externalId: string; snapshotId: string; scopeExternalId: string }
      state.writes.push(`${localId} → ${body.externalId}`)
      const saved = { id: `m-${localId}`, localId, externalId: body.externalId, version: 1, snapshotId: body.snapshotId, status: 'VERIFIED', scopeExternalId: body.scopeExternalId, connectionId: 'n11' }
      state.valueMappings = [...state.valueMappings.filter(item => item.localId !== localId), saved]
      return saved
    }
    if (method !== 'GET') { state.writes.push(`${method} ${path}`); return true }
    if (path.startsWith('/mappings/categories/gomlek')) return categoryMapping
    if (path.startsWith('/mappings/categories')) return [categoryMapping]
    if (path.startsWith('/catalog/categories/gomlek/attribute-requirements')) return []
    if (path.startsWith('/reference-data/categories/1209211/attributes/6791/values')) return {
      snapshotId: 'kol-values',
      resourceType: 'ATTRIBUTE_VALUES',
      items: [['8855331', 'Uzun kol'], ['4258418', 'Uzun Kol'], ['8855314', 'Fakir Kol'], ['8855340', 'Fakir kol'], ['4258680', 'Kısa Kol']].map(([externalId, name]) => ({ externalId, name, isActive: true }))
    }
    if (path.startsWith('/reference-data/categories/1209211/attributes')) return { snapshotId: 'attrs', resourceType: 'CATEGORY_ATTRIBUTES', items: [{ externalId: '6791', name: 'Kol Tipi', isActive: true, isRequired: false, allowsCustomValue: false }] }
    if (path.startsWith('/reference-data/categories')) return { snapshotId: 'cats', items: [{ externalId: '1209211', name: 'Kadın Gömlek', path: 'Kadın Giyim & Aksesuar / Kadın Gömlek', isActive: true, isLeaf: true }] }
    if (path.startsWith('/mappings/attribute-values') && path.includes(encodeURIComponent('*/6791'))) { state.usageReads++; return state.elsewhere.map(externalId => ({ externalId, localId: 'other' })) }
    if (path.startsWith('/mappings/attribute-values')) return state.valueMappings.map(item => ({ ...item }))
    if (path.startsWith('/mappings/attributes')) return [{ id: 'am', connectionId: 'n11', localId: 'kol', externalId: '6791', scopeExternalId: '1209211', status: 'VERIFIED', snapshotId: 'attrs', version: 1 }]
    if (path.startsWith('/mappings/attribute-name-hints')) return {}
    if (path.startsWith('/mappings/conflicts') && state.conflictsWait) return new Promise(() => undefined)
    if (path.startsWith('/mappings/conflicts') && state.conflictsFail) throw new Error('okunamadı')
    if (path.startsWith('/mappings/conflicts')) return { sameCategory: [], crossCategory: [] }
    if (path.includes('/attribute-defaults')) return []
    return null
  }
  return {
    ...original,
    hubApi: vi.fn(respond),
    loadAllPages: vi.fn(async (path: string) => ({ items: path.startsWith('/catalog/categories') ? [gomlek] : [kolTipi] }))
  }
})

import { ProductCategoryFieldsDialog } from './MappingPages'

Element.prototype.scrollIntoView ??= () => undefined // jsdom has none

let client: QueryClient
beforeEach(() => { client = new QueryClient({ defaultOptions: { queries: { retry: false } } }); state.valueMappings = []; state.elsewhere = []; state.usageReads = 0; state.writes = []; state.conflictsFail = false; state.conflictsWait = false })
afterEach(cleanup)

const settle = async () => { await settleWhileBusy(client, 6, 5) }
const button = (text: string) => [...document.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.trim() === text)!
const trigger = (value: string) => [...document.querySelectorAll('.cm-vrow')].find(row => row.querySelector('.cm-pv')?.textContent === value)!.querySelector<HTMLButtonElement>('.vp-trigger')!
const uzunKolOptions = () => [...document.querySelectorAll<HTMLElement>('[role="option"]')].filter(item => /uzun/i.test(item.textContent ?? ''))
const click = async (element: HTMLElement) => { await act(async () => { element.click() }); await settle() }
const page = () => <QueryClientProvider client={client}><ProductCategoryFieldsDialog platformCode="N11" connectionId="n11" localCategoryId="gomlek" focus={{ items: [], initialExternalAttributeId: '6791' }} onClose={() => undefined} /></QueryClientProvider>

async function openKolTipi() {
  const view = render(page())
  await waitFor(() => document.querySelector('.cm-vtable'))
  await settle()
  return view
}

describe('marketplace values listed twice under one name', () => {
  it('are mapped by Tüm Değerleri Eşle: the one written the same, else the one the store uses', async () => {
    state.elsewhere = ['8855340']
    await openKolTipi()
    await click(button('Tüm Değerleri Eşle'))
    expect(state.writes.sort()).toEqual(['v-fakir → 8855340', 'v-uzun → 4258418'])
    expect(document.body.textContent).toContain('1 başlıkta 2 değer aynı adlı karşılığıyla eşlendi ve kaydedildi.')
    expect(document.body.textContent).toContain('1 başlıkta 1 değerin aynı adlı N11 karşılığı yok (Kol Tipi 1).')
    // A second run changes nothing.
    state.writes = []
    await click(button('Tüm Değerleri Eşle'))
    expect(state.writes).toEqual([])
  })

  it('are picked by Aynı Adlıları Seç and saved under the picked id', async () => {
    await openKolTipi()
    await click(button('Aynı Adlıları Seç'))
    expect(trigger('Uzun Kol').textContent).toBe('Uzun Kol')
    expect(trigger('FAKİR KOL').textContent).toBe('Fakir Kol')
    expect(state.usageReads).toBe(1)
    await click(button('Kaydet'))
    expect(state.writes.sort()).toEqual(['v-fakir → 8855314', 'v-uzun → 4258418'])
  })

  it('both stay in the list, told apart by their ids, and the picked one stays picked', async () => {
    const view = await openKolTipi()
    await click(trigger('Uzun Kol'))
    expect(uzunKolOptions().map(item => item.textContent).sort()).toEqual(['Uzun Kol Kimlik 4258418', 'Uzun kol Kimlik 8855331'])
    expect([...document.querySelectorAll('[role="option"]')].some(item => item.textContent === 'Kısa Kol')).toBe(true)
    await click(uzunKolOptions().find(item => item.textContent?.includes('8855331'))!)
    expect(trigger('Uzun Kol').textContent).toBe('Uzun kol')

    view.rerender(page())
    await settle()
    await click(button('Kaydet'))
    expect(state.writes).toEqual(['v-uzun → 8855331'])
    expect(trigger('Uzun Kol').textContent).toBe('Uzun kol')
    await click(trigger('Uzun Kol'))
    expect(uzunKolOptions().filter(item => item.getAttribute('aria-selected') === 'true').map(item => item.textContent)).toEqual(['Uzun kol Kimlik 8855331'])

    // The automatic action leaves the user's own pick alone.
    state.writes = []
    await click(button('Tüm Değerleri Eşle'))
    expect(state.writes.filter(write => write.startsWith('v-uzun'))).toEqual([])
  })
})

describe('the header count of mappings to review', () => {
  it('is a dash, and the window says so, when the list could not be read', async () => {
    state.conflictsFail = true
    await openKolTipi()
    const review = [...document.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.startsWith('Gözden Geçirilecek'))!
    expect(review.querySelector('.cm-count')?.textContent).toBe('—')
    await click(review)
    expect(document.body.textContent).toContain('Eşlemeler Okunamadı')
    expect(document.body.textContent).not.toContain('Gözden geçirilecek eşleme yok.')
  })

  it('is a dash, not 0, while the list is on its way', async () => {
    state.conflictsWait = true
    render(page())
    await waitFor(() => document.querySelector('.cm-vtable'))
    const busy = busyExcept(client, { queries: [{ queryKey: queryKeys.mappingConflicts('n11') }] })
    await settleWhileBusy(busy, 6, 5)
    const review = [...document.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.startsWith('Gözden Geçirilecek'))!
    expect(review.querySelector('.cm-count')?.textContent).toBe('—')
    await act(async () => { review.click() })
    await settleWhileBusy(busy, 6, 5)
    expect(document.body.textContent).toContain('Eşlemeler yükleniyor…')
    expect(document.body.textContent).not.toContain('Gözden geçirilecek eşleme yok.')
    expect(document.body.textContent).not.toContain('Eşlemeler Okunamadı')
  })
})
