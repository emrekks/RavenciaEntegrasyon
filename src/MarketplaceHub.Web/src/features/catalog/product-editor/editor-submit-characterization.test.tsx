import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { settleUntilQuiet, settleWhileBusy, until } from '../../../test/render'
import { ToastStackContext, type ToastStackApi } from '../../../shared/components/toast-stack-context'

// WEB-SAYFALAR-10 (scan 2026-11-15): pins what Kaydet / Ürünü Oluştur / Taslak / Yayınla send, written against the
// one-function submit before it was split into steps (buildUpdatePayload, buildCreatePayload, runMediaStep,
// runOfferWrites, runStockStep). Every write and the product reads are recorded in order (method, path, If-Match,
// whether an Idempotency-Key went, the body; random keys and file contents left out) with every toast the save shows,
// and compared with the recorded snapshot, so the split may not move a request, a header or a message.
const fixture = vi.hoisted(() => {
  const initial = () => ({
    version: 1,
    // The colour cards' versions (loadedFamilyVersions); raised by the product write only.
    familyVersion: 1,
    title: 'Yonca Desen Elbise',
    categoryId: 'c1',
    brandId: 'b1' as string | null,
    status: 'ACTIVE',
    mediaUrls: ['https://cdn.example.com/a.jpg', 'https://cdn.example.com/b.jpg'],
    variantMedia: { v1: ['https://cdn.example.com/a.jpg'], v2: ['https://cdn.example.com/a.jpg'], v3: ['https://cdn.example.com/b.jpg'], v4: ['https://cdn.example.com/b.jpg'] } as Record<string, string[]>,
    attributes: [{ attributeId: 'a-kumas', valueId: 'k-pamuk', textValue: null, numberValue: null }] as unknown[],
    onHand: { v1: 3, v2: 5, v3: 2, v4: 0 } as Record<string, number>,
    cost: { v1: 25, v2: null, v3: 30, v4: null } as Record<string, number | null>,
    requests: 0,
    uploads: 0,
    refusePublishFor: null as string | null,
    liveTy: true,
    refusePatch: null as null | { status: number; code?: string },
    // A-6: the channel offers whose id starts with this are refused with 412 (changed meanwhile elsewhere).
    refuseOfferPrefix: null as string | null,
    // Answers the next PATCH with 412 without changing the product (a version raised by nothing the form shows).
    bumpVersionSilently: false,
    // What POST /products/p1/update-jobs answers: its refusal, or the fields that stayed behind.
    refuseUpdate: null as string | null,
    heldUpdate: null as { message: string; fields: string[] } | null,
    failUpload: false,
    // O2: values stored with more precision than a person may type (prices and costs keep four decimals, a stock may be fractional).
    precise: false,
    // A stock stored fractional (the server allows it); the form shows it as it is.
    fractionalStock: false,
    // (c) Trendyol on its own price (Özel Fiyat) stored with three decimals (631.104) on every variant.
    ownPrice631: false,
    log: [] as Array<Record<string, unknown>>,
    toasts: [] as Array<Record<string, unknown>>,
    // How long the toast of each title stays (ms), null: until it is closed.
    stays: {} as Record<string, number | null>,
    // The slot of each toast by its title: a later toast in the same slot takes its place.
    slots: {} as Record<string, string | undefined>
  })
  const state = initial()
  const statusFor = (connectionId: string, platformCode: string, offerId: string, price: number) => ({ connectionId, platformCode, platform: platformCode === 'N11' ? 'N11' : 'Trendyol', isLinked: state.liveTy && platformCode !== 'N11', isMatched: state.liveTy && platformCode !== 'N11', status: 'ACTIVE', offerId, offerVersion: 3, listPrice: price, salePrice: price, currency: 'TRY', vatRate: 20, vatInclusion: 'INCLUDED', roundingMode: 'HALF_EVEN', safetyStock: 0, offerStatus: 'ACTIVE', followsPanelPrice: true })
  const variant = (id: string, colour: string, size: string, sku: string, barcode: string) => ({
    id, version: 1, productId: 'p1', sku, barcode, modelCode: 'RYP006', optionSignature: `Renk: ${colour} | Beden: ${size}`, status: 'ACTIVE', weight: null, width: null, height: null, length: null, desi: 1,
    costPrice: state.precise && id === 'v1' ? 12.3456 : state.cost[id], onHand: state.fractionalStock && id === 'v1' ? 2.5 : state.onHand[id], available: state.onHand[id], inventoryVersion: state.onHand[id], offerId: `o-${id}`, listPrice: 100, salePrice: 90, defaultListPrice: state.precise ? 99.999 : 100, defaultSalePrice: state.precise ? 12.3456 : 90,
    currency: 'TRY', offerStatus: 'ACTIVE', priceVersion: 1, offerVersion: 3, vatRate: 20, vatInclusion: 'INCLUDED', roundingMode: null, safetyStock: 0, mediaUrls: state.variantMedia[id] ?? [], options: { Renk: colour, Beden: size }, attributes: [],
    platformStatuses: [state.ownPrice631 ? { ...statusFor('ty', 'TRENDYOL', `o-${id}`, 631.104), followsPanelPrice: false } : statusFor('ty', 'TRENDYOL', `o-${id}`, 90), statusFor('n11', 'N11', `n-${id}`, 95)]
  })
  const product = () => ({
    id: 'p1', version: state.version, title: state.title, description: '<p>Yeterince uzun bir açıklama metni burada yer alır.</p>', brandId: state.brandId, categoryId: state.categoryId, status: state.status, updatedAt: '2026-11-01T10:00:00Z',
    variants: [variant('v1', 'Siyah', 'S', 'RYP006-SY-S', '8680000000011'), variant('v2', 'Siyah', 'M', 'RYP006-SY-M', '8680000000028'), variant('v3', 'Bordo', 'S', 'RYP006-BD-S', '8680000000035'), variant('v4', 'Bordo', 'M', 'RYP006-BD-M', '8680000000042')],
    primaryImageUrl: state.mediaUrls[0] ?? null, totalStock: 10, startingPrice: 90, currency: 'TRY', modelCode: 'RYP006', activePlatforms: ['TRENDYOL'], mediaUrls: state.mediaUrls, attributes: state.attributes, familyProductIds: ['p1'],
    familyVersions: { p1: state.familyVersion },
    trendyolWebColorValueId: 'wc-siyah', warrantyMonths: 24, deliveryDays: 2, vatRate: 20, vatInclusion: 'INCLUDED', defaultListPrice: state.precise ? 99.999 : 100, defaultSalePrice: state.precise ? 12.3456 : 90
  })
  const requirement = (attributeId: string, name: string, role: 'OPTION' | 'ATTRIBUTE', values: Array<{ id: string; value: string }>, extra: { isWebColor?: boolean; isRequired?: boolean; displayOrder?: number } = {}) => ({ attributeId, isRequired: extra.isRequired ?? false, allowsCustomValue: false, displayOrder: extra.displayOrder ?? (role === 'OPTION' ? 1 : 3), role, isWebColor: extra.isWebColor ?? false, attribute: { id: attributeId, version: 1, code: name.toUpperCase(), name, dataType: 'SINGLE_SELECT', values } })
  const renk = requirement('a-renk', 'Renk', 'OPTION', [{ id: 'r-siyah', value: 'Siyah' }, { id: 'r-bordo', value: 'Bordo' }, { id: 'r-mavi', value: 'Mavi' }])
  const beden = requirement('a-beden', 'Beden', 'OPTION', [{ id: 'b-s', value: 'S' }, { id: 'b-m', value: 'M' }, { id: 'b-l', value: 'L' }], { displayOrder: 2 })
  const webColor = requirement('a-wc', 'Web Color', 'ATTRIBUTE', [{ id: 'wc-siyah', value: 'Siyah' }, { id: 'wc-bordo', value: 'Bordo' }], { isWebColor: true })
  const kumas = requirement('a-kumas', 'Kumaş', 'ATTRIBUTE', [{ id: 'k-pamuk', value: 'Pamuk' }, { id: 'k-viskon', value: 'Viskon' }], { isRequired: true })
  const requirementsFor = (categoryId: string) => categoryId === 'c2' ? [renk, webColor] : [renk, beden, webColor, kumas]
  const connections = [
    { id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağaza', externalStoreId: '930112', status: 'ACTIVE', externalWritesEnabled: true },
    { id: 'n11', platformCode: 'N11', displayName: 'N11 Mağaza', externalStoreId: '440011', status: 'ACTIVE', externalWritesEnabled: true }
  ]
  return { state, initial, product, requirementsFor, connections }
})

// The reads a save makes on its own (the product after a 412, the refetch after the save); the page's other reads
// (mappings, statuses, the taken-codes check) depend on render timing, not on the submit.
const recordedRead = (path: string) => path === '/products/p1'

// Random ids (an event id, a new row's key) are named, not pinned.
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const withoutRandomIds = (value: unknown): unknown => typeof value === 'string' ? uuid.test(value) ? '<uuid>' : value
  : Array.isArray(value) ? value.map(withoutRandomIds)
    : value && typeof value === 'object' ? Object.fromEntries(Object.entries(value).map(([key, item]) => [key, withoutRandomIds(item)]))
      : value

function bodyForLog(body: unknown) {
  if (typeof body === 'string') return withoutRandomIds(JSON.parse(body))
  if (body instanceof FormData) return Object.fromEntries([...body.entries()].map(([key, value]) => [key, typeof value === 'string' ? value : `File(${(value as File).name})`]))
  return body ?? null
}

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const { state } = fixture
  const respond = async (path: string, init?: RequestInit) => {
    if (path === '/products/publication-readiness') return (await import('../../../test/publication-readiness-answers')).everyCardReady(init)
    state.requests++
    const method = init?.method ?? 'GET'
    const headers = new Headers(init?.headers)
    if (method !== 'GET' ? !path.startsWith('/catalog/variant-codes/taken') : recordedRead(path)) {
      state.log.push({ method, path, ...(headers.get('If-Match') ? { ifMatch: headers.get('If-Match') } : {}), ...(headers.get('Idempotency-Key') ? { idempotencyKey: true } : {}), ...(init?.body !== undefined ? { body: bodyForLog(init.body) } : {}) })
    }
    const body = typeof init?.body === 'string' ? JSON.parse(init.body) as Record<string, unknown> : null
    if (path === '/products' && method === 'POST') return { ...fixture.product(), id: 'p1', status: String(body?.status ?? 'ACTIVE'), title: String(body?.title ?? '') }
    if (path === '/products/p1' && method === 'PATCH') {
      if (state.refusePatch) throw new original.ApiRequestError('Modelin başka bir rengi siz düzenlerken değişti; sayfayı yenileyip tekrar deneyin.', state.refusePatch.status, state.refusePatch.code)
      if (state.bumpVersionSilently) { state.bumpVersionSilently = false; state.version++ }
      const ifMatch = headers.get('If-Match')
      if (ifMatch !== `"v${state.version}"`) throw new original.ApiRequestError('Sürüm değişti.', 412)
      state.title = String(body?.title ?? state.title)
      if (typeof body?.categoryId === 'string') state.categoryId = body.categoryId
      for (const update of (body?.variantUpdates ?? []) as Array<{ id: string; costPrice: number | null }>) if (update.costPrice != null) state.cost[update.id] = update.costPrice
      state.version++
      state.familyVersion++
      return fixture.product()
    }
    if (path.startsWith('/inventory/') && method === 'PUT') { state.onHand[path.split('/')[2]] = Number((body as { onHand: number }).onHand); return {} }
    if (path === '/files/product-media' && method === 'POST') {
      if (state.failUpload) throw new original.ApiRequestError('Dosya yüklenemedi.', 500)
      state.uploads++
      state.version++
      return { fileAssetId: `f${state.uploads}`, version: state.version }
    }
    if (path === '/files/product-media-reconcile') {
      const request = body as { productId: string; variantId: string | null; items: Array<{ url: string }> }
      if (request.variantId) state.variantMedia[request.variantId] = (request.items ?? []).map(item => item.url)
      else state.mediaUrls = (request.items ?? []).map(item => item.url)
      state.version++
      return { version: state.version, productVersions: { p1: state.version } }
    }
    if (path === '/files/product-media-family-reorder') return { changedProductCount: 1 }
    if (path === '/products/p1') return fixture.product()
    if (path.startsWith('/catalog/categories/') && path.includes('/attribute-requirements')) return fixture.requirementsFor(path.split('/')[3])
    if (path.startsWith('/catalog/variant-codes/taken')) return { items: [] }
    if (path.startsWith('/products/p1/publication-status/')) return path.endsWith('/ty') && state.liveTy ? { actualStatus: 'LIVE', lastJobStatus: 'SUCCEEDED', profileId: null } : { actualStatus: 'UNKNOWN', lastJobStatus: null, profileId: null }
    if (path.startsWith('/products/p1/listing-profiles/') && method === 'GET') return null
    if (path.startsWith('/products/p1/listing-profiles/')) return { version: 1 }
    if (path === '/products/p1/update-jobs') {
      if (state.refuseUpdate) throw new original.ApiRequestError(state.refuseUpdate, 422, 'REQUIRED_ATTRIBUTE_MISSING')
      return { jobId: 'j-update', notices: [], skippedVariants: [], leftOutValues: null, held: state.heldUpdate }
    }
    if (path.startsWith('/products/p1/publication-jobs')) {
      if (state.refusePublishFor && (body as { connectionId?: string } | null)?.connectionId === state.refusePublishFor) throw new original.ApiRequestError('Kategori eşleşmesi eksik.', 422, 'PUBLICATION_REFUSED')
      return { jobId: `j-${(body as { connectionId?: string } | null)?.connectionId ?? 'x'}`, status: 'PENDING' }
    }
    if (path.startsWith('/publication-jobs/') || path.startsWith('/jobs/')) return { job: { id: path.split('/')[2], status: 'SUCCEEDED', lastErrorSummary: null }, variantResults: { items: [] } }
    if (method === 'POST' && path === '/channel-offers') return { id: 'x', version: 4, listPrice: 1, salePrice: 1, currency: 'TRY' }
    if (method === 'PATCH' && state.refuseOfferPrefix && path.startsWith(`/channel-offers/${state.refuseOfferPrefix}`)) throw new original.ApiRequestError('Sürüm değişti.', 412)
    if (method === 'PATCH' && path.startsWith('/channel-offers/')) return { id: path.split('/')[2], version: 4, listPrice: Number(body?.listPrice ?? 1), salePrice: Number(body?.salePrice ?? 1), currency: 'TRY' }
    if (path.startsWith('/mappings/categories?')) return fixture.connections.map(connection => ({ id: `cm-${connection.id}`, connectionId: connection.id, snapshotId: 's1', localId: state.categoryId, scopeExternalId: '', externalId: `${connection.id}-cat`, status: 'VERIFIED', verifiedAt: null, version: 1 }))
    if (path.startsWith('/mappings/categories/')) return { id: 'cm1', connectionId: 'ty', snapshotId: 's1', localId: state.categoryId, scopeExternalId: '', externalId: 'ty-cat', status: 'VERIFIED', verifiedAt: null, version: 1 }
    if (path.startsWith('/reference-data/categories?')) return { snapshotId: 's1', resourceType: 'CATEGORIES', fetchedAt: '2026-11-01T10:00:00Z', items: [{ externalId: 'ty-cat', parentExternalId: null, name: 'Elbise', path: 'Giyim > Elbise', depth: 0, isLeaf: true, isActive: true, isRequired: false, allowsCustomValue: false, allowsMultipleValues: false }, { externalId: 'n11-cat', parentExternalId: null, name: 'Elbise', path: 'Giyim > Elbise', depth: 0, isLeaf: true, isActive: true, isRequired: false, allowsCustomValue: false, allowsMultipleValues: false }] }
    if (path.startsWith('/reference-data/categories/')) return { snapshotId: 'a1', resourceType: 'CATEGORY_ATTRIBUTES', fetchedAt: '2026-11-01T10:00:00Z', items: [] }
    if (path.startsWith('/mappings/attributes?') || path.startsWith('/mappings/attribute-values?') || path.includes('/attribute-defaults')) return []
    if (path.startsWith('/mappings/conflicts') || path.startsWith('/mappings/attribute-name-hints')) return {}
    if (path.includes('/capabilities')) return []
    return null
  }
  const pages = async (path: string) => {
    state.requests++
    return {
      items: path.startsWith('/connections') ? fixture.connections
        : path.startsWith('/catalog/categories') ? [{ id: 'c1', name: 'Elbise', isLeaf: true, isActive: true, path: 'Elbise', depth: 0, version: 1 }, { id: 'c2', name: 'Bluz', isLeaf: true, isActive: true, path: 'Bluz', depth: 0, version: 1 }]
          : path.startsWith('/catalog/brands') ? [{ id: 'b1', name: 'Ravencia', isActive: true }]
            : [],
      nextCursor: null,
      hasMore: false
    }
  }
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(pages) }
})


