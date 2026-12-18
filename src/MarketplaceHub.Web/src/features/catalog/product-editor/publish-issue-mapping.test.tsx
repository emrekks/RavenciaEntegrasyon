import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// A saved record on Hepsiburada whose category is mapped: Kumaş Tipi and Kesim Kalıbı are required and not mapped, the
// product's Boy has no mapped field, and its Kalınlık value "Orta" has no value mapping (İnce has one): the publication refuses
// that value, so it is a required gap although Kalınlık itself is optional (owner, 18 Dec 2026).
const fixture = vi.hoisted(() => {
  const variant = {
    id: 'v1',
    version: 1,
    sku: 'RYP010-S',
    barcode: 'RYP0100001',
    modelCode: 'RYP010',
    optionSignature: '-',
    status: 'ACTIVE',
    weight: null,
    width: null,
    height: null,
    length: null,
    desi: 1,
    costPrice: null,
    onHand: 3,
    available: 3,
    inventoryVersion: 1,
    offerId: null,
    listPrice: 100,
    salePrice: 90,
    currency: 'TRY',
    offerStatus: null,
    priceVersion: null,
    offerVersion: null,
    vatRate: 20,
    vatInclusion: 'INCLUDED',
    roundingMode: null,
    safetyStock: 0,
    mediaUrls: [],
    options: {},
    attributes: []
  }
  const product = {
    id: 'p1',
    version: 1,
    title: 'Yonca Desen Elbise',
    description: '',
    brandId: 'b1',
    categoryId: 'c1',
    status: 'ACTIVE',
    updatedAt: '2026-11-01T10:00:00Z',
    variants: [variant],
    primaryImageUrl: null,
    totalStock: 3,
    startingPrice: 90,
    currency: 'TRY',
    modelCode: 'RYP010',
    activePlatforms: [],
    mediaUrls: [],
    attributes: [{ attributeId: 'boy', valueId: 'midi' }, { attributeId: 'kal', valueId: 'orta' }],
    familyProductIds: ['p1']
  }
  const connection = { id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada Mağaza', externalStoreId: 'hb-1', status: 'ACTIVE', externalWritesEnabled: true }
  const attribute = (
    id: string,
    name: string,
    values: Array<[string, string]>
  ) => (
    { id, code: id, name, dataType: 'SELECT', isActive: true, version: 1, values: values.map(([valueId, value], index) => ({ id: valueId, value, sortOrder: index, isActive: true })) }
  )
  const attributes = [attribute('boy', 'Boy', [['midi', 'Midi']]), attribute('kal', 'Kalınlık', [['orta', 'Orta'], ['ince', 'İnce']]), attribute('kumas', 'Kumaş', [['pamuk', 'Pamuk']]), attribute('renk', 'Renk', [['kirmizi', 'Kırmızı']])]
  const requirements = [
    { attributeId: 'boy', isRequired: false, allowsCustomValue: false, displayOrder: 1, role: 'ATTRIBUTE', attribute: attributes[0] },
    { attributeId: 'kal', isRequired: false, allowsCustomValue: false, displayOrder: 2, role: 'ATTRIBUTE', attribute: attributes[1] }
  ]
  const remote = (externalId: string, name: string, isRequired: boolean) => ({ externalId, parentExternalId: null, name, path: name, depth: 0, isLeaf: true, isActive: true, isRequired, allowsCustomValue: false, allowsMultipleValues: false })
  const categoryMapping = { id: 'cm1', connectionId: 'hb', snapshotId: 's1', localId: 'c1', scopeExternalId: '', externalId: 'hb-cat', status: 'VERIFIED', verifiedAt: null, version: 1 }
  const state = {
    attributeMappings: [{ id: 'am-kal', connectionId: 'hb', snapshotId: 'a1', localId: 'kal', scopeExternalId: 'hb-cat', externalId: 'k4', status: 'VERIFIED', verifiedAt: null, version: 1 }] as Array<Record<string, unknown>>,
    readinessReads: 0,
    hideWebColor: false,
    puts: [] as Array<{ path: string; body: unknown }>
  }
  return { product, connection, attributes, requirements, remote, categoryMapping, state }
})

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    const { state } = fixture
    if (init?.method === 'PUT' && path.startsWith('/mappings/attributes/')) {
      const body = JSON.parse(String(init.body)) as { externalId: string; snapshotId: string; scopeExternalId: string }
      const saved = { id: `am-${state.puts.length}`, connectionId: 'hb', localId: path.split('/').pop(), version: 1, status: 'VERIFIED', verifiedAt: null, ...body }
      state.puts.push({ path, body })
      state.attributeMappings.push(saved)
      return saved
    }
    if (path === '/products/p1') return fixture.product
    if (path.startsWith('/catalog/categories/c1/attribute-requirements')) return fixture.requirements
    if (path.startsWith('/products/p1/publication-status/')) return { actualStatus: 'UNKNOWN', lastJobStatus: null, profileId: null }
    if (path.startsWith('/mappings/categories?')) return [fixture.categoryMapping]
    if (path.startsWith('/mappings/categories/c1')) return fixture.categoryMapping
    if (path.startsWith('/reference-data/categories?')) return { snapshotId: 's1', resourceType: 'CATEGORIES', fetchedAt: '2026-11-01T10:00:00Z', items: [{ ...fixture.remote('hb-cat', 'Elbise', false), path: 'Giyim > Elbise' }] }
    if (
      path.startsWith('/reference-data/categories/hb-cat/attribute-values?')
    ) return path.includes('k4') ? {
      k4: { snapshotId: 'v1', resourceType: 'ATTRIBUTE_VALUES', fetchedAt: '2026-11-01T10:00:00Z', items: [fixture.remote('x-orta', 'Orta', false), fixture.remote('x-ince', 'İnce', false)] }
    } : {
      }
    if (path.startsWith('/mappings/attribute-values/batch?')) {
      const ids = new URL(path, 'http://x').searchParams.get('attributeIds')?.split(',') ?? []
      return Object.fromEntries(ids.map(id => [id, id === 'k4' ? [{ id: 'vm-ince', connectionId: 'hb', snapshotId: 'v1', localId: 'ince', scopeExternalId: 'hb-cat/k4', externalId: 'x-ince', status: 'VERIFIED', verifiedAt: null, version: 1 }] : []]))
    }
    if (
      path.startsWith('/reference-data/categories/hb-cat/attributes/k4/values')
    ) return {
      snapshotId: 'v1',
      resourceType: 'ATTRIBUTE_VALUES',
      fetchedAt: '2026-11-01T10:00:00Z',
      items: [fixture.remote('x-orta', 'Orta', false), fixture.remote('x-ince', 'İnce', false)]
    }
    if (path.startsWith('/reference-data/categories/hb-cat/attributes?')) {
      state.readinessReads++
      return {
        snapshotId: 'a1',
        resourceType: 'CATEGORY_ATTRIBUTES',
        fetchedAt: '2026-11-01T10:00:00Z',
        items: [
          fixture.remote('k1', 'Kumaş Tipi', true),
          fixture.remote('k2', 'Kesim Kalıbı', true),
          fixture.remote('k3', 'Boy', false),
          fixture.remote('k4', 'Kalınlık', false),
          ...(fixture.connection.platformCode === 'TRENDYOL' && !state.hideWebColor ? [fixture.remote('k5', 'Web Color', false)] : [])
        ]
      }
    }
    if (path.startsWith('/mappings/attributes?')) return state.attributeMappings
    if (
      path.startsWith('/mappings/attribute-values?')
    ) return path.includes(encodeURIComponent('hb-cat/k4')) ? [
      { id: 'vm-ince', connectionId: 'hb', snapshotId: 'v1', localId: 'ince', scopeExternalId: 'hb-cat/k4', externalId: 'x-ince', status: 'VERIFIED', verifiedAt: null, version: 1 }
    ] : [
      ]
    if (path.includes('/attribute-defaults')) return []
    if (path.startsWith('/mappings/conflicts')) return {}
    if (path.startsWith('/mappings/attribute-name-hints')) return {}
    if (path.includes('/capabilities')) return []
    return null
  }
  const pages = async (path: string) => ({
    items: path.startsWith('/connections') ? [fixture.connection]
      : path.startsWith('/catalog/categories') ? [{ id: 'c1', name: 'Elbise', isLeaf: true, isActive: true, path: 'Elbise', depth: 0, version: 1 }]
        : path.startsWith('/catalog/brands') ? [{ id: 'b1', name: 'Ravencia', isActive: true }]
          : path.startsWith('/catalog/attributes') ? fixture.attributes
            : [],
    nextCursor: null,
    hasMore: false
  })
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(pages) }
})

