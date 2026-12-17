import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { testConnection } from '../../../../test/connection'

vi.mock('../../../../shared/api', async original => (await import('../../../../test/publish-gaps-world')).worldApi(await original<typeof import('../../../../shared/api')>()))

import { queryKeys } from '../../../../shared/api/query-keys'
import { resetWorld, world } from '../../../../test/publish-gaps-world'
import { settleWhileBusy } from '../../../../test/render'
import { BulkPublishDialog } from '../BulkPublishDialog'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

// "Doldur" of "Eksikleri Gider": Materyal is required in both panel categories; MZ02 has it, MZ01 (two colours, Bluz) and MZ03
// (Gömlek) do not. Both stores have their categories; XL is not mapped on Trendyol.
const stores = [testConnection({ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağaza', status: 'ACTIVE' }), testConnection({ id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada Mağaza', status: 'ACTIVE' })]
let main: HTMLElement
let root: Root
let client: QueryClient

beforeEach(() => {
  resetWorld({ material: true, mapped: new Map([['ty:bluz', '10'], ['ty:gomlek', '20'], ['hb:bluz', '10'], ['hb:gomlek', '20']]), values: new Set(['hb']) })
  world.products.b1 = { ...world.products.b1, attributes: [{ attributeId: 'materyal', valueId: 'materyal-Keten' }] }
  main = document.createElement('main'); document.body.append(main); root = createRoot(main)
})
afterEach(() => { act(() => root.unmount()); main.remove() })

const settle = () => settleWhileBusy(client, 8, 5)
async function open(role = 'OWNER') {
  await Promise.all([import('../BulkPublishPlatformCard'), import('./PublishGapsTab'), import('./FieldFillWindow')])
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role })
  await act(async () => {
    root.render(<QueryClientProvider client={client}>
      <BulkPublishDialog productIds={['a1', 'a2', 'b1', 'c1']} cardCount={3} connections={stores} products={[]} onClose={vi.fn()} onDone={vi.fn()} />
    </QueryClientProvider>)
  })
  await settle()
  act(() => document.querySelector<HTMLButtonElement>('[role="tab"][data-tab="gaps"]')!.click())
}
const press = async (element: HTMLElement) => { await act(async () => { element.click() }); await settle() }
const panel = () => document.querySelector('.publish-gaps')!
const foot = () => document.querySelector('.bulk-publish-foot')!.textContent
const row = (label: string) => panel().querySelector<HTMLElement>(`.pg-product[aria-label="${label}"]`)
const fill = (label: string) => [...row(label)?.querySelectorAll('button') ?? []].find(item => item.textContent === 'Doldur')
const hint = () => [...panel().querySelectorAll('.pg-section > header')].find(item => item.textContent!.includes('Boş Ürün Bilgileri'))!.querySelector('p')!.textContent
const dialog = () => document.querySelector<HTMLElement>('.mf-dialog')
const inDialog = (text: string) => [...dialog()!.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.startsWith(text))!
async function choose(index: number, value: string) {
  await press([...dialog()!.querySelectorAll<HTMLElement>('.pm-trigger')][index])
  await press([...document.querySelectorAll<HTMLElement>('.mf-list [role="option"]')].find(option => option.textContent === value)!)
}
const readProducts = () => world.calls.filter(call => /^GET \/products\/\w+$/.test(call))
const gapCount = () => document.querySelector('[role="tab"][data-tab="gaps"]')!.textContent