import { NewProductPage, ProductDetailPage } from './ProductEditorPages'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

const toastStack: ToastStackApi = {
  show: input => { fixture.state.stays[input.title ?? ''] = input.durationMs ?? null; fixture.state.slots[input.title ?? ''] = input.key; fixture.state.toasts.push({ kind: input.kind, title: input.title ?? null, message: input.message, ...(input.lines?.length ? { lines: [...input.lines] } : {}) }) },
  dismiss: () => undefined,
  dismissKey: key => { fixture.state.toasts.push({ dismissed: key }) },
  dismissWhere: () => undefined
}

let container: HTMLDivElement
let root: Root
let client: QueryClient
const where = { path: '' }
function Where() { where.path = useLocation().pathname; return null }

beforeEach(() => {
  Object.assign(fixture.state, fixture.initial())
  Element.prototype.scrollIntoView = () => undefined
  let blob = 0
  URL.createObjectURL = vi.fn(() => `blob:${++blob}`)
  URL.revokeObjectURL = vi.fn()
  localStorage.clear()
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})

afterEach(() => {
  generation += 1
  act(() => root.unmount())
  container.remove()
  document.body.innerHTML = ''
})

// A test that ran out of time keeps running after the next one has started (a loaded machine). Its next wait stops it,
// so it can neither touch the next test's page and fixture nor record a snapshot under the next test's name (a loaded
// local run once wrote "create draft: Taslak Olarak Kaydet 2" that way). Each test also pins with its own `expect`.
let generation = 0
async function settle() {
  const own = generation
  await settleUntilQuiet(() => fixture.state.requests)
  if (own !== generation) throw new Error('This test ended (timed out) while it was still running.')
}

