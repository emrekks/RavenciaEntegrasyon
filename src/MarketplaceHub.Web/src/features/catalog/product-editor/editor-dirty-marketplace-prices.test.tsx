import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { settleUntilQuiet, settleWhileBusy, until } from '../../../test/render'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// A store-specific price changed in "Pazaryerlerine Özel Fiyat" is an unsaved change of the editor.
const fixture = vi.hoisted(() => {
  const variant = {
    id: 'v1',
    version: 1,
    sku: 'RYP006-S',
    barcode: 'RYP0060001',
    modelCode: 'RYP006',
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
  // A size that sells on Trendyol at the panel price, with the own price the product file left waiting there.
  const waitingVariant = (size: string, own: number | null) => ({
    ...variant, id: `v-${size}`, sku: `RYP006-${size}`, barcode: `RYP006000${size}`, optionSignature: `Beden:${size}`, options: { Beden: size },
    platformStatuses: [{ platform: 'Trendyol', platformCode: 'TRENDYOL', connectionId: 'ty', offerId: `o-${size}`, offerVersion: 1, listPrice: 100, salePrice: 90, currency: 'TRY', followsPanelPrice: true, ownListPrice: own && own + 50, ownSalePrice: own, ...state.offers[`o-${size}`] }]
  })
  const state = { read: null as Promise<void> | null, reads: 0, save: null as Promise<void> | null, follows: [] as string[], waiting: {} as Record<string, number | null>, version: 1, holdWrites: false, description: 'x', status: 'ACTIVE', requests: 0, patches: [] as Array<{ ifMatch: string | null; body: Record<string, unknown> }>, offers: {} as Record<string, Record<string, unknown>>, offerWrites: [] as Array<[string, unknown, unknown]> }
  const product = () => (
    {
      id: 'p1',
      version: state.version,
      title: 'Yonca Desen Elbise',
      description: state.description,
      status: state.status,
      brandId: 'b1',
      categoryId: 'c1',
      warrantyMonths: 0,
      vatRate: 20,
      vatInclusion: 'INCLUDED',
      updatedAt: '2026-11-01T10:00:00Z',
      variants: Object.keys(state.waiting).length ? Object.entries(state.waiting).map(([size, own]) => waitingVariant(size, own)) : [variant],
      primaryImageUrl: null,
      totalStock: 3,
      startingPrice: 90,
      currency: 'TRY',
      modelCode: 'RYP006',
      activePlatforms: [],
      mediaUrls: [],
      attributes: [],
      familyProductIds: ['p1']
    }
  )
  const connection = { id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağaza', externalStoreId: '930112', status: 'ACTIVE', externalWritesEnabled: true }
  return { product, connection, state }
})

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    fixture.state.requests++
    // A save that has not answered yet.
    if (path !== '/products/publication-readiness' && fixture.state.holdWrites && init?.method && init.method !== 'GET') return new Promise(() => undefined)
    if (path === '/products/p1' && init?.method === 'PATCH' && fixture.state.save) await fixture.state.save
    // A product write is checked against the version it names, as the server does (If-Match).
    if (path === '/products/p1' && init?.method === 'PATCH') {
      const ifMatch = new Headers(init.headers).get('If-Match')
      fixture.state.patches.push({ ifMatch, body: JSON.parse(String(init.body)) as Record<string, unknown> })
      if (ifMatch !== `"v${fixture.state.version}"`) throw new original.ApiRequestError('Sürüm değişti.', 412)
      fixture.state.version++
      return fixture.product()
    }
    if (path.startsWith('/channel-offers/') && init?.method === 'PATCH') {
      const id = path.split('/').at(-1)!
      const body = JSON.parse(String(init.body)) as { listPrice: number; salePrice: number; followsPanelPrice?: boolean }
      fixture.state.offerWrites.push([id, body.salePrice, body.followsPanelPrice])
      const offer = { listPrice: body.listPrice, salePrice: body.salePrice, followsPanelPrice: body.followsPanelPrice ?? true }
      const offerVersion = Number(fixture.state.offers[id]?.offerVersion ?? 1) + 1
      fixture.state.offers[id] = { ...offer, offerVersion }
      return { id, version: offerVersion, currency: 'TRY', ...offer }
    }
    if (path === '/channel-offers/panel-price-follow') fixture.state.follows.push(String(init?.body))
    if (path === '/products/p1' && fixture.state.read && (init?.method ?? 'GET') === 'GET') { fixture.state.reads++; await fixture.state.read }
    if (path === '/products/p1') return fixture.product()
    if (path.startsWith('/catalog/categories/c1/attribute-requirements')) return []
    if (path.startsWith('/products/p1/publication-status/')) return { actualStatus: 'UNKNOWN', lastJobStatus: null, profileId: null }
    if (path.startsWith('/mappings/categories/')) return null
    if (path.includes('/capabilities')) return []
    return null
  }
  const pages = async (path: string) => {
    fixture.state.requests++
    return {
      items: path.startsWith('/connections') ? [fixture.connection]
        : path.startsWith('/catalog/categories') ? [{ id: 'c1', name: 'Elbise', isLeaf: true, isActive: true, path: 'Elbise' }]
          : path.startsWith('/catalog/brands') ? [{ id: 'b1', name: 'Ravencia', isActive: true }]
            : [],
      nextCursor: null,
      hasMore: false
    }
  }
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(pages) }
})

