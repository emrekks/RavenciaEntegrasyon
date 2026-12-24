import { act, useMemo, useState, type ReactNode } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter, Route, Routes, type InitialEntry } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// L40-5's review (24 Dec 2026): Enter in a box presses the product form's first submit button. On a saved product that is its
// save, so a search box, a window over the form and a scanned code must not reach it; nowhere may Enter publish.
const fixture = vi.hoisted(() => {
  const state = { calls: [] as Array<{ method: string; path: string }>, brandId: 'b1' as string | null }
  const variant = (
    id: string,
    sku: string,
    colour: string
  ) => (
    {
      id,
      productId: 'p1',
      version: 1,
      sku,
      barcode: `${sku}-B`,
      modelCode: 'M-1',
      optionSignature: `Renk: ${colour}`,
      status: 'ACTIVE',
      weight: null,
      width: null,
      height: null,
      length: null,
      desi: 1,
      costPrice: null,
      onHand: 0,
      available: 0,
      inventoryVersion: 1,
      offerId: null,
      listPrice: 100,
      salePrice: 90,
      defaultListPrice: 100,
      defaultSalePrice: 90,
      currency: 'TRY',
      offerStatus: null,
      priceVersion: null,
      offerVersion: null,
      vatRate: 20,
      vatInclusion: 'INCLUDED',
      roundingMode: null,
      safetyStock: 0,
      mediaUrls: [],
      options: { Renk: colour },
      attributes: []
    }
  )
  const product = () => ({
    id: 'p1', version: 3, title: 'Ürün', description: 'Açıklama', brandId: state.brandId, categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-11-10T15:00:00Z',
    variants: [variant('v1', 'SKU-1', 'Bej'), variant('v2', 'SKU-2', 'Mor')], primaryImageUrl: null, totalStock: 0, startingPrice: 90, currency: 'TRY', modelCode: 'M-1', activePlatforms: [],
    defaultListPrice: 120, defaultSalePrice: 99.9, warrantyMonths: 0, deliveryDays: 1, vatRate: 20, vatInclusion: 'INCLUDED',
    mediaUrls: [], familyMediaUrls: [], familyMediaItems: [], attributes: [], familyProductIds: ['p1']
  })
  return { state, product }
})

const fabric = vi.hoisted(() => ({
  attributeId: 'a-fabric', isRequired: false, allowsCustomValue: false, displayOrder: 1, isWebColor: false, role: 'ATTRIBUTE',
  attribute: { id: 'a-fabric', code: 'KUMAS', name: 'Kumaş', dataType: 'SINGLE_SELECT', version: 1, values: ['Pamuk', 'Keten'].map((value, sortOrder) => ({ id: value, value, sortOrder, isActive: true })) }
}))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    fixture.state.calls.push({ method: init?.method ?? 'GET', path })
    if (path === '/products/p1' && init?.method === 'PATCH') return fixture.product()
    if (path === '/products/p1') return fixture.product()
    if (path.includes('/capabilities') || path.includes('/attribute-requirements')) return path.includes('/attribute-requirements') ? [fabric] : []
    if (path === '/products' && init?.method === 'POST') return fixture.product()
    return null
  }
  const pages = async () => ({ items: [], nextCursor: null, hasMore: false })
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(pages) }
})

import { NewProductPage, ProductDetailPage } from './ProductEditorPages'
import { DockContext } from '../../../shared/components/dock-actions'
import { pressEnter, settleWhileBusy } from '../../../test/render'

let busyClient: QueryClient | null = null

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let container: HTMLDivElement
let root: Root

beforeEach(() => {
  fixture.state.calls.length = 0
  fixture.state.brandId = 'b1'
  // jsdom has no layout: the jump to a red variant code scrolls it into view.
  Element.prototype.scrollIntoView ??= () => undefined
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

async function settle(rounds = 10) {
  await settleWhileBusy(busyClient, rounds, 10)
}

function setValue(input: HTMLInputElement, value: string) {
  const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!
  act(() => { setter.call(input, value); input.dispatchEvent(new Event('input', { bubbles: true })) })
}

// The phone's task bar: the shell takes the page's buttons out of the form and draws them at the bottom of the screen.
function PhoneDock({ children }: { children: ReactNode }) {
  const [actionsEl, setActionsEl] = useState<HTMLElement | null>(null)
  const [topId, setTopId] = useState<string | null>(null)
  const host = useMemo(() => ({ phone: true, actionsEl, infoEl: null, topId, register: (id: string) => { setTopId(id); return () => setTopId(null) } }), [actionsEl, topId])
  return <DockContext.Provider value={host}>{children}<div id="phone-dock" ref={setActionsEl} /></DockContext.Provider>
}

async function renderAt(entry: InitialEntry, phone = false) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  busyClient = client
  await act(async () => {
    const pages = <main><Routes>
      <Route path="/products/new" element={<NewProductPage />} />
      <Route path="/products/:id" element={<ProductDetailPage />} />
    </Routes></main>
    root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[entry]}>{phone ? <PhoneDock>{pages}</PhoneDock> : pages}</MemoryRouter></QueryClientProvider>)
  })
  await settle()
}