async function renderAt(path: string, state?: unknown, page?: React.ReactNode) {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () => {
    root.render(<ToastStackContext.Provider value={toastStack}><QueryClientProvider client={client}><MemoryRouter initialEntries={[{ pathname: path, state }]}><Where /><main>{page ?? <Routes>
      <Route path="/products/new" element={<NewProductPage />} />
      <Route path="/products/:id" element={<ProductDetailPage />} />
    </Routes>}</main></MemoryRouter></QueryClientProvider></ToastStackContext.Provider>)
  })
  await settle()
  // A publish card asks the send once its question has stood for a moment (use-send-check.tsx).
  if (page) await settleWhileBusy(client)
}

function need<T extends Element>(element: T | null | undefined, what: string): T {
  if (!element) throw new Error(`not found: ${what}`)
  return element
}
const q = <T extends Element = HTMLElement>(selector: string) => need(document.querySelector<T>(selector), selector)
const labelled = (text: string) => need([...container.querySelectorAll('label')].find(label => label.textContent?.startsWith(text)), `label ${text}`)
const inputOf = (text: string) => need(labelled(text).querySelector('input'), `input ${text}`)
const titleInput = () => q<HTMLInputElement>('.product-title-field input')

function setValue(input: HTMLInputElement | HTMLTextAreaElement, value: string) {
  const proto = input instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype
  const setter = Object.getOwnPropertyDescriptor(proto, 'value')!.set!
  act(() => { setter.call(input, value); input.dispatchEvent(new Event('input', { bubbles: true })) })
}
async function click(element: Element) { await act(async () => { (element as HTMLElement).click() }) }
async function submit(intent: 'save' | 'create' | 'draft') {
  const button = q<HTMLButtonElement>(`button[data-submit-intent="${intent}"]`)
  // Only what this press sends and says is pinned, not what opening the page did.
  fixture.state.log.length = 0
  fixture.state.toasts.length = 0
  await act(async () => { button.form!.requestSubmit(button) })
  await settle()
}
function pickFiles(names: string[]) {
  const input = q<HTMLInputElement>('input[aria-label="Ürün görsellerini dosya olarak seç"]')
  const files = names.map(name => new File([new Uint8Array(10)], name, { type: 'image/jpeg' }))
  Object.defineProperty(input, 'files', { value: files, configurable: true })
  act(() => { input.dispatchEvent(new Event('change', { bubbles: true })) })
}
async function fillRows(prefix: string) {
  const rows = [...document.querySelectorAll<HTMLInputElement>('input[aria-label$=" stok kodu"]')]
  rows.forEach((input, index) => {
    const label = input.getAttribute('aria-label')!.replace(/ stok kodu$/, '')
    setValue(input, `${prefix}-${index + 1}`)
    const barcode = document.querySelector<HTMLInputElement>(`input[aria-label="${label} barkod"]`)
    if (barcode) setValue(barcode, `${prefix}B${index + 1}`)
  })
  await settle()
}

// What the press did: the requests in order, the toasts in order, the page it ended on and whether the form is clean.
function outcome() {
  const unload = new Event('beforeunload', { cancelable: true })
  window.dispatchEvent(unload)
  return {
    requests: fixture.state.log,
    toasts: fixture.state.toasts,
    path: where.path,
    dirty: unload.defaultPrevented,
    stale: Boolean(document.querySelector('.product-stale-banner'))
  }
}

