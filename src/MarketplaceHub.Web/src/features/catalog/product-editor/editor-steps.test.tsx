import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter, Route, Routes, type InitialEntry } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// Owner, 29 Nov 2026: the editor has four steps (Ürün Bilgileri, Kategori Özellikleri, Ürün Varyantları, Yayınlama); every
// step stays mounted, a step holding a red field says so on its tab, and only Yayınlama waits for the required fields.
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

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    fixture.state.calls.push({ method: init?.method ?? 'GET', path })
    if (path === '/products/p1' && init?.method === 'PATCH') return fixture.product()
    if (path === '/products/p1') return fixture.product()
    if (path.includes('/capabilities') || path.includes('/attribute-requirements')) return []
    return null
  }
  const pages = async () => ({ items: [], nextCursor: null, hasMore: false })
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(pages) }
})

import { NewProductPage, ProductDetailPage } from './ProductEditorPages'
import { initialWizardStep, stepErrorCounts, stepOfElement } from './editor-steps'
import { settleWhileBusy } from '../../../test/render'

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

async function renderAt(entry: InitialEntry) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  busyClient = client
  await act(async () => {
    root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[entry]}><main><Routes>
      <Route path="/products/new" element={<NewProductPage />} />
      <Route path="/products/:id" element={<ProductDetailPage />} />
    </Routes></main></MemoryRouter></QueryClientProvider>)
  })
  await settle()
}

const tab = (step: number) => container.querySelector<HTMLButtonElement>(`[role="tab"][data-step="${step}"]`)!
const currentStep = () => container.querySelector('[data-wizard-step]')!.getAttribute('data-wizard-step')
const pane = (step: number) => Array.from(container.querySelectorAll<HTMLElement>(`[data-editor-step="${step}"]`))
const labelled = (text: string) => Array.from(container.querySelectorAll('label')).find(label => label.textContent?.startsWith(text))!
const inputOf = (text: string) => labelled(text).querySelector('input')!
const sectionTitles =
  (step: number) =>
  pane(step).flatMap(element =>
  Array.from(element.querySelectorAll('.editor-section-title')).map(title =>
  `${title.querySelector(':scope > span')?.textContent} ${title.querySelector('h2')?.firstChild?.textContent}`))
const click = (element: HTMLElement) => act(() => { element.click() })
const writes = () => fixture.state.calls.filter(call => call.method !== 'GET' && call.path !== '/catalog/variant-codes/taken')