const tab = (step: number) => container.querySelector<HTMLButtonElement>(`[role="tab"][data-step="${step}"]`)!

// The check of taken codes is a read sent as a POST.
const writes = () => fixture.state.calls.filter(call => call.method !== 'GET' && call.path !== '/catalog/variant-codes/taken').map(call => `${call.method} ${call.path}`)
const box = (selector: string) => {
  const found = document.querySelector<HTMLInputElement>(selector)
  if (!found) throw new Error(`not found: ${selector}`)
  return found
}
const press = async (selector: string) => { act(() => { box(selector).click() }); await settle(3) }
const enterIn = async (selector: string) => { fixture.state.calls.length = 0; await pressEnter(box(selector)); await settle() }
const step = async (number: number) => { act(() => { tab(number).click() }); await settle(3) }

describe('Enter in the editor of a saved product', () => {
  beforeEach(async () => { await renderAt('/products/p1') })

  it('saves from a plain box', async () => {
    await enterIn('.product-title-field input')
    expect(writes()[0]).toBe('PATCH /products/p1')
  })

  it('searches in an attribute value list and saves nothing', async () => {
    await step(2)
    await press('.category-attribute-select-trigger')
    await enterIn('.category-attribute-dropdown-tools input')
    expect(writes()).toEqual([])
  })

  it('applies the typed value in Toplu Değiştir and saves nothing, also from its value list', async () => {
    await step(3)
    await press('.variant-bulk-edit-trigger[aria-label^="Fiyat "]')
    await press('#variant-bulk-edit-dialog .variant-filter-select-trigger')
    await enterIn('#variant-bulk-edit-dialog .variant-filter-dropdown-tools input')
    expect(writes()).toEqual([])
    setValue(box('#variant-bulk-edit-value'), '450')
    await enterIn('#variant-bulk-edit-value')
    expect(writes()).toEqual([])
    expect(document.querySelector('#variant-bulk-edit-dialog')).toBeNull()
    expect(Array.from(document.querySelectorAll<HTMLInputElement>('input[aria-label$=" satış fiyatı"]')).map(input => input.value)).toEqual(['450', '450'])
  })

  it('takes a scanned barcode or stock code without trying to save', async () => {
    await step(3)
    for (const code of ['barkod', 'stok kodu']) {
      await enterIn(`.variant-table-row input[aria-label$=" ${code}"]`)
      expect(writes()).toEqual([])
    }
  })
})

describe('Enter never publishes', () => {
  const boxInForm = () => {
    const input = document.createElement('input')
    document.querySelector('.product-publish-step')!.append(input)
    input.id = 'enter-probe'
  }

  it('neither creates nor sends a new product on its Yayınlama step', async () => {
    await renderAt({ pathname: '/products/new', state: { duplicateProductId: 'p1' } })
    setValue(box('input[aria-label$=" stok kodu"]'), 'NEW-1')
    await enterIn('.product-title-field input')
    await step(4)
    boxInForm()
    let submitted = 0
    box('#enter-probe').form!.addEventListener('submit', () => { submitted++ }, true)
    await enterIn('#enter-probe')
    expect([submitted, writes()]).toEqual([0, []])
  })

  it('creates no draft of a half-written new product from the phone keyboard, on any step', async () => {
    await renderAt('/products/new', true)
    // On a phone Taslak Olarak Kaydet is the form's first submit button until the last step.
    expect(document.querySelector('#phone-dock .product-submit-draft')).not.toBeNull()
    let submitted = 0
    box('.product-title-field input').form!.addEventListener('submit', () => { submitted++ }, true)
    setValue(box('.product-title-field input'), 'Yarım Ürün')
    for (const number of [1, 2, 3, 4]) {
      await step(number)
      await enterIn('.product-title-field input')
      expect([number, submitted, writes()]).toEqual([number, 0, []])
    }
  })

  it('does nothing in the Yayınla window', async () => {
    await act(async () => { root.render(<QueryClientProvider client={busyClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })}><MemoryRouter><main><NewProductPage editProductId="p1" publishOnly /></main></MemoryRouter></QueryClientProvider>) })
    await settle()
    boxInForm()
    let submitted = 0
    box('#enter-probe').form!.addEventListener('submit', () => { submitted++ }, true)
    await enterIn('#enter-probe')
    expect(submitted).toBe(0)
  })
})