describe('what a save sends and says (characterization, WEB-SAYFALAR-10)', () => {
  it('create draft: a new card with required fields missing is kept as a draft', async ({ expect }) => {
    await renderAt('/products/new')
    setValue(titleInput(), 'Taslak Ürün')
    setValue(inputOf('Stok Kodu'), 'DRAFT-1')
    await settle()
    await submit('create')
    expect(outcome()).toMatchSnapshot()
  })

  it('create draft: Taslak Olarak Kaydet', async ({ expect }) => {
    await renderAt('/products/new')
    setValue(titleInput(), 'Açık Taslak')
    setValue(inputOf('Stok Kodu'), 'DRAFT-2')
    await settle()
    await submit('draft')
    expect(outcome()).toMatchSnapshot()
  })

  it('create draft: Taslak Olarak Kaydet without a stock code is refused before any write', async ({ expect }) => {
    await renderAt('/products/new')
    setValue(titleInput(), 'Açık Taslak')
    await settle()
    await submit('draft')
    expect(outcome()).toMatchSnapshot()
  })

  it('create active: a copy of a product with its codes changed', async ({ expect }) => {
    await renderAt('/products/new', { duplicateProductId: 'p1' })
    setValue(titleInput(), 'Kopya Ürün')
    await fillRows('KOPYA')
    await submit('create')
    expect(outcome()).toMatchSnapshot()
  })

  it('update: a title change', async ({ expect }) => {
    await renderAt('/products/p1')
    setValue(titleInput(), 'Yonca Desen Elbise Yeni')
    await settle()
    await submit('save')
    expect(outcome()).toMatchSnapshot()
  })

  // Write-flow review (20 Dec 2026): Kaydet pressed twice before the first press's state is drawn (a double click, Enter twice).
  async function submitTwice(intent: 'save' | 'create') {
    const button = q<HTMLButtonElement>(`button[data-submit-intent="${intent}"]`)
    fixture.state.log.length = 0
    await act(async () => { button.form!.requestSubmit(button); button.form!.requestSubmit(button) })
    await settle()
    return fixture.state.log.filter(entry => entry.method !== 'GET')
  }

  it('update: Kaydet pressed twice at once saves once', async ({ expect }) => {
    await renderAt('/products/p1')
    setValue(titleInput(), 'Yonca Desen Elbise Yeni')
    await settle()
    const writes = await submitTwice('save')
    expect(writes.filter(entry => entry.method === 'PATCH' && entry.path === '/products/p1')).toHaveLength(1)
    expect(fixture.state.title).toBe('Yonca Desen Elbise Yeni')
  })

  it('create: Ürünü Oluştur pressed twice at once creates once', async ({ expect }) => {
    await renderAt('/products/new', { duplicateProductId: 'p1' })
    setValue(titleInput(), 'Kopya Ürün')
    await fillRows('IKIZ')
    const writes = await submitTwice('create')
    expect(writes.filter(entry => entry.method === 'POST' && entry.path === '/products')).toHaveLength(1)
  })

  it('update with a media change: two new files', async ({ expect }) => {
    await renderAt('/products/p1')
    pickFiles(['yeni-1.jpg', 'yeni-2.jpg'])
    await settle()
    await submit('save')
    expect(outcome()).toMatchSnapshot()
  })

  it('update with a media change whose upload fails: the card is saved, the pictures are not', async ({ expect }) => {
    await renderAt('/products/p1')
    setValue(titleInput(), 'Yeni Ad')
    pickFiles(['yeni-1.jpg'])
    await settle()
    fixture.state.failUpload = true
    await submit('save')
    expect(outcome()).toMatchSnapshot()
  })

  it('update with channel prices: Trendyol switched to its own price', async ({ expect }) => {
    await renderAt('/products/p1')
    await click(q('button.marketplace-pricing-open'))
    await settle()
    await click(q('input[aria-label="Trendyol Mağaza için özel fiyat"]'))
    await settle()
    const inputs = [...document.querySelectorAll<HTMLInputElement>('fieldset[aria-label="Trendyol Mağaza pazaryeri fiyatlandırması"] input[inputmode="decimal"]')]
    expect(inputs).toHaveLength(2)
    setValue(inputs[0], '130')
    setValue(inputs[1], '111')
    await settle()
    // The Özel Fiyat window (29 Nov 2026) keeps the edits on Uygula: the request below is the same golden payload the
    // inline cards sent (the snapshot is unchanged).
    await click(need([...document.querySelectorAll<HTMLButtonElement>('.channel-pricing-modal button')].find(button => button.textContent === 'Uygula'), 'Uygula'))
    await settle()
    expect(document.querySelector('.channel-pricing-modal')).toBeNull()
    await submit('save')
    // Özel Fiyat keeps the marketplace's own price (owner, 18 Nov 2026) and Kaydet is what stores it (L41-1, L100-1: the
    // snapshot once pinned a save that dropped the amounts and still said saved).
    const offerWrites = fixture.state.log.filter(entry => JSON.stringify(entry).includes('/channel-offers') && !JSON.stringify(entry).includes('panel-price-follow'))
    expect(offerWrites.length).toBeGreaterThan(0)
    for (const write of offerWrites) expect(JSON.stringify(write)).toMatch(/"listPrice":130,"salePrice":111,"followsPanelPrice":false/)
    expect(outcome()).toMatchSnapshot()
  })

  // B1 (23 Nov 2026): the editor's number boxes were type="number"; a tr-TR browser gave "1.250" as 1.25. Each is now a
  // Turkish text box: what is typed is what the request carries, or the save is refused.
  const sentBodies = () => JSON.stringify(fixture.state.log)
  async function confirmJump() {
    const confirm = [...document.querySelectorAll<HTMLButtonElement>('.price-jump-confirm-modal button')].find(button => button.textContent === 'Onayla ve Kaydet')
    expect(confirm, 'price-jump confirmation').toBeDefined()
    await click(confirm!)
    await settle()
  }
  it('sends "1.250" typed in the variant table as 1250, after naming the jump', async ({ expect }) => {
    await renderAt('/products/p1')
    for (const [box, typed] of [['satış fiyatı', '1.200'], ['liste fiyatı', '1.250'], ['maliyeti', '1.000,50'], ['stok', '1.000']]) {
      const input = q<HTMLInputElement>(`input[aria-label="Renk:Siyah_Beden:S ${box}"]`)
      expect(input.type).toBe('text')
      setValue(input, typed)
    }
    await settle()
    await submit('save')
    expect(document.querySelector('.price-jump-confirm-modal')?.textContent).toContain('Üç Katından Fazla Artıyor: 90,00 → 1.200,00')
    expect(fixture.state.log.filter(entry => entry.method !== 'GET')).toEqual([])
    await confirmJump()
    expect(sentBodies()).toContain('"defaultSalePrice":1200')
    expect(sentBodies()).toContain('"defaultListPrice":1250')
    expect(sentBodies()).toContain('"costPrice":1000.5')
    expect(sentBodies()).toContain('"onHand":1000')
    expect(sentBodies()).not.toMatch(/:1\.2[05]?[,}]/)
  })
  it.each(['1.25', '1,250', '1250.50'])('refuses "%s" typed in the variant table and sends no price', async typed => {
    await renderAt('/products/p1')
    setValue(q<HTMLInputElement>('input[aria-label="Renk:Siyah_Beden:S satış fiyatı"]'), typed)
    await settle()
    expect(q<HTMLInputElement>('input[aria-label="Renk:Siyah_Beden:S satış fiyatı"]').getAttribute('aria-invalid')).toBe('true')
    await submit('save')
    expect(fixture.state.log.filter(entry => entry.method !== 'GET')).toEqual([])
  })

  // O2: a value stored with four decimals (99.999, 12.3456) is shown as held and an untouched save sends exactly what it
  // sent before this branch: the stored numbers, nothing refused, no extra request.
  it('saves an untouched record holding four-decimal prices and cost as it was', async ({ expect }) => {
    const untouchedSave = async (precise: boolean) => {
      fixture.state.precise = precise
      await renderAt('/products/p1')
      setValue(titleInput(), 'Yeni Ad')
      await settle()
      await submit('save')
      const log = JSON.parse(JSON.stringify(fixture.state.log)) as Array<Record<string, unknown>>
      act(() => root.unmount()); container.remove(); document.body.innerHTML = ''; localStorage.clear(); container = document.createElement('div'); document.body.append(container); root = createRoot(container)
      Object.assign(fixture.state, fixture.initial())
      return log
    }
    const plain = await untouchedSave(false)
    const precise = await untouchedSave(true)
    expect(precise.map(entry => [entry.method, entry.path])).toEqual(plain.map(entry => [entry.method, entry.path]))
    const replaced = JSON.stringify(plain).split('"defaultListPrice":100,').join('"defaultListPrice":99.999,').split('"defaultSalePrice":90,').join('"defaultSalePrice":12.3456,')
    expect(JSON.stringify(precise)).toBe(replaced)
  })

  it('saves an untouched record holding a fractional stock, sending no stock', async ({ expect }) => {
    fixture.state.fractionalStock = true
    await renderAt('/products/p1')
    expect(q<HTMLInputElement>('input[aria-label="Renk:Siyah_Beden:S stok"]').value).toBe('2,5')
    setValue(titleInput(), 'Yeni Ad')
    await settle()
    await submit('save')
    const writes = fixture.state.log.filter(entry => entry.method !== 'GET')
    expect(writes.map(entry => [entry.method, entry.path])).toEqual([['PATCH', '/products/p1']])
    expect(JSON.stringify(writes)).not.toContain('onHand')
  })

  // O1: "1.25" in an Özel Fiyat card let a plain Kaydet save the product and store the choice without a price. Now no
  // request goes out at all, and the reason names the marketplace.
  it.each(['1.25', '1,250'])('sends nothing when an Özel Fiyat card holds "%s"', async typed => {
    await renderAt('/products/p1')
    await click(q('button.marketplace-pricing-open'))
    await settle()
    await click(q('input[aria-label="Trendyol Mağaza için özel fiyat"]'))
    await settle()
    const inputs = [...document.querySelectorAll<HTMLInputElement>('fieldset[aria-label="Trendyol Mağaza pazaryeri fiyatlandırması"] input[inputmode="decimal"]')]
    setValue(inputs[0], typed)
    setValue(inputs[1], '120')
    await settle()
    // (b) review 23 Nov: the box itself is marked, with what to type under the card.
    expect(inputs.map(input => input.getAttribute('aria-invalid'))).toEqual(['true', 'false'])
    expect(q('fieldset[aria-label="Trendyol Mağaza pazaryeri fiyatlandırması"] .product-field-error').textContent).toContain('1.250,50 biçiminde yazın')
    await submit('save')
    expect(fixture.state.log.filter(entry => entry.method !== 'GET')).toEqual([])
    expect(JSON.stringify(fixture.state.toasts)).toContain('Trendyol Mağaza Özel Fiyat: Fiyat okunamadı')
  })

  // (b) review 23 Nov: an Özel Fiyat card whose sale price the owner emptied stops the save before any request.
  it('sends nothing when the sale price of an Özel Fiyat card was emptied', async ({ expect }) => {
    fixture.state.ownPrice631 = true
    await renderAt('/products/p1')
    await click(q('button.marketplace-pricing-open'))
    await settle()
    await settle()
    const inputs = [...document.querySelectorAll<HTMLInputElement>('fieldset[aria-label="Trendyol Mağaza pazaryeri fiyatlandırması"] input[inputmode="decimal"]')]
    setValue(inputs[1], '')
    await settle()
    expect(inputs[1].getAttribute('aria-invalid')).toBe('true')
    await submit('save')
    expect(fixture.state.log.filter(entry => entry.method !== 'GET')).toEqual([])
    expect(JSON.stringify(fixture.state.toasts)).toContain("Trendyol Mağaza Özel Fiyat: Tutar yazın ya da Özel Fiyat'ı kapatın.")
  })

  // (c) review 23 Nov: an Özel Fiyat price stored with three decimals (631.104) counted as changed, so an untouched
  // Kaydet wrote it to the marketplace. Untouched, it is compared by the rule it is shown with: no offer request.
  it('sends no offer request for an untouched Özel Fiyat price stored with three decimals (631.104)', async ({ expect }) => {
    fixture.state.ownPrice631 = true
    await renderAt('/products/p1')
    await click(q('button.marketplace-pricing-open'))
    await settle()
    await settle()
    setValue(titleInput(), 'Yeni Ad')
    await settle()
    await submit('save')
    const writes = fixture.state.log.filter(entry => entry.method !== 'GET')
    expect(writes.map(entry => [entry.method, entry.path])).toEqual([['PATCH', '/products/p1']])
    expect(fixture.state.toasts.filter(toast => toast.kind === 'error')).toEqual([])
    const inputs = [...document.querySelectorAll<HTMLInputElement>('fieldset[aria-label="Trendyol Mağaza pazaryeri fiyatlandırması"] input:not([type="checkbox"])')]
    expect(inputs.map(input => input.value)).toEqual(['631,104', '631,104'])
  })

  // ORTA-3 (review 23 Nov): "12.5" in a Desi Hesapla measure gave desi 0 and a silent desi 1 on Kaydet, and İptal kept
  // what was typed. Now the measure is marked, Uygula stays off, and İptal leaves the form as it was.
  it('marks an unreadable calculator measure, keeps Uygula off and takes it back on İptal', async ({ expect }) => {
    await renderAt('/products/p1')
    const desiBefore = inputOf('Desi').value
    await click(need([...document.querySelectorAll<HTMLButtonElement>('.desi-inline-control button')].find(button => button.textContent === 'Hesapla'), 'Hesapla'))
    const measure = (label: string) => need([...document.querySelectorAll<HTMLLabelElement>('.desi-calculator-grid label')].find(item => item.textContent?.startsWith(label))?.querySelector('input'), label)
    setValue(measure('En'), '12.5')
    setValue(measure('Boy'), '10')
    setValue(measure('Yükseklik'), '20')
    await settle()
    expect(measure('En').getAttribute('aria-invalid')).toBe('true')
    const footButton = (text: string) => need([...document.querySelectorAll<HTMLButtonElement>('.desi-calculator-modal button')].find(button => button.textContent === text), text)
    expect(footButton('Uygula').disabled).toBe(true)
    expect(document.querySelector('.desi-calculator-modal [role="alert"]')?.textContent).toContain('12,5 biçiminde yazın')
    await click(footButton('İptal'))
    await click(need([...document.querySelectorAll<HTMLButtonElement>('.desi-inline-control button')].find(button => button.textContent === 'Hesapla'), 'Hesapla'))
    expect(measure('En').value).toBe('')
    expect(inputOf('Desi').value).toBe(desiBefore)
  })

  it('update with a stock and cost change', async ({ expect }) => {
    await renderAt('/products/p1')
    setValue(q<HTMLInputElement>('input[aria-label="Renk:Siyah_Beden:S stok"]'), '9')
    setValue(q<HTMLInputElement>('input[aria-label="Renk:Siyah_Beden:S maliyeti"]'), '40')
    await settle()
    await submit('save')
    expect(outcome()).toMatchSnapshot()
  })

  it('stale version: a newer version with other changes refuses the save (412)', async ({ expect }) => {
    await renderAt('/products/p1')
    setValue(titleInput(), 'Benim Değişikliğim')
    await settle()
    fixture.state.title = 'Başka Sekmede Değişti'
    fixture.state.version++
    await act(async () => { await client.invalidateQueries({ queryKey: ['product', 'p1'] }) })
    await settle()
    await submit('save')
    expect(outcome()).toMatchSnapshot()
  })

  it('stale version: a version raised by nothing the form shows is retried once (412 then the latest version)', async ({ expect }) => {
    await renderAt('/products/p1')
    setValue(titleInput(), 'Benim Değişikliğim')
    await settle()
    fixture.state.bumpVersionSilently = true
    await submit('save')
    expect(outcome()).toMatchSnapshot()
  })

  it('family conflict: another colour card changed meanwhile (409 FAMILY_CHANGED)', async ({ expect }) => {
    await renderAt('/products/p1')
    setValue(titleInput(), 'Yeni Ad')
    await settle()
    fixture.state.refusePatch = { status: 409, code: 'FAMILY_CHANGED' }
    await submit('save')
    expect(outcome()).toMatchSnapshot()
  })

  it('an active card with a required field emptied stops before any write', async ({ expect }) => {
    await renderAt('/products/p1')
    setValue(inputOf('Liste Fiyatı'), '0')
    await settle()
    await submit('save')
    expect(outcome()).toMatchSnapshot()
  })

  it('publish: two marketplaces, one refused, with the offer writes', async ({ expect }) => {
    fixture.state.refusePublishFor = 'n11'
    fixture.state.liveTy = false
    await renderAt('/products/p1', undefined, <NewProductPage editProductId="p1" publishOnly />)
    for (const head of [...document.querySelectorAll<HTMLButtonElement>('button.publish-platform-card-head')]) if (!head.disabled) await click(head)
    await settle()
    const publish = q<HTMLButtonElement>('.publish-selection-footer button[type="submit"]')
    fixture.state.log.length = 0
    fixture.state.toasts.length = 0
    await click(publish)
    await settle()
    expect(outcome()).toMatchSnapshot()
  })

  // A-6 (scan 25 Nov 2026): one refused offer write stopped every later write and every send, and said nothing of it.
  it('publish: an N11 offer refused with 412 sends Trendyol and names N11 as not sent', async ({ expect }) => {
    fixture.state.liveTy = false
    fixture.state.refuseOfferPrefix = 'n-'
    await renderAt('/products/p1', undefined, <NewProductPage editProductId="p1" publishOnly />)
    for (const head of [...document.querySelectorAll<HTMLButtonElement>('button.publish-platform-card-head')]) if (!head.disabled) await click(head)
    await settle()
    const publish = q<HTMLButtonElement>('.publish-selection-footer button[type="submit"]')
    fixture.state.log.length = 0
    fixture.state.toasts.length = 0
    await click(publish)
    await settle()
    const requests = fixture.state.log as Array<{ method: string; path: string; ifMatch?: string; body?: { connectionId?: string } }>
    // Every offer is tried (none stops the others), each at its loaded version.
    expect(requests.filter(request => request.path.startsWith('/channel-offers/')).map(request => [request.path, request.ifMatch])).toEqual(['o-v1', 'n-v1', 'o-v2', 'n-v2', 'o-v3', 'n-v3', 'o-v4', 'n-v4'].map(id => [`/channel-offers/${id}`, '"v3"']))
    expect(requests.filter(request => request.path === '/products/p1/publication-jobs').map(request => request.body?.connectionId)).toEqual(['ty'])
    expect(requests.some(request => request.path === '/products/p1/listing-profiles/n11')).toBe(false)
    const result = fixture.state.toasts.find(toast => Array.isArray(toast.lines) && (toast.lines as string[]).some(line => line.startsWith('N11: fiyat yazılamadığı')))
    expect(result, JSON.stringify(fixture.state.toasts)).toMatchObject({ kind: 'warning' })
    expect((result!.lines as string[]).find(line => line.startsWith('N11:'))).toBe('N11: fiyat yazılamadığı için bu platforma gönderilmedi. RYP006-SY-S: N11 fiyatı bu form açıkken başka bir işlemle değişti; fiyat yazılmadı. Sayfayı yenileyip tekrar deneyin. RYP006-SY-M: N11 fiyatı bu form açıkken başka bir işlemle değişti; fiyat yazılmadı. Sayfayı yenileyip tekrar deneyin. RYP006-BD-S: N11 fiyatı bu form açıkken başka bir işlemle değişti; fiyat yazılmadı. Sayfayı yenileyip tekrar deneyin. RYP006-BD-M: N11 fiyatı bu form açıkken başka bir işlemle değişti; fiyat yazılmadı. Sayfayı yenileyip tekrar deneyin.')
    expect((result!.lines as string[]).some(line => line.startsWith('Trendyol:'))).toBe(true)
  })
})

