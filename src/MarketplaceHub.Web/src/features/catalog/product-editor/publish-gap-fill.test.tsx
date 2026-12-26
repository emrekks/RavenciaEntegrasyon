import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// A saved card on Hepsiburada missing its description, its desi and Materyal, which the panel requires and the store asks
// for too (as Kumaş Tipi). The gaps are filled right on the publish step.
const fixture = vi.hoisted(() => {
  const base = () => ({
    id: 'p1', version: 1, title: 'Yonca Desen Elbise', description: '', brandId: 'b1', categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-11-01T10:00:00Z', warrantyMonths: 0, deliveryDays: 2, vatRate: 10, vatInclusion: 'INCLUDED',
    variants: [{
      id: 'v1', version: 1, sku: 'RYP010-S', barcode: 'RYP0100001', modelCode: 'RYP010', optionSignature: '-', status: 'ACTIVE', weight: null, width: null, height: null, length: null, desi: null as number | null, costPrice: null,
      onHand: 3, available: 3, inventoryVersion: 1, offerId: null, listPrice: 100, salePrice: 90, defaultListPrice: 100, defaultSalePrice: 90, currency: 'TRY', offerStatus: null, priceVersion: null, offerVersion: null,
      vatRate: 10, vatInclusion: 'INCLUDED', roundingMode: null, safetyStock: 0, mediaUrls: ['https://cdn.example/a.jpg'], options: {}, attributes: []
    }],
    primaryImageUrl: 'https://cdn.example/a.jpg', totalStock: 3, startingPrice: 90, currency: 'TRY', modelCode: 'RYP010', activePlatforms: [], mediaUrls: ['https://cdn.example/a.jpg'],
    attributes: [] as Array<Record<string, unknown>>, familyProductIds: ['p1', 'p2']
  })
  const values = ['Pamuk', 'Keten'].map((value, index) => ({ id: value.toLocaleLowerCase('tr-TR'), value, sortOrder: index, isActive: true }))
  return { base, values, product: base(), writes: [] as Array<{ method: string; path: string; body: Record<string, unknown> }>, refusal: '' }
})

// The product's own form over the popup has its tests (ProductEditorWindow.test.tsx); here only which product and field it opens on.
vi.mock('./ProductEditorWindow', () => ({
  default: ({ productId, field, onClose }: { productId: string; field: string; onClose: (saved: boolean) => void }) =>
    <div role="dialog" aria-modal="true" className="editor-window" data-place={`${productId}:${field}`}><button type="button" onClick={() => onClose(false)}>Kapat</button></div>
}))
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const material = { id: 'mat', code: 'mat', name: 'Materyal', dataType: 'SINGLE_SELECT', isActive: true, version: 1, values: fixture.values }
  const reference = (externalId: string, name: string, isRequired: boolean) => ({ externalId, parentExternalId: null, name, path: name, depth: 0, isLeaf: true, isActive: true, isRequired, allowsCustomValue: false, allowsMultipleValues: false })
  const mapping = (localId: string, externalId: string, snapshotId: string) => ({ id: `m-${localId}`, connectionId: 'hb', snapshotId, localId, scopeExternalId: '', externalId, status: 'VERIFIED', verifiedAt: null, version: 1 })
  const respond = async (path: string, init?: RequestInit) => {
    if (path === '/products/publication-readiness') return (await import('../../../test/publication-readiness-answers')).everyCardReady(init)
    const method = init?.method ?? 'GET'
    // The editor asks which codes another card holds 400 ms (real time) after it is filled, with a POST that only reads. How soon
    // that lands depends on machine load, so it is answered but never counted among the writes these tests assert on.
    if (path === '/catalog/variant-codes/taken') return { items: [] }
    if (method !== 'GET') {
      const body = JSON.parse(String(init?.body || '{}')) as Record<string, unknown>
      fixture.writes.push({ method, path, body })
      if (path === '/products/bulk-attribute' && !fixture.refusal) fixture.product = { ...fixture.product, version: 2, attributes: [{ attributeId: 'mat', valueId: 'pamuk', textValue: null, numberValue: null, booleanValue: null, sortOrder: 0 }] }
      if (path === '/products/bulk-field' || path === '/products/bulk-attribute')
        return { updatedCount: 2, unchangedCount: 0, variantCount: 2, modelCount: 1, failures: fixture.refusal ? [{ model: 'RYP010', code: 'CHANGED_MEANWHILE', message: fixture.refusal, productIds: ['p1'] }] : [] }
      return fixture.product
    }
    if (path === '/products/p1') return fixture.product
    if (path.startsWith('/catalog/categories/c1/attribute-requirements')) return [{ attributeId: 'mat', isRequired: true, allowsCustomValue: false, displayOrder: 1, role: 'ATTRIBUTE', attribute: material }]
    if (path.includes('/publication-status/')) return { actualStatus: 'UNKNOWN', lastJobStatus: null, profileId: null }
    if (path.startsWith('/mappings/categories/c1')) return { ...mapping('c1', 'hb-cat', 's1') }
    if (path.startsWith('/reference-data/categories?')) return { snapshotId: 's1', resourceType: 'CATEGORIES', fetchedAt: '2026-11-01T10:00:00Z', items: [reference('hb-cat', 'Elbise', false)] }
    if (path.startsWith('/reference-data/categories/hb-cat/attributes?')) return { snapshotId: 'a1', resourceType: 'CATEGORY_ATTRIBUTES', fetchedAt: '2026-11-01T10:00:00Z', items: [reference('k1', 'Kumaş Tipi', true)] }
    if (path.startsWith('/reference-data/categories/hb-cat/attribute-values?')) return { k1: { snapshotId: 'v1', items: [reference('x-pamuk', 'Pamuk', false)] } }
    if (path.startsWith('/mappings/attribute-values/batch?')) return { k1: [mapping('pamuk', 'x-pamuk', 'v1')] }
    if (path.startsWith('/mappings/attributes?')) return [mapping('mat', 'k1', 'a1')]
    if (path.includes('/attribute-defaults') || path.includes('/capabilities')) return []
    return null
  }
  const lists: Record<string, unknown[]> = {
    '/connections': [{ id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada', externalStoreId: 'hb-1', status: 'ACTIVE', externalWritesEnabled: true }],
    '/catalog/categories': [{ id: 'c1', name: 'Elbise', isLeaf: true, isActive: true, path: 'Elbise', depth: 0, version: 1 }],
    '/catalog/brands': [{ id: 'b1', name: 'Ravencia', isActive: true, version: 1 }]
  }
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(async (path: string) => ({ items: Object.entries(lists).find(([key]) => path.startsWith(key))?.[1] ?? [], nextCursor: null, hasMore: false })) }
})