import { ToastStackProvider } from '../../../shared/components/ToastStack'
import { NewProductPage } from './ProductEditorPages'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let container: HTMLDivElement
let root: Root
let client: QueryClient

beforeEach(() => {
  fixture.state.version = 1
  fixture.state.read = null
  fixture.state.reads = 0
  fixture.state.save = null
  fixture.state.follows = []
  fixture.state.holdWrites = false
  fixture.state.description = 'x'
  fixture.state.status = 'ACTIVE'
  fixture.state.patches = []
  fixture.state.offers = {}
  fixture.state.offerWrites = []
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

// W3: a short fixed wait for an intermediate state; otherwise until the editor and its requests are quiet.
async function settle(rounds?: number) {
  if (rounds === undefined) return settleUntilQuiet(() => fixture.state.requests)
  await settleWhileBusy(client, rounds, 10)
}

function setValue(input: HTMLInputElement, value: string) {
  const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!
  act(() => { setter.call(input, value); input.dispatchEvent(new Event('input', { bubbles: true })) })
}

function unloadBlocked() {
  const event = new Event('beforeunload', { cancelable: true }) as BeforeUnloadEvent
  window.dispatchEvent(event)
  return event.defaultPrevented
}

async function openEditor() {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><main><NewProductPage editProductId="p1" /></main></MemoryRouter></QueryClientProvider>) })
  await settle()
}

// The button comes with the store list, and the Özel Fiyat window is a chunk of its own, loaded on its first open.
async function openPriceWindow() {
  const button = () => container.querySelector<HTMLButtonElement>('button.marketplace-pricing-open')
  await until(button, 'the Pazaryerlerine Özel Fiyat button')
  act(() => button()!.click())
  await until(() => container.querySelector('.channel-pricing-modal'), 'the Özel Fiyat window')
  await settle(2)
}

async function setTrendyolOwnPrice() {
  await openPriceWindow()
  const toggle = container.querySelector<HTMLInputElement>('input[aria-label="Trendyol Mağaza için özel fiyat"]')
  expect(toggle).not.toBeNull()
  act(() => toggle!.click())
  const fields = container.querySelectorAll<HTMLInputElement>('fieldset[aria-label="Trendyol Mağaza pazaryeri fiyatlandırması"] input[inputmode="decimal"]')
  setValue(fields[0], '150')
  setValue(fields[1], '120')
  await settle(2)
  expect(container.querySelector<HTMLInputElement>('input[aria-label="Trendyol Mağaza için özel fiyat"]')!.checked).toBe(true)
  expect(fields[1].value).toBe('120')
}

async function bumpVersion() {
  fixture.state.version = 2
  await act(async () => { await client.invalidateQueries({ queryKey: ['product', 'p1'] }) })
  await settle()
}