describe('a marketplace price waiting for Kaydet', () => {
  // Review of L41-1: a variant price waiting from Toplu Düzenle outlived the switch turned off after it, so Kaydet wrote it and
  // turned Özel Fiyat back on.
  const button = (label: string, within = 'body') => need([...document.querySelectorAll<HTMLButtonElement>(`${within} button`)].find(item => item.textContent?.trim() === label), label)
  const pricePatches = () => fixture.state.log.filter(entry => entry.method === 'PATCH' && String(entry.path).startsWith('/channel-offers/'))
  const choiceWrites = () => fixture.state.log.filter(entry => entry.path === '/channel-offers/panel-price-follow')
  async function stageVariantPrice(price: string, cells = Infinity) {
    await click(button('Toplu Düzenle'))
    await settle()
    // The window's code loads on its first open.
    await until(() => document.querySelector('.rr-qe-modal button[aria-label^="Düzenlenen Değer"]'), 'the window', 3000)
    await click(q('.rr-qe-modal button[aria-label^="Düzenlenen Değer"]'))
    await click(need([...document.querySelectorAll<HTMLElement>('[role="option"]')].find(option => option.textContent?.startsWith('Trendyol')), 'Trendyol option'))
    const toggle = q<HTMLInputElement>('.rr-qe-modal input[role="switch"]')
    if (!toggle.checked) await click(toggle)
    const prices = [...document.querySelectorAll<HTMLInputElement>('.rr-qe-modal input')].filter(input => / Trendyol.* satış fiyatı$/u.test(input.getAttribute('aria-label') ?? ''))
    need(prices[0], 'price cell')
    for (const cell of prices.slice(0, cells)) setValue(cell, price)
    await click(button('Varyantlara Uygula'))
    await until(() => !document.querySelector('.rr-qe-modal'), 'the window to close', 1500).catch(() => { throw new Error(document.querySelector('.rr-qe-modal')?.textContent ?? '') })
    await settle()
    expect(JSON.stringify(fixture.state.toasts)).toContain('Pazaryeri Fiyatları Hazırlandı')
  }
  const ownPriceSwitch = 'input[aria-label="Trendyol Mağaza için özel fiyat"]'

  it('a variant price waiting for Kaydet goes with the Özel Fiyat switched off after it', async ({ expect }) => {
    await renderAt('/products/p1')
    await stageVariantPrice('80')
    await click(q('button.marketplace-pricing-open')); await settle()
    await click(q(ownPriceSwitch)); await click(button('Uygula', '.channel-pricing-modal')); await settle()
    await submit('save')
    expect(pricePatches()).toEqual([])
    expect(JSON.stringify(fixture.state.log)).not.toContain('"followsPanelPrice":false')
  })

  it('Vazgeç after the switch off keeps the waiting variant price, and Kaydet writes it', async ({ expect }) => {
    await renderAt('/products/p1')
    await stageVariantPrice('80')
    await click(q('button.marketplace-pricing-open')); await settle()
    await click(q(ownPriceSwitch)); await click(button('Vazgeç', '.channel-pricing-modal')); await settle()
    await submit('save')
    expect(pricePatches().map(entry => (entry.body as { salePrice: number; followsPanelPrice: boolean })).map(body => [body.salePrice, body.followsPanelPrice])).toEqual(Array(4).fill([80, false]))
  })

  it('Hızlı Güncelle that sends no price writes none; the typed own price stays unsaved in the form and Kaydet stores it', async ({ expect }) => {
    await renderAt('/products/p1')
    await act(async () => { client.setQueryData(['settings', 'platform-update'], { version: 1, settings: { fields: ['TITLE'], openGroups: ['product'], connectionIds: ['ty'] } }) })
    await stageVariantPrice('80')
    fixture.state.log.length = 0
    await click(q('button[aria-label="Hızlı Güncelle"]')); await settle()
    expect(fixture.state.log.length).toBeGreaterThan(0)
    expect(pricePatches()).toEqual([])
    expect(choiceWrites()).toEqual([])
    expect(JSON.stringify(fixture.state.toasts)).toContain('yazdığınız özel fiyat kaydedilmedi')
    const leave = new Event('beforeunload', { cancelable: true })
    window.dispatchEvent(leave)
    expect(leave.defaultPrevented).toBe(true)
    await submit('save')
    // The choice goes with each price, never on its own.
    expect(pricePatches().map(entry => entry.body)).toMatchObject(Array(4).fill({ salePrice: 80, followsPanelPrice: false }))
    expect(choiceWrites()).toEqual([])
  })

  it('a saved draft stores neither the typed own price nor its Özel Fiyat choice', async ({ expect }) => {
    fixture.state.status = 'DRAFT'
    await renderAt('/products/p1')
    await stageVariantPrice('80')
    await submit('draft')
    expect(fixture.state.log.length).toBeGreaterThan(0)
    expect(pricePatches()).toEqual([])
    expect(choiceWrites()).toEqual([])
    expect(JSON.stringify(fixture.state.toasts)).toContain('Pazaryerlerine Özel Fiyat kaydedilmedi')
  })

  // Owner, 23 Dec 2026 ("Tutar Zorunlu Olsun"): the old price of the variants left without an amount is not taken for them.
  it('Kaydet stops while a store switched on in Toplu Düzenle has an amount for some variants only', async ({ expect }) => {
    await renderAt('/products/p1')
    await stageVariantPrice('80', 1)
    fixture.state.log.length = 0
    await submit('save')
    expect(fixture.state.log.filter(entry => entry.method !== 'GET')).toEqual([])
    expect(JSON.stringify(fixture.state.toasts)).toContain(amountMissing)
  })
})