describe('the four editor steps', () => {
  it('shows four numbered tabs in a tablist, the first one selected', async () => {
    await renderAt('/products/p1')
    const list = container.querySelector('[role="tablist"]')!
    expect(list.getAttribute('aria-label')).toBe('Ürün düzenleme adımları')
    expect(Array.from(list.querySelectorAll('[role="tab"]')).map(item => item.querySelector('.product-step-label-long')?.textContent)).toEqual(['Ürün Bilgileri', 'Kategori Özellikleri', 'Ürün Varyantları', 'Yayınlama'])
    expect(Array.from(list.querySelectorAll('[role="tab"]')).map(item => item.getAttribute('aria-selected'))).toEqual(['true', 'false', 'false', 'false'])
    expect(currentStep()).toBe('1')
  })

  it('puts each section on its step, numbered 1 to 7 across the steps, and shows only the selected step', async () => {
    await renderAt('/products/p1')
    expect(sectionTitles(1)).toEqual(['1 Temel Ürün Bilgileri', '2 Fiyat, Stok ve Vergi', '3 Açıklama', '4 Görseller'])
    expect(sectionTitles(2)).toEqual(['5 Kategori Özellikleri'])
    expect(sectionTitles(3)).toEqual(['6 Ürün Seçenekleri', '7 Ürün Seçenek Grupları'])
    expect(container.querySelector('[data-editor-step="2"] .product-category-mapping-card')).not.toBeNull()
    expect(container.querySelector('[data-editor-step="3"] .variant-table-editor')).not.toBeNull()
    for (const step of [1, 2, 3]) {
      click(tab(step))
      expect(currentStep()).toBe(String(step))
      for (const other of [1, 2, 3]) for (const element of pane(other)) expect(element.hidden).toBe(other !== step)
    }
    click(tab(4))
    expect(currentStep()).toBe('4')
    for (const other of [1, 2, 3]) for (const element of pane(other)) expect(element.hidden).toBe(true)
  })

  // Owner, 29 Nov 2026: the description takes the step's whole width, under both columns.
  it('puts the description in its own card after the two-column row, before Görseller, and keeps its editor across a resize', async () => {
    await renderAt('/products/p1')
    const card = container.querySelector<HTMLElement>('.product-description-card')!
    expect(card.closest('.product-top-layout')).toBeNull()
    expect(container.querySelector('.product-top-layout .rich-text-editor')).toBeNull()
    expect(card.closest('[data-editor-step]')?.getAttribute('data-editor-step')).toBe('1')
    const top = container.querySelector('.product-top-layout')!
    expect(top.compareDocumentPosition(card) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    expect(card.nextElementSibling?.classList.contains('product-media-card')).toBe(true)
    const editorBox = card.querySelector('.rich-text-editor')
    expect(editorBox).not.toBeNull()
    act(() => { window.dispatchEvent(new Event('resize')) })
    click(tab(3)); click(tab(1))
    expect(container.querySelector('.product-description-card .rich-text-editor')).toBe(editorBox)
  })

  it('keeps typed values and the same fields across step switches, with the unsaved state and no new read', async () => {
    await renderAt('/products/p1')
    const title = container.querySelector<HTMLInputElement>('.product-title-field input')!
    setValue(title, 'Değişen Ürün')
    const reads = fixture.state.calls.length
    for (const step of [2, 3, 4, 1]) click(tab(step))
    await settle(3)
    expect(container.querySelector('.product-title-field input')).toBe(title)
    expect(title.value).toBe('Değişen Ürün')
    expect(container.querySelectorAll('[data-editor-step="3"] .variant-table-row')).toHaveLength(2)
    expect(fixture.state.calls.slice(reads).filter(call => call.path === '/products/p1')).toEqual([])
    // The save bar keeps working from another step: Kaydet on Kategori Özellikleri saves the typed title.
    click(tab(2))
    const save = container.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!
    await act(async () => { save.form!.requestSubmit(save) })
    await settle(20)
    expect(writes().find(call => call.method === 'PATCH')).toBeTruthy()
  })

  it('moves between the tabs with the arrow keys, Home and End, focusing the selected one', async () => {
    await renderAt('/products/p1')
    const press = (key: string) => act(() => { (document.activeElement as HTMLElement).dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true })) })
    act(() => tab(1).focus())
    expect(tab(1).tabIndex).toBe(0)
    expect(tab(2).tabIndex).toBe(-1)
    press('ArrowRight')
    expect([currentStep(), document.activeElement]).toEqual(['2', tab(2)])
    press('ArrowLeft'); press('ArrowLeft')
    expect([currentStep(), document.activeElement]).toEqual(['4', tab(4)])
    press('Home')
    expect(currentStep()).toBe('1')
    press('End')
    expect(currentStep()).toBe('4')
  })

  it('leads from step to step with the save bar: Devam Et names the next step, Geri the previous one', async () => {
    await renderAt('/products/p1')
    const nextButton = () => container.querySelector<HTMLButtonElement>('.product-submit-publish')!
    expect(nextButton().getAttribute('aria-label')).toBe('Kategori Özelliklerine Devam Et')
    expect(container.querySelector('.product-submit-back')).toBeNull()
    click(nextButton())
    expect(currentStep()).toBe('2')
    expect(nextButton().getAttribute('aria-label')).toBe('Varyantlara Devam Et')
    expect(container.querySelector('.product-submit-back')!.getAttribute('aria-label')).toBe('Ürün Bilgilerine Dön')
    click(nextButton())
    expect(currentStep()).toBe('3')
    expect(nextButton().getAttribute('aria-label')).toBe('Yayınlamaya Devam Et')
    click(container.querySelector<HTMLButtonElement>('.product-submit-back')!)
    expect(currentStep()).toBe('2')
    click(tab(3))
    click(nextButton())
    expect(currentStep()).toBe('4')
  })
})

