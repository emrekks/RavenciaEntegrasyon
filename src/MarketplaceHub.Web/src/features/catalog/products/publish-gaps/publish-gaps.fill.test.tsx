import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { testConnection } from '../../../../test/connection'

vi.mock('../../../../shared/api', async original => (await import('../../../../test/publish-gaps-world')).worldApi(await original<typeof import('../../../../shared/api')>()))

// The product's own form has its tests (ProductEditorWindow.test.tsx); here only which product and field it opens on, and its closing after a save.
vi.mock('../../product-editor/ProductEditorWindow', () => ({
  default: ({ productId, field, onClose }: { productId: string; field: string; onClose: (saved: boolean) => void }) =>
    <div role="dialog" aria-modal="true" className="editor-window" data-place={`${productId}:${field}`}><button type="button" onClick={() => onClose(true)}>Kaydedip Kapat</button></div>
}))

import { queryKeys } from '../../../../shared/api/query-keys'
import { resetWorld, world } from '../../../../test/publish-gaps-world'
import { WithToasts, footLine, panel, selectSide, sideLabels, stepHead, stepNote, stepState, stepTitles, toasts } from '../../../../test/publish-gaps-ui'
import { settleWhileBusy } from '../../../../test/render'
import { BulkPublishDialog } from '../BulkPublishDialog'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

// "Ürün Bilgileri › Doldur": Materyal is required in both panel categories; MZ02 has it, MZ01 (two colours, Bluz) and MZ03 (Gömlek) do
// not. Both stores have their categories; XL is not mapped on Trendyol.
const stores = [testConnection({ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağaza', status: 'ACTIVE' }), testConnection({ id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada Mağaza', status: 'ACTIVE' })]
let main: HTMLElement
let root: Root
let client: QueryClient

beforeEach(() => {
  resetWorld({ material: true, mapped: new Map([['ty:bluz', '10'], ['ty:gomlek', '20'], ['hb:bluz', '10'], ['hb:gomlek', '20']]), values: new Set(['hb']) })
  world.products.b1 = { ...world.products.b1, attributes: [{ attributeId: 'materyal', valueId: 'materyal-Keten' }] }
  toasts.length = 0
  main = document.createElement('main'); document.body.append(main); root = createRoot(main)
})
afterEach(() => { act(() => root.unmount()); main.remove() })

const settle = () => settleWhileBusy(client, 8, 5)
async function open(role = 'OWNER') {
  await Promise.all([import('../BulkPublishPlatformCard'), import('./PublishGapsTab'), import('./FieldFillWindow')])
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role })
  await act(async () => {
    root.render(<QueryClientProvider client={client}><WithToasts>
      <BulkPublishDialog productIds={['a1', 'a2', 'b1', 'c1']} cardCount={3} connections={stores} products={[]} onClose={vi.fn()} onDone={vi.fn()} />
    </WithToasts></QueryClientProvider>)
  })
  await settle()
  act(() => document.querySelector<HTMLButtonElement>('[role="tab"][data-tab="gaps"]')!.click())
}
const press = async (element: HTMLElement) => { await act(async () => { element.click() }); await settle() }
const table = (label: string) => panel().querySelector<HTMLElement>(`.pg-ptable[aria-label="${label}"]`)
const row = (label: string, code: string) => table(label)?.querySelector<HTMLElement>(`.pg-prow[aria-label="${code}"]`) ?? null
const fill = (label: string, code: string) => [...row(label, code)?.querySelectorAll('button') ?? []].find(item => item.textContent === 'Doldur')
const fillAll = (label: string) => table(label)?.querySelector<HTMLButtonElement>(`.pg-step-save button[aria-label^="${label}:"]`) ?? null
const hint = (label: string) => table(label)!.querySelector('.pg-step-save small')!.textContent
const dialog = () => document.querySelector<HTMLElement>('.mf-dialog')
const inDialog = (text: string) => [...dialog()!.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.startsWith(text))!
async function choose(index: number, value: string) {
  await press([...dialog()!.querySelectorAll<HTMLElement>('.pm-trigger')][index])
  await press([...document.querySelectorAll<HTMLElement>('.mf-list [role="option"]')].find(option => option.textContent === value)!)
}
const readProducts = () => world.calls.filter(call => /^GET \/products\/\w+$/.test(call))
const gapCount = () => document.querySelector('[role="tab"][data-tab="gaps"]')!.textContent