const amountMissing = "Trendyol Mağaza Özel Fiyat: Tutar yazın ya da Özel Fiyat'ı kapatın."

// Owner, 23 Dec 2026 ("Tutar Zorunlu Olsun"): Özel Fiyat on without an amount is a half-made choice; the old price of the store
// used to become its own price unseen. Every save waits for the amount; a draft keeps neither and says so.
describe('Özel Fiyat switched on without its amount', () => {
  const card = 'fieldset[aria-label="Trendyol Mağaza pazaryeri fiyatlandırması"]'
  const toggle = 'input[aria-label="Trendyol Mağaza için özel fiyat"]'
  const press = (label: string) => click(need([...document.querySelectorAll<HTMLButtonElement>('.channel-pricing-modal button')].find(item => item.textContent?.trim() === label), label))
  const marks = () => [...document.querySelectorAll<HTMLInputElement>(`${card} input[inputmode="decimal"]`)].map(input => input.getAttribute('aria-invalid'))
  const writes = () => fixture.state.log.filter(entry => entry.method !== 'GET')
  const line = () => document.querySelector('.marketplace-pricing-openrow + .product-field-error')?.textContent ?? ''
  async function switchOnEmpty() {
    await renderAt('/products/p1')
    await act(async () => { client.setQueryData(['settings', 'platform-update'], { version: 1, settings: { fields: ['TITLE'], openGroups: ['product'], connectionIds: ['ty'] } }) })
    await click(q('button.marketplace-pricing-open')); await settle()
    await click(q(toggle)); await press('Uygula'); await settle()
    fixture.state.log.length = 0
  }

  it('Taslak Olarak Kaydet goes through, stores no choice and says the Özel Fiyat was not kept', async ({ expect }) => {
    fixture.state.status = 'DRAFT'
    await switchOnEmpty()
    await submit('draft'); await settle()
    expect(writes().length).toBeGreaterThan(0)
    expect(JSON.stringify(writes())).not.toContain('channel-offers')
    expect(JSON.stringify(fixture.state.toasts)).toContain('Pazaryerlerine Özel Fiyat kaydedilmedi')
    expect(JSON.stringify(fixture.state.toasts)).not.toContain(amountMissing)
  })

  for (const [name, status, save] of [
    ['Kaydet', 'ACTIVE', () => submit('save')],
    ['Kaydet on a draft going on sale', 'DRAFT', () => submit('save')],
    ['Hızlı Güncelle', 'ACTIVE', () => click(q('button[aria-label="Hızlı Güncelle"]'))]
  ] as const) it(`${name} sends nothing, opens the window on the marked boxes and says to type the amount`, async ({ expect }) => {
    fixture.state.status = status
    await switchOnEmpty()
    expect(line()).toBe('')
    await save(); await settle()
    expect(writes()).toEqual([])
    expect(JSON.stringify(fixture.state.toasts)).toContain(amountMissing)
    expect(line()).toBe(amountMissing)
    expect(marks()).toEqual(['true', 'true'])
    expect(q(`${card} .product-field-error`).textContent).toBe("Tutar yazın ya da Özel Fiyat'ı kapatın.")
  })

  it('switching it off again asks for no amount and Kaydet goes through', async ({ expect }) => {
    await switchOnEmpty()
    await submit('save')
    await click(q(toggle)); await press('Uygula'); await settle()
    expect(line()).toBe('')
    setValue(titleInput(), 'Yeni Ad'); await settle()
    await submit('save')
    expect(writes().map(entry => [entry.method, entry.path])).toEqual([['PATCH', '/products/p1']])
  })

  it('a price the store already keeps as its own is not asked again', async ({ expect }) => {
    fixture.state.ownPrice631 = true
    await renderAt('/products/p1')
    setValue(titleInput(), 'Yeni Ad'); await settle()
    await submit('save')
    expect(writes().map(entry => [entry.method, entry.path])).toEqual([['PATCH', '/products/p1']])
  })
})