describe('red fields on another step', () => {
  it('marks the tab of the step holding an empty required field with its count', async () => {
    fixture.state.brandId = null
    await renderAt('/products/p1')
    click(tab(3))
    expect(tab(1).querySelector('.product-step-errors')?.textContent).toBe('1')
    expect(tab(1).getAttribute('aria-label')).toBe('1. Ürün Bilgileri, 1 hata')
    for (const step of [2, 3, 4]) expect(tab(step).querySelector('.rv-tab-count')).toBeNull()
  })

  it('Kaydet on another step goes to the first step and focuses the refused field', async () => {
    await renderAt('/products/p1')
    setValue(inputOf('Liste Fiyatı'), '0')
    click(tab(3))
    const save = container.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!
    await act(async () => { save.form!.requestSubmit(save) })
    await settle(5)
    expect(writes()).toEqual([])
    expect(currentStep()).toBe('1')
    expect(document.activeElement).toBe(inputOf('Liste Fiyatı'))
  })

  it('a red variant code marks Ürün Varyantları, and Kaydet on the first step leads to it', async () => {
    await renderAt('/products/p1')
    click(tab(3))
    const sku = container.querySelector<HTMLInputElement>('[data-editor-step="3"] .variant-table-row input.sku-value')!
    setValue(sku, '')
    click(tab(1))
    expect(Number(tab(3).querySelector('.product-step-errors')?.textContent)).toBeGreaterThan(0)
    const save = container.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!
    act(() => { save.click() })
    await settle(5)
    expect(writes()).toEqual([])
    expect(currentStep()).toBe('3')
    expect(document.activeElement).toBe(sku)
  })

  it('Yayınlama still waits for the required fields; the steps before it do not', async () => {
    fixture.state.brandId = null
    await renderAt('/products/p1')
    const nextButton = () => container.querySelector<HTMLButtonElement>('.product-submit-publish')!
    click(nextButton())
    click(nextButton())
    expect(currentStep()).toBe('3')
    click(nextButton())
    expect(currentStep()).toBe('1')
    // The tabs stay directly clickable, as the two tabs were.
    click(tab(4))
    expect(currentStep()).toBe('4')
  })
})

describe('the step a page opens on', () => {
  it('opens on Yayınlama after Ürünü Oluştur ve Yayınla (route state), also from a two-step history entry', async () => {
    await renderAt({ pathname: '/products/p1', state: { wizardStep: 'publish' } })
    expect(currentStep()).toBe('4')
    expect(tab(4).getAttribute('aria-selected')).toBe('true')
    act(() => root.unmount())
    root = createRoot(container)
    await renderAt({ pathname: '/products/p1', state: { wizardStep: 2 } })
    expect(currentStep()).toBe('4')
  })

  it('reads the step rules', () => {
    expect(initialWizardStep(true, undefined)).toBe(4)
    expect(initialWizardStep(false, undefined)).toBe(1)
    expect(initialWizardStep(false, 3)).toBe(1)
    const host = document.createElement('div')
    host.innerHTML = '<div data-editor-step="3"><input></div>'
    expect(stepOfElement(host.querySelector('input'))).toBe(3)
    expect(stepOfElement(host)).toBeNull()
    expect(stepErrorCounts({
      requiredFieldInvalid: field => field === 'desi' || field === 'title' ? true : undefined,
      fieldErrors: { title: 'x', variants: 'y' },
      variantCodeIssueSummary: { missingBarcodes: 1, missingSkus: 0, ruleRows: 2, heldRows: 0, duplicateRows: 0, duplicateSkuRows: 0, issueRows: 2, rulePlatforms: [], title: '' }
    })).toEqual({
      1: 2,
      2: 0,
      3: 3,
      4: 0
    })
  })
})