describe('Eksikleri Gider › Ürün Bilgileri', () => {
  it('lists what the products lack once for every store, a row per model with its picture', async () => {
    await open()
    // Trendyol's values, and Materyal once however many stores wait for it.
    expect(gapCount()).toBe('Eksikleri Gider2')
    expect(sideLabels()).toEqual(['Trendyol: 2 adım kaldı', 'Hepsiburada: 1 adım kaldı', 'Ürün Bilgileri: 2 ürün eksik'])
    // A store's own list names it too, as its "Ürün Bilgisi" step.
    expect(stepTitles()).toEqual(['Kategori', 'Beden Değerleri', 'Ürün Bilgisi'])
    expect(stepNote('Ürün Bilgisi')).toBe('2 ürünün Materyal bilgisi boş')
    // The shared item uses the Ürünler menu's icon.
    expect(panel().querySelector('.pg-side-item:last-child .pg-side-icon svg')).not.toBeNull()
    selectSide('Ürün Bilgileri')
    expect(stepTitles()).toEqual(['Materyal'])
    expect(stepNote('Materyal')).toBe('Panelde zorunlu.')
    expect([...table('Materyal')!.querySelectorAll('.pg-prow:not(.is-head)')].map(item => [item.getAttribute('aria-label'), item.querySelector('.pg-state')!.textContent])).toEqual([
      ['MZ01', 'Materyal boş'], ['MZ03', 'Materyal boş']
    ])
    expect(row('Materyal', 'MZ01')!.querySelector('a.pg-thumb img')!.getAttribute('src')).toContain('cdn.example/a.jpg')
    expect(hint('Materyal')).toBe('Doldur, ürünün Materyal alanına yazar ve hemen yeniden kontrol eder.')
    expect(footLine()).toBe('Ürün bilgileri için 0 / 1 adım tamam')
  })

  it('fills both models at once, in one request, and checks only their records again', async () => {
    await open()
    selectSide('Ürün Bilgileri')
    expect(fillAll('Materyal')!.textContent).toBe('İkisini Birden Doldur')
    await press(fillAll('Materyal')!)
    expect(dialog()!.querySelector('.rr-m-head')!.textContent).toContain('2 Model')
    expect(dialog()!.querySelector('.mf-form')!.textContent).toContain('Panelde zorunlu.')
    await choose(0, 'Pamuk')
    world.calls = []
    await press(inDialog('Kaydet'))
    expect(world.posts).toEqual([{ path: '/products/bulk-attribute', body: {
      attributeId: 'materyal', items: [{ productIds: ['a1', 'a2', 'c1'], values: [{ valueId: 'materyal-Pamuk', textValue: null, numberValue: null, booleanValue: null }] }]
    } }])
    expect(dialog()).toBeNull()
    expect(toasts).toEqual(['Materyal 2 modele yazıldı.'])
    // The step stays, ticked; the shared item is ready and the tab counts Trendyol's values only.
    expect(stepTitles()).toEqual(['Materyal'])
    expect(stepState('Materyal')).toBe('is-done')
    expect(footLine()).toBe('Ürün bilgileri için 1 / 1 adım tamam')
    expect(sideLabels()[2]).toBe('Ürün Bilgileri: Hazır')
    expect(gapCount()).toBe('Eksikleri Gider1')
    expect(readProducts().sort()).toEqual(['GET /products/a1', 'GET /products/a2', 'GET /products/c1'])
    expect(world.calls.filter(call => !call.startsWith('GET'))).toEqual(['POST /products/bulk-attribute'])
  })

  it('fills one model from its own row', async () => {
    await open()
    selectSide('Ürün Bilgileri')
    await press(fill('Materyal', 'MZ03')!)
    expect(dialog()!.querySelector('.rr-m-head')!.textContent).toContain('MZ03')
    await choose(0, 'Keten')
    await press(inDialog('Kaydet'))
    expect((world.posts[0].body.items as Array<{ productIds: string[] }>).map(item => item.productIds)).toEqual([['c1']])
    expect(row('Materyal', 'MZ03')).toBeNull()
    expect(row('Materyal', 'MZ01')).not.toBeNull()
    expect(fillAll('Materyal')).toBeNull()
  })

  it('takes a value per model; a refused one stays in its row with its reason and is not read again', async () => {
    world.refusedModels = { MZ03: 'İşlem sırasında başka bir kayıtla değişti; yazılmadı.' }
    await open()
    selectSide('Ürün Bilgileri')
    await press(fillAll('Materyal')!)
    await press(inDialog('Modele Göre'))
    await choose(0, 'Pamuk')
    await choose(1, 'Keten')
    world.calls = []
    await press(inDialog('Kaydet (2)'))
    expect((world.posts[0].body.items as Array<{ productIds: string[] }>).map(item => item.productIds)).toEqual([['a1', 'a2'], ['c1']])
    expect(dialog()!.querySelector('.rr-m-head')!.textContent).toContain('MZ03')
    expect(readProducts().sort()).toEqual(['GET /products/a1', 'GET /products/a2'])
    await press(inDialog('Vazgeç'))
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 250)) })
    expect(dialog()).toBeNull()
    expect(row('Materyal', 'MZ01')).toBeNull()
    expect(row('Materyal', 'MZ03')!.querySelector('[role="alert"]')!.textContent).toBe('MZ03: İşlem sırasında başka bir kayıtla değişti; yazılmadı.')
    expect(toasts).toEqual(['Materyal 1 modele yazıldı, 1 modele yazılamadı; nedeni satırında.'])
    // The next try writes it, and the reason goes with the row.
    world.refusedModels = {}
    await press(fill('Materyal', 'MZ03')!)
    await choose(0, 'Keten')
    await press(inDialog('Kaydet'))
    expect(table('Materyal')).toBeNull()
    expect(panel().querySelector('[role="alert"]')).toBeNull()
  })

  it('keeps a reason when nothing at all could be written', async () => {
    world.refusedModels = { MZ01: 'Değişti.', MZ03: 'Değişti.' }
    await open()
    selectSide('Ürün Bilgileri')
    await press(fillAll('Materyal')!)
    await choose(0, 'Pamuk')
    world.calls = []
    await press(inDialog('Kaydet'))
    expect(readProducts()).toEqual([])
    expect([...table('Materyal')!.querySelectorAll('[role="alert"]')].map(item => item.textContent)).toEqual(['MZ01: Değişti.', 'MZ03: Değişti.'])
    expect(toasts).toEqual(['Materyal 2 modele yazılamadı; nedeni satırında.'])
  })

  it('keeps the choices not saved yet through the window, its save and the check after it', async () => {
    await open()
    const xl = () => document.querySelector<HTMLButtonElement>('.vp-trigger[aria-label="XL için Trendyol Beden değeri"]')!
    await press(xl())
    await press([...document.querySelectorAll<HTMLButtonElement>('.vp-list [role="option"]')].find(item => item.textContent === 'XL')!)
    selectSide('Ürün Bilgileri')
    await press(fillAll('Materyal')!)
    await choose(0, 'Pamuk')
    await press(inDialog('Kaydet'))
    selectSide('Trendyol')
    expect(xl().textContent).toBe('XL')
    expect(stepState('Ürün Bilgisi')).toBe('is-done')
    expect(document.querySelector('.bulk-publish-foot .pg-unsaved')!.textContent).toBe('1 seçim kaydedilmedi')
    expect(world.calls.some(call => call.startsWith('PUT'))).toBe(false)
  })

  it('opens the product’s form over the window for a field only it holds, and checks the product again after a save there', async () => {
    world.products.c1 = { ...world.products.c1, description: '' }
    await open()
    selectSide('Ürün Bilgileri')
    expect(stepTitles()).toEqual(['Materyal', 'Açıklama'])
    act(() => stepHead('Açıklama').click())
    expect(fill('Açıklama', 'MZ03')).toBeUndefined()
    expect(hint('Açıklama')).toBe('Ürünün formu bu pencerenin üstünde açılır; kaydedip kapatınca yeniden kontrol edilir.')
    expect(panel().querySelector('a.pg-button')).toBeNull()
    await press(row('Açıklama', 'MZ03')!.querySelector<HTMLButtonElement>('button.pg-button')!)
    const editor = () => document.querySelector<HTMLElement>('.editor-window')
    expect(editor()!.dataset.place).toBe('c1:description')
    // Saved there: only that model's records are read again, the gap is gone and the window is where it was.
    world.products.c1 = { ...world.products.c1, description: 'Pamuklu gömlek' }
    world.calls.length = 0
    await press(editor()!.querySelector('button')!)
    expect(editor()).toBeNull()
    expect(readProducts()).toEqual(['GET /products/c1'])
    expect(row('Açıklama', 'MZ03')).toBeNull()
    expect(document.querySelector('[role="tab"][data-tab="gaps"]')!.getAttribute('aria-selected')).toBe('true')
  })

  it('gives a role that may not write a whole model the product’s form instead', async () => {
    await open('OPERATIONS')
    selectSide('Ürün Bilgileri')
    expect(fill('Materyal', 'MZ01')).toBeUndefined()
    expect(fillAll('Materyal')).toBeNull()
    expect(hint('Materyal')).toBe('Ürünün formu bu pencerenin üstünde açılır; kaydedip kapatınca yeniden kontrol edilir.')
    expect([...table('Materyal')!.querySelectorAll('button.pg-button')].map(button => button.getAttribute('aria-label'))).toEqual(['MZ01: ürünü aç', 'MZ03: ürünü aç'])
    await press(table('Materyal')!.querySelector<HTMLButtonElement>('button.pg-button')!)
    expect(document.querySelector<HTMLElement>('.editor-window')!.dataset.place).toBe('a1:attribute:materyal')
    await press(document.querySelector<HTMLButtonElement>('.editor-window button')!)
    // The mappings stay this role's to save.
    selectSide('Trendyol')
    expect(document.querySelector('.vp-trigger')).not.toBeNull()
  })
})