import { NewProductPage } from './ProductEditorPages'
import { settleWhileBusy, until } from '../../../test/render'

let busyClient: QueryClient | null = null

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let container: HTMLDivElement
let root: Root

beforeEach(() => {
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})

afterEach(() => {
  generation += 1
  act(() => root.unmount())
  container.remove()
  fixture.connection.platformCode = 'HEPSIBURADA'
  fixture.state.hideWebColor = false
})

async function settle(rounds = 10) {
  await settleWhileBusy(busyClient, rounds, 10)
}

const chips = (section: 'required' | 'optional') => [...document.querySelectorAll<HTMLElement>(`.publish-issue-${section} .publish-issue-chip`)]
const chip = (section: 'required' | 'optional', title: string) => chips(section).find(item => item.textContent === title)!
const selectedField = () => document.querySelector('.mapping-advanced-modal .cm-item.is-selected .cm-name')?.textContent
const marked = (tone: 'required' | 'optional') => [...document.querySelectorAll('.mapping-advanced-modal .cm-item.is-product-' + tone + ' .cm-name')].map(item => item.textContent)
const button = (label: string) => [...document.querySelectorAll<HTMLButtonElement>('.mapping-advanced-modal button')].find(item => item.textContent === label)!

// The window's code loads on demand: wait (up to 5 s under a busy test run) until what is looked for is there.
// A test that ran out of time stops at its next wait instead of acting on the next test's page.
let generation = 0
async function waitFor(check: () => boolean) {
  const own = generation
  await until(() => check(), 'the expected content')
  if (own !== generation) throw new Error('This test ended (timed out) while it was still running.')
}

