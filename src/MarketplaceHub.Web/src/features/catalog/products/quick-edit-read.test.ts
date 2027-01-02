import { afterEach, beforeEach, expect, it, vi } from 'vitest'

vi.mock('../../../shared/api', async importOriginal => ({ ...await importOriginal<typeof import('../../../shared/api')>(), hubApi: vi.fn() }))

import { hubApi } from '../../../shared/api'
import type { Product } from '../shared'
import { testProduct, testVariant } from '../../../test/product'
import { readQuickEditCards } from './quick-edit-read'

// 9 models of 2 colour cards each, as the server has them (price 200) and as the list's page holds them (price 100).
const family = (model: number) => [`m${model}-a`, `m${model}-b`]
const own = (id: string, price: number) => [testVariant({ id: `${id}-v`, productId: id, sku: id, defaultListPrice: price, defaultSalePrice: price })]
const card = (id: string, price: number, variants = own(id, price)): Product => testProduct({ id, title: id, familyKey: id.slice(0, 2), familyProductIds: family(Number(id[1])), familyVersions: {}, variants })
const ids = Array.from({ length: 9 }, (_, model) => family(model)).flat()
const pageCopyOf = (id: string) => card(id, 100)
const prices = (products: Product[]) => products.map(product => [product.id, product.variants.filter(variant => variant.productId === product.id).map(variant => variant.defaultSalePrice)])
let lost: ReadonlySet<string> = new Set()
let viewsFail = false
let calls: string[] = []
let running = 0; let most = 0

beforeEach(() => {
  lost = new Set(); viewsFail = false; calls = []; running = 0; most = 0
  vi.mocked(hubApi).mockImplementation((async (path: string, init?: RequestInit) => {
    calls.push(path)
    if (path === '/products/views') {
      if (viewsFail) throw new Error('down')
      const asked = (JSON.parse(String(init?.body)) as { productIds: string[] }).productIds.filter(id => !lost.has(id))
      return { items: asked.map(id => card(id, 200)), siblings: asked.flatMap(id => family(Number(id[1])).filter(other => other !== id).map(other => ({ productId: other, variants: own(other, 200) }))) }
    }
    const id = path.split('/').pop()!
    most = Math.max(most, ++running); await new Promise(resolve => setTimeout(resolve, 1)); running -= 1
    if (lost.has(id)) throw new Error('not found')
    return card(id, 200, family(Number(id[1])).flatMap(other => own(other, 200)))
  }) as typeof hubApi)
})
afterEach(() => { vi.mocked(hubApi).mockReset() })
const read = (asked: string[]) => readQuickEditCards(asked, new AbortController().signal, pageCopyOf)

it('reads several models six to a request, every card with its own rows', async () => {
  const products = await read(ids)
  expect(calls).toEqual(['/products/views', '/products/views'])
  expect(prices(products)).toEqual(ids.map(id => [id, [200]]))
})

it('reads one model by its id', async () => {
  expect(prices(await read(['m0-a', 'm0-b']))).toEqual([['m0-a', [200]], ['m0-b', [200]]])
  expect(calls).toEqual(['/products/m0-a'])
})

it('asks by id for what the shared read did not answer, and keeps the page copy only of a card nobody answers', async () => {
  viewsFail = true
  expect(prices(await read(ids))).toEqual(ids.map(id => [id, [200]]))
  expect(most).toBe(6)
  viewsFail = false; lost = new Set(['m1-a', 'm1-b'])
  expect(prices(await read(ids))).toEqual(ids.map(id => [id, [lost.has(id) ? 100 : 200]]))
})