describe('editor dirty state with marketplace prices', () => {
  // Owner, 24 Dec 2026: the store price the product file left waiting fills the boxes when the switch is turned on, as typed.
  it('turning Özel Fiyat on fills the boxes with the price the product file left waiting', async () => {
    fixture.state.waiting = { S: 749 }
    try {
      await openEditor()
      expect(unloadBlocked()).toBe(false)
      await openPriceWindow()
      act(() => container.querySelector<HTMLInputElement>('input[aria-label="Trendyol Mağaza için özel fiyat"]')!.click())
      await settle(2)
      const fields = container.querySelectorAll<HTMLInputElement>('fieldset[aria-label="Trendyol Mağaza pazaryeri fiyatlandırması"] input[inputmode="decimal"]')
      expect([fields[0].value, fields[1].value]).toEqual(['799', '749'])
      expect(unloadBlocked()).toBe(true)
    } finally { fixture.state.waiting = {} }
  })

  // The waiting prices are not the marketplace's one price, so its boxes stay empty: the window names them, and a price typed in the boxes
  // counts only the variants it reaches.
  it.each([
    ['one of two variants', { S: 749, M: null }, '2 varyanttan 1 tanesinde ürün dosyasına yazdığın fiyat duruyor: S ₺749,00. Kaydedince bu varyantta o fiyat geçerli olur; değiştirmek için Toplu Düzenle’yi aç.', 'Kaydedince Trendyol Mağaza pazaryerindeki 1 varyantın fiyatı ₺600,00 olacak.'],
    ['two variants with different prices', { S: 749, M: 649 }, '2 varyantın hepsinde ürün dosyasına yazdığın fiyat duruyor: S ₺749,00; M ₺649,00. Kaydedince bu varyantlarda o fiyatlar geçerli olur; değiştirmek için Toplu Düzenle’yi aç.', null]
  ])('turning Özel Fiyat on says under the boxes which prices wait: %s', async (_, waiting, kept, reached) => {
    fixture.state.waiting = waiting
    try {
      await openEditor()
      await openPriceWindow()
      const notes = () => [...container.querySelectorAll('.marketplace-pricing-note')].map(note => note.textContent?.replaceAll('\u00a0', ' '))
      const flip = () => act(() => container.querySelector<HTMLInputElement>('input[aria-label="Trendyol Mağaza için özel fiyat"]')!.click())
      expect(notes()).toEqual([])
      flip()
      await settle(2)
      expect(notes()).toEqual([kept])
      const fields = container.querySelectorAll<HTMLInputElement>('fieldset[aria-label="Trendyol Mağaza pazaryeri fiyatlandırması"] input[inputmode="decimal"]')
      setValue(fields[0], '600')
      setValue(fields[1], '600')
      await settle(2)
      expect(notes()).toEqual(reached ? [kept, reached] : [kept])
      flip()
      await settle(2)
      expect(notes()).toEqual([])
    } finally { fixture.state.waiting = {} }
  })

  it('a freshly opened editor is clean; a title edit warns on unload and survives a newer version (stale banner)', async () => {
    await openEditor()
    expect(unloadBlocked()).toBe(false)
    const title = container.querySelector<HTMLInputElement>('.product-title-field input')!
    setValue(title, 'Yeni Ad')
    await settle(2)
    expect(unloadBlocked()).toBe(true)
    await bumpVersion()
    expect(container.querySelector('.product-stale-banner')).not.toBeNull()
    expect(container.querySelector<HTMLInputElement>('.product-title-field input')!.value).toBe('Yeni Ad')
  })

  it('after the stale banner, Kaydet names the version the form was filled from and does not overwrite the other change', async () => {
    await openEditor()
    setValue(container.querySelector<HTMLInputElement>('.product-title-field input')!, 'Yeni Ad')
    await settle(2)
    // Another tab saved a new description meanwhile.
    fixture.state.description = 'Yeni kumaş: %100 pamuk'
    await bumpVersion()
    expect(container.querySelector('.product-stale-banner')).not.toBeNull()
    const form = container.querySelector<HTMLFormElement>('#product-creation-form')!
    const save = container.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!
    await act(async () => { form.requestSubmit(save) })
    await settle()
    // The 412 is not retried at the newer version: its content differs from what the form was filled from.
    expect(fixture.state.patches.map(patch => patch.ifMatch)).toEqual(['"v1"'])
    expect(fixture.state.version).toBe(2)
    expect(fixture.product().description).toBe('Yeni kumaş: %100 pamuk')
    // The unsaved edit stays in the form.
    expect(container.querySelector<HTMLInputElement>('.product-title-field input')!.value).toBe('Yeni Ad')
  })

  it('the editor\'s own save moves the form on: the next Kaydet names the version that save made', async () => {
    await openEditor()
    const form = container.querySelector<HTMLFormElement>('#product-creation-form')!
    setValue(container.querySelector<HTMLInputElement>('.product-title-field input')!, 'Yeni Ad')
    await act(async () => { form.requestSubmit(container.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!) })
    await settle()
    setValue(container.querySelector<HTMLInputElement>('.product-title-field input')!, 'Daha Yeni Ad')
    await settle(2)
    await act(async () => { form.requestSubmit(container.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!) })
    await settle()
    expect(fixture.state.patches.map(patch => patch.ifMatch)).toEqual(['"v1"', '"v2"'])
    expect(container.querySelector('.product-stale-banner')).toBeNull()
  })

  it('locks the form while a save is pending, so nothing typed meanwhile is lost to the refill after the save', async () => {
    await openEditor()
    const form = container.querySelector<HTMLFormElement>('#product-creation-form')!
    expect(form.hasAttribute('inert')).toBe(false)
    setValue(container.querySelector<HTMLInputElement>('.product-title-field input')!, 'Yeni Ad')
    fixture.state.holdWrites = true
    const save = container.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!
    await act(async () => { form.requestSubmit(save) })
    await settle(3)
    expect(form.hasAttribute('inert')).toBe(true)
    expect(form.getAttribute('aria-busy')).toBe('true')
  })

  it('a store-specific price change alone warns on unload and survives a newer version', async () => {
    await openEditor()
    expect(unloadBlocked()).toBe(false)
    await setTrendyolOwnPrice()
    expect(unloadBlocked()).toBe(true)
    // A newer product version shows the stale banner instead of reseeding the form: the own price stays.
    await bumpVersion()
    expect(container.querySelector('.product-stale-banner')).not.toBeNull()
    expect(container.querySelector<HTMLInputElement>('input[aria-label="Trendyol Mağaza için özel fiyat"]')!.checked).toBe(true)
  })
})