import { queryKeys } from '../../../shared/api/query-keys'
import { cleanup, render, settleWhileBusy, until } from '../../../test/render'
import { NewProductPage } from './ProductEditorPages'

let client: QueryClient
// The description's editor sets its paragraph tag on focus; jsdom has no such command.
document.execCommand = () => true

beforeEach(() => {
  fixture.product = fixture.base(); fixture.writes = []; fixture.refusal = ''
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
})
afterEach(() => cleanup())

async function open({ popup = false, entry = { pathname: '/products/p1', state: { wizardStep: 'publish' } } as object | string, role = 'OWNER' } = {}) {
  client.setQueryData(queryKeys.me(), { role })
  render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[entry]}><main><NewProductPage editProductId="p1" publishOnly={popup} /></main></MemoryRouter></QueryClientProvider>)
  await until(() => chips().length > 0, 'the gap chips')
  await settleWhileBusy(client, 4, 5)
}
const chips = () => [...document.querySelectorAll<HTMLElement>('.publish-issue-required .publish-issue-chip')]
const names = () => chips().map(chip => chip.textContent)
const chip = (name: string) => chips().find(item => item.textContent === name)!
const dialog = () => document.querySelector<HTMLElement>('.mf-dialog')
const save = () => [...dialog()!.querySelectorAll<HTMLButtonElement>('footer button')].find(button => button.type === 'submit')!
const press = async (element: HTMLElement) => { await act(async () => { element.click() }) }
async function type(input: HTMLInputElement, value: string) {
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}
async function choose(name: string) {
  await press(dialog()!.querySelector<HTMLElement>('.pm-trigger')!)
  await press([...document.querySelectorAll<HTMLElement>('.mf-list [role="option"]')].find(option => option.textContent === name)!)
}
const step = () => document.querySelector('#product-creation-form')!.getAttribute('data-wizard-step')
const field = <T extends HTMLElement = HTMLInputElement>(selector: string) => document.querySelector<T>(`#product-creation-form ${selector}`)!
const posts = () => fixture.writes.filter(write => write.method !== 'GET')

