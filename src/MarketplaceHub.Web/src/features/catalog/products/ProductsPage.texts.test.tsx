import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// The delete window's texts and the cross-page selection line. 502 colour cards in 501 models (the first two share one),
// so the two counts differ and a delete goes in two requests of which the second fails.
const card = (index: number) => {
  const id = `p${index}`
  const modelCode = `RYP${index === 2 ? 1 : index}`
  return {
    id, title: `Ürün ${index}`, description: '', brandId: 'b1', categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-11-01T00:00:00Z', version: 3,
    variants: [{ id: `${id}-v1`, sku: `${id}-S`, modelCode, optionSignature: 'Beden:S', status: 'ACTIVE', version: 1, onHand: 4, available: 4, salePrice: 450, listPrice: 500, currency: 'TRY', options: { Beden: 'S' }, productId: id }],
    primaryImageUrl: null, totalStock: 4, startingPrice: 450, currency: 'TRY', modelCode, activePlatforms: [], platformStatuses: [], categoryPath: 'Giyim', hasCustomMediaOrder: false
  }
}
const everything = Array.from({ length: 502 }, (_, index) => card(index + 1))
const deletes: number[] = []

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string, init?: RequestInit) => {
    if (path === '/products/delete-preview') return { pendingJobCount: 0 }
    if (path === '/products/bulk-delete') {
      deletes.push((JSON.parse(String(init?.body)) as { productIds: string[] }).productIds.length)
      if (deletes.length > 1) throw new TypeError('Failed to fetch')
      return { deletedCount: 500, cancelledJobCount: 0 }
    }
    if (path.startsWith('/products/summary')) return { totalCount: 501, activeCount: 501, outOfStockCount: 0, lowStockCount: 0, platforms: [] }
    if (path.startsWith('/products?')) {
      if (new URLSearchParams(path.split('?')[1]).get('limit') === '1') return { items: [], nextCursor: null, hasMore: false, totalCount: 0 }
      return { items: everything.slice(0, 3), nextCursor: 'cursor-2', hasMore: true, totalCount: 501 }
    }
    if (path.startsWith('/jobs')) return []
    if (path.startsWith('/connections')) return { items: [], nextCursor: null, hasMore: false }
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async (path: string) => ({ items: path.startsWith('/products?') ? everything : [], nextCursor: null, hasMore: false })) }
})

import { ProductsPage } from './ProductsPage'
import { settleWhileBusy } from '../../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient

beforeEach(async () => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  localStorage.clear()
  deletes.length = 0
  container = document.createElement('div')
  document.body.append(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['me'], { id: 'u1', email: 'a@example.test', displayName: 'A', role: 'OWNER', state: 'ACTIVE', tenantId: 't1' })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/products']}><ProductsPage /></MemoryRouter></QueryClientProvider>) })
  await until(() => Boolean(container.textContent?.includes('Ürün 3')))
})
afterEach(() => { act(() => root.unmount()); container.remove() })

async function until(test: () => boolean, timeoutMs = 3000) {
  const started = Date.now()
  while (!test()) {
    if (Date.now() - started > timeoutMs) throw new Error('Timed out waiting for the products list.')
    await settleWhileBusy(client, 1, 5)
  }
}
const tick = (title: string) => act(() => container.querySelector<HTMLInputElement>(`input[aria-label="${title} ürün grubunu seç"]`)!.click())
const line = () => container.querySelector('.rr-xsel > span')?.textContent
const lineButton = () => container.querySelector<HTMLButtonElement>('.rr-xsel button')!
const dialog = () => document.body.querySelector<HTMLElement>('[role="dialog"][aria-label^="Ürün"]')!
// The warning box: the product's (or the selection's) name, then the sentence.
const description = () => dialog().querySelector('.rr-callout.rr-danger > span')?.textContent
async function selectEverything() {
  tick('Ürün 3')
  await act(async () => { lineButton().click() })
  await until(() => Boolean(line()?.startsWith('Tüm modeller seçildi.')))
}
const menuItem = (scope: ParentNode, label: RegExp) => Array.from(scope.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => label.test(item.textContent ?? ''))!

describe('ProductsPage selection line across pages', () => {
  it('counts the picked models and offers all of them, then counts the colour cards of all', async () => {
    // The pager counts what the list head counts: models.
    expect(container.querySelector('.rr-pager-sum')?.textContent).toMatch(/ \/ 501 model$/)
    tick('Ürün 3')
    expect(line()).toBe('1 model seçildi. Diğer sayfalardaki modeller seçime dahil değil.')
    expect(lineButton().textContent).toBe('Tüm 501 Modeli Seç')
    await act(async () => { lineButton().click() })
    await until(() => Boolean(line()?.startsWith('Tüm modeller seçildi.')))
    expect(line()).toBe('Tüm modeller seçildi. 502 renk kartı toplu işlemlere dahil.')
  })
})

describe('ProductsPage delete window texts', () => {
  it('names the window Katalogdan Sil and says one colour card goes', async () => {
    const row = Array.from(container.querySelectorAll('tbody tr')).find(item => item.textContent?.includes('Ürün 3'))!
    act(() => row.querySelector<HTMLButtonElement>('.rr-actcell .rr-trigger')!.click())
    act(() => menuItem(row, /Ürünü Sil/u).click())
    expect(dialog().querySelector('.rr-crumb')?.textContent).toBe('Katalogdan Sil')
    expect(dialog().textContent).toContain('Bu işlem ürünü panelin kataloğundan kalıcı olarak kaldırır ve geri alınamaz. Sipariş geçmişi korunur; pazaryeri ilanı otomatik olarak silinmez.')
    expect(description()).toBe('Ürün 3Bir renk kartı ve ona bağlı varyantlar silinecek.')
  })

  it('says after a part-way delete how many colour cards went and how many stayed', async () => {
    await selectEverything()
    act(() => container.querySelector<HTMLButtonElement>('.rr-pbulk .pbulk-open')!.click())
    act(() => menuItem(container, /Seçili Ürünleri Sil/u).click())
    await act(async () => { Array.from(dialog().querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent === '502 Kaydı Sil')!.click() })
    await until(() => Boolean(description()?.includes('silinmedi')))
    expect(deletes).toEqual([500, 2])
    expect(description()).toBe('501 Model500 renk kartı silindi; kalan 2 renk kartı silinmedi.')
  })
})