// Scan, 1 Jan 2027: with another edit unsaved, the price written in Platform Fiyatları stayed "follows the panel" in the form, and the next
// send wrote the panel price over it.
it('a price written in Platform Fiyatları beside an unsaved edit turns the store’s Özel Fiyat on, and the next save leaves it', async () => {
  fixture.state.waiting = { S: null, M: null }
  const press = async (button: HTMLButtonElement) => { act(() => button.click()); await settle(2) }
  Element.prototype.scrollIntoView ??= () => undefined
  const named = (text: string) => [...document.querySelectorAll<HTMLButtonElement>('button')].filter(button => button.textContent === text)
  try {
    await openEditor()
    setValue(container.querySelector<HTMLInputElement>('.product-title-field input')!, 'Yeni Ad')
    await settle(2)
    await press(container.querySelector<HTMLButtonElement>('.variant-platform-status-summary')!)
    const sale = () => document.querySelector<HTMLInputElement>('.variant-platform-pricing-modal input[aria-label="Beden: S Trendyol satış fiyatı"]')
    await until(sale, 'the Platform Fiyatları window')
    setValue(sale()!, '95')
    await press([...document.querySelectorAll<HTMLButtonElement>('.variant-platform-pricing-modal footer button')].find(button => button.textContent === 'Kaydet')!)
    await press(named('Onayla ve Kaydet')[0])
    await settle()
    expect(fixture.state.offerWrites).toEqual([['o-S', 95, false]])
    expect(container.querySelector<HTMLInputElement>('.product-title-field input')!.value).toBe('Yeni Ad')
    await openPriceWindow()
    expect(container.querySelector<HTMLInputElement>('input[aria-label="Trendyol Mağaza için özel fiyat"]')!.checked).toBe(true)
    await press([...container.querySelectorAll<HTMLButtonElement>('.channel-pricing-modal footer button')].find(button => button.textContent === 'Uygula')!)
    await act(async () => { container.querySelector<HTMLFormElement>('#product-creation-form')!.requestSubmit(container.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!) })
    await settle()
    expect(fixture.state.patches).toHaveLength(1)
    expect(fixture.state.offerWrites).toEqual([['o-S', 95, false]])
    expect(fixture.state.offers['o-S']).toMatchObject({ salePrice: 95, followsPanelPrice: false })
  } finally { fixture.state.waiting = {} }
})