describe('publish gaps filled in the publish popup', () => {
  it('says what is missing, one chip a field, and asks for it right there with nothing chosen', async () => {
    await open({ popup: true })
    expect(names()).toEqual(['Açıklama', 'Desi', 'Materyal'])
    expect(chip('Materyal').getAttribute('aria-label')).toBe('Materyal. Panelde zorunlu; Hepsiburada (Kumaş Tipi) da istiyor.')
    await press(chip('Materyal'))
    expect(dialog()!.querySelector('h2')?.textContent).toBe('Materyal')
    expect(dialog()!.querySelector('.rr-m-head')?.textContent).toContain('RYP010, Yonca Desen Elbise')
    expect(dialog()!.querySelector('.mf-form')?.textContent).toContain('Panelde zorunlu; Hepsiburada (Kumaş Tipi) da istiyor.')
    expect(dialog()!.querySelector('.pm-trigger')?.textContent).toBe('Seçin')
    expect(save().disabled).toBe(true)
    await press([...dialog()!.querySelectorAll<HTMLButtonElement>('footer button')].find(button => button.textContent === 'Vazgeç')!)
    expect(dialog()).toBeNull()
    expect(posts()).toEqual([])
  })

  it('writes the value to the model and checks the card again', async () => {
    await open({ popup: true })
    await press(chip('Materyal'))
    await choose('Pamuk')
    await press(save())
    await until(() => !names().includes('Materyal'), 'the filled gap to leave the card')
    expect(posts()).toEqual([{ method: 'POST', path: '/products/bulk-attribute', body: { attributeId: 'mat', items: [{ productIds: ['p1'], values: [{ valueId: 'pamuk', textValue: null, numberValue: null, booleanValue: null }] }] } }])
    expect(names()).toEqual(['Açıklama', 'Desi'])
    expect(dialog()).toBeNull()
  })

  it('keeps the window open with the reason when the model could not be written', async () => {
    fixture.refusal = 'İşlem sırasında başka bir kayıtla değişti; yazılmadı.'
    await open({ popup: true })
    await press(chip('Desi'))
    await type(dialog()!.querySelector<HTMLInputElement>('.mf-form input')!, '0,5')
    await press(save())
    await settleWhileBusy(client, 2, 5)
    expect(posts().map(write => write.body)).toEqual([{ productIds: ['p1'], field: 'desi', value: '0.5', overwrite: false }])
    expect(dialog()?.querySelector('[role="alert"]')?.textContent).toContain('başka bir kayıtla değişti')
    expect(names()).toContain('Desi')
  })

  it('opens the product’s form over the popup on the field the form alone takes', async () => {
    await open({ popup: true })
    expect(chip('Açıklama').matches('button')).toBe(true)
    await press(chip('Açıklama'))
    expect(document.querySelector<HTMLElement>('.editor-window')!.dataset.place).toBe('p1:description')
    await press(document.querySelector<HTMLElement>('.editor-window button')!)
    expect(document.querySelector('.editor-window')).toBeNull()
  })

  it('leads a role that may not write whole models to the form for every field', async () => {
    await open({ popup: true, role: 'OPERATIONS' })
    await press(chip('Materyal'))
    expect(document.querySelector<HTMLElement>('.editor-window')!.dataset.place).toBe('p1:attribute:mat')
    await press(document.querySelector<HTMLElement>('.editor-window button')!)
    await press(chip('Desi'))
    expect(document.querySelector<HTMLElement>('.editor-window')!.dataset.place).toBe('p1:desi')
  })
})

describe('publish gaps filled inside the product editor', () => {
  it('writes into the open form, keeps its other unsaved edits, checks again at once and saves with the normal Kaydet', async () => {
    await open()
    expect(step()).toBe('4')
    await type(field('.product-title-field input'), 'Yonca Desen Midi Elbise')
    await press(chip('Materyal'))
    await choose('Keten')
    expect(dialog()!.querySelector('footer .rr-note')?.textContent).toContain('ürünü kaydedin')
    await press(save())
    await press(chip('Desi'))
    await type(dialog()!.querySelector<HTMLInputElement>('.mf-form input')!, '1,5')
    await press(save())
    await settleWhileBusy(client, 4, 5)
    // Nothing was written, and no version of the product moved under the form. Keten has no value mapping on the store yet.
    expect(posts()).toEqual([])
    expect(field('.desi-input-field input').value).toBe('1,5')
    expect(field('.product-title-field input').value).toBe('Yonca Desen Midi Elbise')
    expect(names()).toEqual(['Açıklama', 'Materyal'])
    expect(chip('Materyal').getAttribute('aria-label')).toContain('Eşlenmemiş değerler: Keten')
    const kaydet = document.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!
    await act(async () => { kaydet.form!.requestSubmit(kaydet) })
    await until(() => posts().length > 0, 'the save')
    await settleWhileBusy(client, 2, 5)
    expect(posts()[0]).toMatchObject({
      method: 'PATCH', path: '/products/p1',
      body: { title: 'Yonca Desen Midi Elbise', attributes: [{ attributeId: 'mat', valueId: 'keten' }], variantUpdates: [{ id: 'v1', desi: 1.5 }], familySharedFields: expect.arrayContaining(['attributes']) }
    })
    expect(posts().some(write => write.path.startsWith('/products/bulk-'))).toBe(false)
  })

  it('goes to the step and the field of a gap only the form takes', async () => {
    await open()
    await press(document.querySelector<HTMLElement>('.publish-steps-trigger')!)
    expect(document.querySelector('.publish-issue-tooltip.is-open')).not.toBeNull()
    await press(chip('Açıklama'))
    await until(() => document.activeElement?.closest('.product-description-field') != null, 'the description to take the cursor')
    expect(step()).toBe('1')
    // The popover does not stay open on the step it left.
    expect(document.querySelector('.publish-issue-tooltip.is-open')).toBeNull()
  })

  it.each([['desi', '1', '.desi-input-field input'], ['attribute:mat', '2', '[data-attribute-id="mat"] .category-attribute-select-trigger'], ['variantImages', '3', '.variant-media-button']])('opens on %s from a link', async (name, at, selector) => {
    await open({ entry: `/products/p1?alan=${encodeURIComponent(name)}` })
    await until(() => document.activeElement === field(selector), `the cursor on ${selector}`)
    expect(step()).toBe(at)
  })
})