describe('a publication one store refused', () => {
  // What was not sent stays on screen when the other store's jobs end: their result has a slot of its own.
  it('publish: the N11 refusal stays named beside the result of the Trendyol send', async ({ expect }) => {
    fixture.state.liveTy = false
    fixture.state.refusePublishFor = 'n11'
    await renderAt('/products/p1', undefined, <NewProductPage editProductId="p1" publishOnly />)
    for (const head of [...document.querySelectorAll<HTMLButtonElement>('button.publish-platform-card-head')]) if (!head.disabled) await click(head)
    await settle()
    fixture.state.toasts.length = 0
    fixture.state.slots = {}
    await click(q<HTMLButtonElement>('.publish-selection-footer button[type="submit"]'))
    await until(() => fixture.state.toasts.some(toast => toast.title === 'Trendyol’a Aktarıldı'), 'the result of the Trendyol send')
    const partial = fixture.state.toasts.find(toast => toast.title === 'Yayın Kısmen Başlatıldı')
    expect(partial).toMatchObject({ kind: 'warning' })
    expect((partial!.lines as string[]).join(' ')).toContain('N11: gönderilmedi — Kategori eşleşmesi eksik.')
    expect(fixture.state.stays['Yayın Kısmen Başlatıldı']).toBeNull()
    expect(fixture.state.slots['Trendyol’a Aktarıldı']).toBe(`${fixture.state.slots['Yayın Kısmen Başlatıldı']}-result`)
  })
})