// Review, 1 Jan 2027: the form takes the written prices once the product is read again. Kaydet or the Özel Fiyat window in between worked
// from the switches of before the write and sent the panel price over the own one.
describe('while the product is read again after a price written in Platform Fiyatları', () => {
  const named = (text: string, within: ParentNode = document) => [...within.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === text)!
  const press = async (button: HTMLButtonElement) => { act(() => button.click()); await settle(2) }
  const pricesWindow = () => document.querySelector<HTMLElement>('.variant-platform-pricing-modal')
  const save = () => act(async () => { container.querySelector<HTMLFormElement>('#product-creation-form')!.requestSubmit(container.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!) })
  const ownPriceOn = () => container.querySelector<HTMLInputElement>('input[aria-label="Trendyol Mağaza için özel fiyat"]')!.checked
  const ownPriceSummary = () => container.querySelector('.marketplace-pricing-open small')?.textContent
  beforeEach(() => { fixture.state.waiting = { S: null, M: null }; Element.prototype.scrollIntoView ??= () => undefined })
  afterEach(() => { fixture.state.waiting = {} })

  // A title typed and left unsaved, 95 written for S; the read of the product after it waits for the returned calls.
  async function writeOwnPrice() {
    await openEditor()
    setValue(container.querySelector<HTMLInputElement>('.product-title-field input')!, 'Yeni Ad')
    await settle(2)
    await press(container.querySelector<HTMLButtonElement>('.variant-platform-status-summary')!)
    const sale = () => document.querySelector<HTMLInputElement>('.variant-platform-pricing-modal input[aria-label="Beden: S Trendyol satış fiyatı"]')
    await until(sale, 'the Platform Fiyatları window')
    setValue(sale()!, '95')
    await press(named('Kaydet', pricesWindow()!.querySelector('footer')!))
    let answer = { now: () => undefined as void, fail: () => undefined as void }
    fixture.state.read = new Promise<void>((resolve, reject) => { answer = { now: resolve, fail: () => reject(new Error('Bağlantı koptu.')) } })
    fixture.state.read.catch(() => undefined)
    // Not settled: the held read keeps the client busy.
    act(() => named('Onayla ve Kaydet').click())
    await until(() => fixture.state.reads > 0, 'the product read again')
    expect(fixture.state.offerWrites).toEqual([['o-S', 95, false]])
    return answer
  }

  it('keeps its window open, so the Özel Fiyat window opens on the new prices and Vazgeç leaves them', async () => {
    const answer = await writeOwnPrice()
    expect(named('Vazgeç', pricesWindow()!).disabled).toBe(true)
    await act(async () => { answer.now() })
    await settle()
    expect(pricesWindow()).toBeNull()
    await openPriceWindow()
    expect(ownPriceOn()).toBe(true)
    await press(named('Vazgeç', container.querySelector('.channel-pricing-modal')!))
    await save()
    await settle()
    expect(fixture.state.patches).toHaveLength(1)
    expect(fixture.state.offerWrites).toEqual([['o-S', 95, false]])
  })

  it('a Kaydet sent before the read answers leaves the own price', async () => {
    const answer = await writeOwnPrice()
    let saved = () => undefined as void
    fixture.state.save = new Promise<void>(resolve => { saved = resolve })
    await save()
    await act(async () => { answer.now() })
    await until(() => ownPriceSummary()?.includes('özel fiyatla'), 'the own price taken into the form')
    await act(async () => { saved() })
    await settle()
    expect(fixture.state.patches).toHaveLength(1)
    expect(fixture.state.follows).toEqual([])
    expect(fixture.state.offerWrites).toEqual([['o-S', 95, false]])
  })

  it('a read that fails takes the prices from the answers of the write', async () => {
    const answer = await writeOwnPrice()
    await act(async () => { answer.fail() })
    await settle()
    fixture.state.read = null
    expect(pricesWindow()).toBeNull()
    await openPriceWindow()
    expect(ownPriceOn()).toBe(true)
  })
})