describe('Eksikleri Gider › Doldur', () => {
  it('asks for one field once for models of two categories, writes them in one request and checks only their records again', async () => {
    await open()
    expect(gapCount()).toBe('Eksikleri Gider2')
    expect(row('Materyal')!.textContent).toContain('2 modelde boş')
    expect(hint()).toBe('Burada doldurulur')
    await press(fill('Materyal')!)
    expect(dialog()!.querySelector('.rr-m-head')!.textContent).toContain('2 Model')
    expect(dialog()!.querySelector('.mf-form')!.textContent).toContain('Panelde zorunlu.')
    await choose(0, 'Pamuk')
    world.calls = []
    await press(inDialog('Kaydet'))
    expect(world.posts).toEqual([{ path: '/products/bulk-attribute', body: {
      attributeId: 'materyal', items: [{ productIds: ['a1', 'a2', 'c1'], values: [{ valueId: 'materyal-Pamuk', textValue: null, numberValue: null, booleanValue: null }] }]
    } }])
    expect(dialog()).toBeNull()
    expect(row('Materyal')).toBeNull()
    expect(gapCount()).toBe('Eksikleri Gider1')
    expect(foot()).toContain('Materyal 2 modele yazıldı.')
    // MZ02 is not read again, and nothing but the one write was sent.
    expect(readProducts().sort()).toEqual(['GET /products/a1', 'GET /products/a2', 'GET /products/c1'])
    expect(world.calls.filter(call => !call.startsWith('GET'))).toEqual(['POST /products/bulk-attribute'])
  })

  it('takes a value per model; a refused one stays in the row with its reason and is not read again', async () => {
    world.refusedModels = { MZ03: 'İşlem sırasında başka bir kayıtla değişti; yazılmadı.' }
    await open()
    await press(fill('Materyal')!)
    await press(inDialog('Modele Göre'))
    await choose(0, 'Pamuk')
    await choose(1, 'Keten')
    world.calls = []
    await press(inDialog('Kaydet (2)'))
    expect((world.posts[0].body.items as Array<{ productIds: string[] }>).map(item => item.productIds)).toEqual([['a1', 'a2'], ['c1']])
    expect(dialog()!.querySelector('.rr-m-head')!.textContent).toContain('MZ03')
    expect(readProducts().sort()).toEqual(['GET /products/a1', 'GET /products/a2'])
    // One field, one row, also while its models are filled one by one.
    expect(gapCount()).toBe('Eksikleri Gider2')
    await press(inDialog('Vazgeç'))
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 250)) })
    expect(dialog()).toBeNull()
    expect(row('Materyal')!.textContent).toContain('1 modelde boş')
    expect(row('Materyal')!.querySelector('[role="alert"]')!.textContent).toBe('MZ03: İşlem sırasında başka bir kayıtla değişti; yazılmadı.')
    expect(foot()).toContain('Materyal 1 modele yazıldı, 1 modele yazılamadı; nedeni satırında.')
    // The next try writes it, and the reason goes with the row.
    world.refusedModels = {}
    await press(fill('Materyal')!)
    await choose(0, 'Keten')
    await press(inDialog('Kaydet'))
    expect(row('Materyal')).toBeNull()
    expect(panel().querySelector('[role="alert"]')).toBeNull()
  })

  it('keeps a reason when nothing at all could be written', async () => {
    world.refusedModels = { MZ01: 'Değişti.', MZ03: 'Değişti.' }
    await open()
    await press(fill('Materyal')!)
    await choose(0, 'Pamuk')
    world.calls = []
    await press(inDialog('Kaydet'))
    expect(readProducts()).toEqual([])
    expect([...row('Materyal')!.querySelectorAll('[role="alert"]')].map(item => item.textContent)).toEqual(['MZ01: Değişti.', 'MZ03: Değişti.'])
    expect(foot()).toContain('Materyal 2 modele yazılamadı; nedeni satırında.')
  })

  it('keeps the choices not saved yet through the window, its save and the check after it', async () => {
    await open()
    const xl = () => document.querySelector<HTMLButtonElement>('.vp-trigger[aria-label="XL için Trendyol Beden değeri"]')!
    await press(xl())
    await press([...document.querySelectorAll<HTMLButtonElement>('.vp-list [role="option"]')].find(item => item.textContent === 'XL')!)
    await press(fill('Materyal')!)
    await choose(0, 'Pamuk')
    await press(inDialog('Kaydet'))
    expect(row('Materyal')).toBeNull()
    expect(xl().textContent).toBe('XL')
    expect(foot()).toContain('1 seçim kaydedilmedi')
    expect(world.calls.some(call => call.startsWith('PUT'))).toBe(false)
  })

  it('sends a field only the product’s form holds there, on that field, beside the ones filled here', async () => {
    world.products.c1 = { ...world.products.c1, description: '' }
    await open()
    expect(hint()).toBe('Doldur ile burada doldurulur; ötekiler için ürün yeni sekmede açılır')
    expect(fill('Açıklama')).toBeUndefined()
    const link = row('Açıklama')!.querySelector<HTMLAnchorElement>('a.pg-button')!
    expect([link.textContent, link.getAttribute('href'), link.target]).toEqual(['Ürünü Aç', '/products/c1?alan=description', '_blank'])
  })

  it('gives a role that may not write a whole model the product’s form instead', async () => {
    await open('OPERATIONS')
    expect(fill('Materyal')).toBeUndefined()
    expect(hint()).toBe('Ürün yeni sekmede açılır, bu pencere açık kalır')
    expect([...row('Materyal')!.querySelectorAll('a')].map(link => [link.textContent, link.getAttribute('href')])).toEqual([
      ['MZ01', '/products/a1?alan=attribute%3Amateryal'], ['MZ03', '/products/c1?alan=attribute%3Amateryal']
    ])
    // The mappings stay this role's to save.
    expect(document.querySelector('.vp-trigger')).not.toBeNull()
  })
})