// Owner, 23 Dec 2026: an empty required attribute stops only what needs it; the change is saved and the attribute named.
describe('a card on sale with an empty required attribute', () => {
  const toasts = () => JSON.stringify(fixture.state.toasts)
  const sent = () => fixture.state.log.filter(entry => entry.method !== 'GET').map(entry => `${String(entry.method)} ${String(entry.path)}`)
  const updateJobs = 'POST /products/p1/update-jobs'
  const priceJobs = 'POST /products/p1/connections/ty/price-inventory-sync-jobs'
  async function quickUpdate(fields: string[], attributes: unknown[] = [], before?: () => Promise<void>) {
    fixture.state.attributes = attributes
    await renderAt('/products/p1')
    await before?.()
    await act(async () => { client.setQueryData(['settings', 'platform-update'], { version: 1, settings: { fields, openGroups: ['product'], connectionIds: ['ty'] } }) })
    setValue(titleInput(), 'Yonca Desen Midi Elbise')
    fixture.state.log.length = 0
    fixture.state.toasts.length = 0
    await click(q('button[aria-label="Hızlı Güncelle"]')); await settle()
  }

  // N1: the server refuses that send for its Web Color after the product is saved; price and stock alone ask nothing of the card.
  it.each([['TITLE', false], ['PRICE', true]])('Hızlı Güncelle of %s to Trendyol without its manual Web Color writes the product: %s', async (field, saves) => {
    await quickUpdate([field], undefined, async () => { await click(q('.attribute-builder-web-color-manual button')); await click(q('[role="option"]')) })
    expect([sent().includes('PATCH /products/p1'), toasts().includes('Manuel Web Color aktarımı için')]).toEqual([saves, !saves])
  })

  it('Kaydet saves the title and names the attribute, beside its field too', async ({ expect }) => {
    fixture.state.attributes = []
    await renderAt('/products/p1')
    // A row of its own under the control; the list then keeps that row in every field (the controls stay on one line).
    const field = q('[data-attribute-id="a-kumas"]')
    expect(field.lastElementChild?.textContent).toBe('Zorunlu ve boş')
    expect(field.querySelector('.category-attribute-field-head')!.textContent).not.toContain('Zorunlu ve boş')
    expect(field.parentElement!.classList.contains('has-missing')).toBe(true)
    setValue(titleInput(), 'Yonca Desen Midi Elbise')
    await submit('save')
    expect(sent()).toContain('PATCH /products/p1')
    expect(fixture.state.toasts.at(-1)).toMatchObject({ kind: 'warning', title: 'Ürün Kaydedildi' })
    expect(fixture.state.stays['Ürün Kaydedildi']).toBe(12_000)
    expect(toasts()).toContain('Kumaş zorunlu ve boş.')
  })

  it('Hızlı Güncelle saves and sends', async ({ expect }) => {
    await quickUpdate(['TITLE'])
    expect(sent()).toEqual(expect.arrayContaining(['PATCH /products/p1', updateJobs]))
    expect(toasts()).toContain('Kumaş zorunlu ve boş.')
  })

  it('the price still goes when the store refuses the product information for it', async ({ expect }) => {
    fixture.state.refuseUpdate = 'Trendyol bu değişikliği ürünün bütün bilgileriyle alır; Kumaş zorunlu ve boş olduğu için gönderilmedi.'
    await quickUpdate(['TITLE', 'PRICE'])
    expect(sent()).toEqual(expect.arrayContaining([updateJobs, priceJobs]))
    expect(toasts()).toContain('Kumaş zorunlu ve boş olduğu için gönderilmedi')
    expect(toasts()).toContain('Aktarım Kısmen Başladı')
    expect(toasts()).not.toContain('ürün adı gönderiliyor')
    // The refusal must be read: the hint beside it does not make the toast close by itself.
    expect(fixture.state.stays['Aktarım Kısmen Başladı']).toBeNull()
  })

  it('names the picked fields that stayed behind and calls the rest by what went', async ({ expect }) => {
    fixture.state.heldUpdate = { message: 'Kategori Özellikleri gönderilmedi, Kumaş zorunlu ve boş olduğu için liste tamamlanmıyor. Seçilen öteki bilgiler gidiyor.', fields: ['ATTRIBUTES'] }
    fixture.state.stays = {}
    await quickUpdate(['TITLE', 'ATTRIBUTES'])
    expect(toasts()).toContain('Kategori Özellikleri gönderilmedi, Kumaş zorunlu ve boş')
    expect(toasts()).toContain('ürün adı gönderiliyor')
    expect(fixture.state.stays['Aktarım Kısmen Başladı']).toBeNull()
  })

  // The store asks for a field the panel does not: no hint, and the jobs' result must not write over what stayed behind.
  it('keeps what stayed behind beside the jobs\' result when there is no hint', async ({ expect }) => {
    fixture.state.heldUpdate = { message: 'Kategori Özellikleri gönderilmedi, Menşei zorunlu ve eşlenmemiş olduğu için liste tamamlanmıyor. Seçilen öteki bilgiler gidiyor.', fields: ['ATTRIBUTES'] }
    fixture.state.slots = {}
    await quickUpdate(['TITLE', 'ATTRIBUTES'], [{ attributeId: 'a-kumas', valueId: 'k-pamuk', textValue: null, numberValue: null }])
    expect(toasts()).not.toContain('Kumaş zorunlu ve boş')
    const shown = fixture.state.slots['Aktarım Kısmen Başladı']
    expect(shown).toBeTruthy()
    await until(() => Object.values(fixture.state.slots).includes(`${shown}-result`) || fixture.state.toasts.at(-1)?.title !== 'Aktarım Kısmen Başladı', 'the result of the jobs')
    expect(Object.entries(fixture.state.slots).filter(([, slot]) => slot === shown).map(([title]) => title).at(-1)).toBe('Aktarım Kısmen Başladı')
    expect(fixture.state.slots[String(fixture.state.toasts.at(-1)?.title)]).toBe(`${shown}-result`)
  })

  it('a draft going on sale is still stopped by name', async ({ expect }) => {
    fixture.state.attributes = []
    fixture.state.status = 'DRAFT'
    await renderAt('/products/p1')
    await submit('save')
    expect(sent()).toEqual([])
    expect(toasts()).toContain('Kumaş zorunludur.')
  })
})

describe('a draft without its delivery days', () => {
  it('tells that empty delivery days were saved as 1 (L100-3), and does not count them as missing', async ({ expect }) => {
    await renderAt('/products/new')
    for (const [box, text] of [[titleInput(), 'Açık Taslak'], [inputOf('Stok Kodu'), 'DRAFT-3'], [inputOf('Teslimat Süresi'), '']] as const) setValue(box, text)
    await submit('draft')
    expect(JSON.stringify(fixture.state.toasts)).toMatch(/Teslimat Süresi boştu; 1 gün olarak kaydedildi\.(?!.*Teslimat süresi 1-30).*Satışa açmadan önce/)
  })
})

// L40-5: Enter in a box presses the form's first submit button (the HTML rule), which was Yayınla.
// L40-3: a category picked by mistake and taken back left the optional attributes and the manual Web Color empty.
describe('a saved product', () => {
  const enter = async () => {
    fixture.state.log.length = 0
    const form = q<HTMLFormElement>('#product-creation-form')
    await act(async () => { form.requestSubmit(form.querySelector<HTMLButtonElement>('button[type="submit"]')) }); await settle()
    return (fixture.state.log as Array<{ method: string; path: string; body?: Record<string, unknown> }>).filter(request => request.method !== 'GET')
  }
  const pickCategory = async (name: string) => {
    await click(q('#product-editor-category')); await click(need([...document.querySelectorAll('[role="option"]')].find(option => option.textContent?.trim() === name), name))
    await settle()
  }
  it.each(['ACTIVE', 'DRAFT'])('is saved by Enter as it stands (%s), with its answers when its category was picked again', async status => {
    fixture.state.status = status
    await renderAt('/products/p1'); setValue(titleInput(), 'Yeni Ad')
    const [plain, ...more] = await enter()
    expect([plain.method, plain.path, plain.body!.status, more]).toEqual(['PATCH', '/products/p1', status, []])
    setValue(titleInput(), 'Yeni Ad 2'); await pickCategory('Bluz')
    // N6: read again meanwhile (a picture saved on its own), the form is not filled anew and keeps what the category left behind.
    await act(async () => { fixture.state.version++; await client.refetchQueries() })
    await pickCategory('Elbise')
    expect((await enter())[0].body).toEqual({ ...plain.body, title: 'Yeni Ad 2', loadedFamilyVersions: { p1: 2 } })
  })
})