// L40-1: on a one-variant product the row's price is what is sold; section 2's boxes changed only the card's own default.
it('a one-variant product has one price: section 2 and the variant row change together, and Kaydet sends it', async () => {
  await openEditor()
  const card = (field: string) => container.querySelector<HTMLInputElement>(`input[data-gap-field="${field}"]`)!
  const row = (label: string) => container.querySelector<HTMLInputElement>(`.variant-table-row input[aria-label$="${label}"]`)!
  expect(unloadBlocked()).toBe(false)
  setValue(card('listPrice'), '110')
  setValue(card('salePrice'), '95')
  await settle(2)
  expect([row('liste fiyatı').value, row('satış fiyatı').value]).toEqual(['110', '95'])
  setValue(row('satış fiyatı'), '96,5')
  await settle(2)
  expect(card('salePrice').value).toBe('96,5')
  await act(async () => { container.querySelector<HTMLFormElement>('#product-creation-form')!.requestSubmit(container.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!) })
  await settle()
  const body = fixture.state.patches[0].body as { defaultSalePrice: number; variantUpdates: Array<{ defaultListPrice: number; defaultSalePrice: number }> }
  expect(body.variantUpdates.map(update => [update.defaultListPrice, update.defaultSalePrice])).toEqual([[110, 96.5]])
  expect(body.defaultSalePrice).toBe(96.5)
})

// L41-1: a draft keeps no marketplace price; the save says so, and what was typed stays in the form.
it('a draft saved with an own price typed says the price is not saved and keeps it in the form', async () => {
  fixture.state.status = 'DRAFT'
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () => { root.render(<QueryClientProvider client={client}><ToastStackProvider><MemoryRouter><main><NewProductPage editProductId="p1" /></main></MemoryRouter></ToastStackProvider></QueryClientProvider>) })
  await settle()
  await setTrendyolOwnPrice()
  act(() => [...container.querySelectorAll<HTMLButtonElement>('.channel-pricing-modal footer button')].find(button => button.textContent === 'Uygula')!.click())
  await settle(2)
  const draft = container.querySelector<HTMLButtonElement>('button[data-submit-intent="draft"]')!
  await act(async () => { container.querySelector<HTMLFormElement>('#product-creation-form')!.requestSubmit(draft) })
  await settle()
  expect(fixture.state.patches).toHaveLength(1)
  expect(document.body.textContent).toContain('Pazaryerlerine Özel Fiyat kaydedilmedi: taslak üründe pazaryeri fiyatı tutulmaz.')
  await openPriceWindow()
  expect([...container.querySelectorAll<HTMLInputElement>('fieldset[aria-label="Trendyol Mağaza pazaryeri fiyatlandırması"] input[inputmode="decimal"]')].map(input => input.value)).toEqual(['150', '120'])
})