async function openFromChip(section: 'required' | 'optional', title: string) {
  await waitFor(() => Boolean(document.querySelector('.publish-issue-trigger')))
  await act(async () => { document.querySelector<HTMLButtonElement>('.publish-issue-trigger')!.click() })
  await act(async () => { chip(section, title).click() })
  await waitFor(() => Boolean(selectedField()))
  await settle()
}

describe('publish gap chips open the category fields window', () => {
  it('opens the window on the pressed field, marks the product gaps and walks them with Sonraki Eksik', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    busyClient = client
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><main><NewProductPage editProductId="p1" publishOnly /></main></MemoryRouter></QueryClientProvider>) })
    await waitFor(() => chips('optional').length === 1)
    // Kalınlık's unmapped value blocks: the publication would refuse it.
    expect(chips('required').map(item => item.textContent)).toEqual(expect.arrayContaining(['Kumaş Tipi', 'Kesim Kalıbı', 'Kalınlık']))
    // Chips carry the field names only; the values are in the tooltip.
    expect(chips('optional').map(item => item.textContent)).toEqual(['Boy'])

    await openFromChip('required', 'Kesim Kalıbı')
    expect(document.querySelector('.mapping-advanced-modal h2')?.textContent).toBe('Kategori Alanları ve Değerleri')
    expect(selectedField()).toBe('Kesim Kalıbı')
    // The field's own row marks the gap; no separate note is drawn above it.
    expect(document.querySelector('.mapping-advanced-modal .cm-product-note:not(.cm-target-missing)')).toBeNull()
    // The gap's field is focused: its panel attribute picker.
    expect(document.activeElement?.getAttribute('aria-label')).toContain('Kesim Kalıbı için panel özelliği')
    // Red marks for the required gaps, yellow for the optional warnings; a field the product does not need stays plain.
    expect(marked('required')).toEqual(['Kesim Kalıbı', 'Kumaş Tipi', 'Kalınlık'])
    expect(marked('optional')).toEqual(['Boy'])
    // One mark beside a name, never two: the gap is the bar and the tinted row; its text stays for a screen reader. The footer's legend explains the bar while such a row is in the list, and the unsaved dot only while a row has unsaved choices.
    const legend = document.querySelector('.mapping-advanced-modal .cm-legend')!
    expect(legend.textContent).toContain('Bu Üründe Eksik')
    expect(legend.textContent).not.toContain('Kaydedilmedi')
    expect(document.querySelector('.mapping-advanced-modal .cm-item.has-product-issue .cm-product-issue')?.getAttribute('aria-label')).toContain('Bu üründe')
    expect(document.querySelector('.mapping-advanced-modal .cm-item.has-product-issue .cm-product-issue')?.textContent).toBe('')

    // Sonraki Eksik: the required gaps first, then the optional ones, in the publish check's order.
    await act(async () => { button('Sonraki Eksik').click() })
    await waitFor(() => Boolean(document.querySelector('.mapping-advanced-modal .cm-vtable')))
    expect(selectedField()).toBe('Kalınlık')
    // The value gap: the table opens on "Yalnızca Eksikler" with the product's value marked.
    expect(button('Yalnızca Eksikler').getAttribute('aria-pressed')).toBe('true')
    expect([...document.querySelectorAll('.mapping-advanced-modal .cm-vrow.is-product-issue .cm-pv')].map(item => item.firstChild?.textContent)).toEqual(['Orta'])
    expect([...document.querySelectorAll('.mapping-advanced-modal .cm-vscroll .cm-vrow')]).toHaveLength(1)
    // The row's own tag marks the value (no summary box above the table); picking a value clears the mark live.
    expect(document.querySelector('.mapping-advanced-modal .cm-need-summary')).toBeNull()
    expect(document.querySelector('.mapping-advanced-modal .cm-vrow.needs-mapping .cm-product-tag')?.textContent).toBe('Eşleşmesi gereken')
    await act(async () => { document.querySelector<HTMLButtonElement>('.mapping-advanced-modal .cm-vrow.needs-mapping .vp-trigger')!.click() })
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('.vp-list [role="option"]')].find(option => option.textContent === 'Orta')!.click() })
    expect(document.querySelector('.mapping-advanced-modal .cm-vrow.needs-mapping')).toBeNull()

    // Any other field can still be chosen; from there Sonraki Eksik goes back to the product's first gap.
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('.mapping-advanced-modal .cm-item')].find(item => item.querySelector('.cm-name')?.textContent === 'Kumaş Tipi')!.click() })
    expect(selectedField()).toBe('Kumaş Tipi')
    await act(async () => { button('Sonraki Eksik').click() })
    expect(selectedField()).toBe('Kesim Kalıbı')
    // No list filter above the fields: the dots beside the names show the product's gaps.
    expect(document.querySelector('.mapping-advanced-modal .cm-product-filter')).toBeNull()
  })

  it('reads the publish check again after a save and when the window closes', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    busyClient = client
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><main><NewProductPage editProductId="p1" publishOnly /></main></MemoryRouter></QueryClientProvider>) })
    await waitFor(() => chips('required').some(item => item.textContent === 'Kumaş Tipi'))
    await openFromChip('required', 'Kumaş Tipi')
    expect(selectedField()).toBe('Kumaş Tipi')
    // Choosing the panel attribute saves the mapping (the panel's own data) and the badge follows it.
    const trigger = document.querySelector<HTMLButtonElement>('.mapping-advanced-modal button[aria-label^="Kumaş Tipi için panel özelliği"]')!
    await act(async () => { trigger.click() })
    const option = [...document.querySelectorAll<HTMLButtonElement>('[role="option"]')].find(item => item.textContent === 'Kumaş')!
    await act(async () => { option.click() })
    await waitFor(() => Boolean(chip('required', 'Kumaş Tipi')?.getAttribute('aria-label')?.includes('üründe değer seçilmemiş')))
    expect(fixture.state.puts).toEqual([{ path: '/mappings/attributes/kumas', body: expect.objectContaining({ connectionId: 'hb', scopeExternalId: 'hb-cat', externalId: 'k1', status: 'VERIFIED' }) }])
    expect(chip('required', 'Kumaş Tipi').getAttribute('aria-label')).toContain('Kumaş Tipi için üründe değer seçilmemiş')
    // Closing reads the check once more.
    const before = fixture.state.readinessReads
    await act(async () => { document.querySelector<HTMLButtonElement>('.mapping-advanced-modal .modal-close')!.click() })
    await waitFor(() => fixture.state.readinessReads > before)
    expect(document.querySelector('.mapping-advanced-modal')).toBeNull()
    expect(fixture.state.readinessReads).toBeGreaterThan(before)
  })

  it('gives every chip a fix; Web Color, a Trendyol field, is not a gap on Hepsiburada', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    busyClient = client
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><main><NewProductPage editProductId="p1" publishOnly /></main></MemoryRouter></QueryClientProvider>) })
    await waitFor(() => chips('optional').length === 1)
    // No chip is a dead end: each is a button or a link.
    const all = [...chips('required'), ...chips('optional')]
    expect(all.map(item => item.textContent)).toEqual(expect.arrayContaining(['Açıklama', 'Garanti Süresi', 'Ürün Görseli']))
    expect(all.map(item => item.textContent)).not.toContain('Web Color')
    expect(all.filter(item => !item.matches('button, a[href]')).map(item => item.textContent)).toEqual([])
    // A field only the form takes is fixed there: from the publish popup a new tab on that field of the product's page.
    expect(chip('required', 'Açıklama').getAttribute('href')).toBe('/products/p1?alan=description')
    expect(chip('required', 'Ürün Görseli').getAttribute('href')).toBe('/products/p1?alan=images')
    // One the panel can ask for right here opens its window.
    expect(chip('required', 'Garanti Süresi').matches('button')).toBe(true)
  })

  it('opens Web Color on Trendyol for the Web Color gap', async () => {
    fixture.connection.platformCode = 'TRENDYOL'
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    busyClient = client
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><main><NewProductPage editProductId="p1" publishOnly /></main></MemoryRouter></QueryClientProvider>) })
    await waitFor(() => chips('required').some(item => item.textContent === 'Web Color'))
    expect(chip('required', 'Web Color').matches('button')).toBe(true)
    await openFromChip('required', 'Web Color')
    expect(selectedField()).toBe('Web Color')
    // The Renk ↔ Web Color card is the field's detail.
    expect(document.querySelector('.mapping-advanced-modal .cm-detail .cm-legacy-card')).not.toBeNull()
    expect(document.querySelector('.mapping-advanced-modal .cm-target-missing')).toBeNull()
  })

  it('says so, instead of opening another field, when the gap’s field is not in the list', async () => {
    fixture.connection.platformCode = 'TRENDYOL'
    fixture.state.hideWebColor = true
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    busyClient = client
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><main><NewProductPage editProductId="p1" publishOnly /></main></MemoryRouter></QueryClientProvider>) })
    await waitFor(() => chips('required').some(item => item.textContent === 'Web Color'))
    await openFromChip('required', 'Web Color')
    const banner = document.querySelector('.mapping-advanced-modal .cm-target-missing')
    expect(banner?.textContent).toContain('“Web Color” alanı bu Trendyol kategorisinin alanları arasında yok')
    expect(banner?.textContent).toContain('Web Color için kategori özelliği eşleştirilmemiş.')
  })
})