// Owner, 29 Nov 2026: Pazaryerlerine Özel Fiyat opens as a window. It opens on the editor's draft; Uygula keeps what was
// changed in it (still unsaved until Kaydet); Vazgeç, Esc and the cross put back the draft it opened on, switch included.
describe('the Pazaryerlerine Özel Fiyat window', () => {
  const dialog = () => container.querySelector<HTMLElement>('.channel-pricing-modal')
  const toggle = () => container.querySelector<HTMLInputElement>('input[aria-label="Trendyol Mağaza için özel fiyat"]')!
  const fields = () => [...container.querySelectorAll<HTMLInputElement>('fieldset[aria-label="Trendyol Mağaza pazaryeri fiyatlandırması"] input[inputmode="decimal"]')]
  const footButton = (text: string) => [...dialog()!.querySelectorAll<HTMLButtonElement>('footer button')].find(button => button.textContent === text)!
  const summary = () => container.querySelector('.marketplace-pricing-open small')?.textContent
  const open = openPriceWindow
  async function press(element: HTMLElement) { act(() => element.click()); await settle(2) }

  it('opens from the compact row in the price card, not inline, and Vazgeç takes back the switch and the prices', async () => {
    await openEditor()
    expect(summary()).toBe('Tüm pazaryerleri ana fiyatla satılır.')
    expect(container.querySelector('.product-pricing-card fieldset')).toBeNull()
    await open()
    expect(dialog()!.closest('.product-pricing-card')).toBeNull()
    expect(toggle().checked).toBe(false)
    act(() => toggle().click())
    setValue(fields()[0], '150')
    setValue(fields()[1], '120')
    await settle(2)
    expect(unloadBlocked()).toBe(true)
    await press(footButton('Vazgeç'))
    expect(dialog()).toBeNull()
    expect(summary()).toBe('Tüm pazaryerleri ana fiyatla satılır.')
    expect(unloadBlocked()).toBe(false)
    await open()
    expect(toggle().checked).toBe(false)
    expect(fields().map(input => input.disabled)).toEqual([true, true])
  })

  it('Uygula keeps the edits in the unsaved draft; a later Esc or cross takes back only what changed after that opening', async () => {
    await openEditor()
    await setTrendyolOwnPrice()
    await press(footButton('Uygula'))
    expect(dialog()).toBeNull()
    expect(summary()).toBe('Tüm pazaryerleri özel fiyatla satılır (1).')
    expect(unloadBlocked()).toBe(true)
    expect(fixture.state.patches).toEqual([])
    // Reopened on the kept draft; turning the switch off and pressing Esc puts it back on with its prices.
    await open()
    expect(toggle().checked).toBe(true)
    expect(fields().map(input => input.value)).toEqual(['150', '120'])
    act(() => toggle().click())
    expect(toggle().checked).toBe(false)
    act(() => { dialog()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) })
    await settle(2)
    expect(dialog()).toBeNull()
    await open()
    expect(toggle().checked).toBe(true)
    expect(fields().map(input => input.value)).toEqual(['150', '120'])
    setValue(fields()[1], '99')
    await press(dialog()!.querySelector<HTMLButtonElement>('button[aria-label="Pencereyi Kapat"]')!)
    expect(dialog()).toBeNull()
    await open()
    expect(fields().map(input => input.value)).toEqual(['150', '120'])
  })

  it('shows the main prices greyed as placeholders on a closed row, never a 0 value', async () => {
    await openEditor()
    await open()
    expect(fields().map(input => [input.value, input.placeholder, input.disabled])).toEqual([['', '100', true], ['', '90', true]])
  })

  it('a click outside closes the untouched window but never one holding changes', async () => {
    const outside = () => act(() => { const overlay = container.querySelector<HTMLElement>('.rr-overlay')!; overlay.dispatchEvent(new MouseEvent('mousedown', { bubbles: true })) })
    await openEditor()
    await open()
    outside()
    await settle(2)
    expect(dialog()).toBeNull()
    await open()
    act(() => toggle().click())
    setValue(fields()[1], '120')
    outside()
    await settle(2)
    expect(dialog()).not.toBeNull()
    expect(toggle().checked).toBe(true)
    expect(fields()[1].value).toBe('120')
  })

  it('decides at the press: Uygula during the closing motion of Esc does not bring the edits back', async () => {
    const original = window.matchMedia
    window.matchMedia = (
      (query: string) => ({ matches: false, media: query, addEventListener: () => undefined, removeEventListener: () => undefined, addListener: () => undefined, removeListener: () => undefined, onchange: null, dispatchEvent: () => false })
    ) as typeof window.matchMedia
    try {
      await openEditor()
      await open()
      act(() => toggle().click())
      setValue(fields()[1], '120')
      act(() => { dialog()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) })
      // Still on screen (the closing motion), already put back.
      expect(dialog()).not.toBeNull()
      expect(toggle().checked).toBe(false)
      act(() => footButton('Uygula').click())
      await settle(25)
      expect(dialog()).toBeNull()
      expect(summary()).toBe('Tüm pazaryerleri ana fiyatla satılır.')
      expect(unloadBlocked()).toBe(false)
    } finally { window.matchMedia = original }
  })
})
