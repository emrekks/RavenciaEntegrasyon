import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { testConnection } from '../../../test/connection'
import { testProduct, testVariant, testVariantPlatformStatus } from '../../../test/product'

// "Platformlarda Yayınla" on a model of 17 colour cards and 6 stores, as the owner's phone opened it on 22 Dec 2026: 102 status reads at
// once, and three rounds of the send's check of which only the last was used. Every request is recorded, with whether it was dropped.
const world = vi.hoisted(() => ({
  requests: [] as Array<{ path: string; body: string; aborted: boolean }>,
  // Per store: how many of the model's variants it holds, and its status record of each card.
  linked: {} as Record<string, string[]>, status: {} as Record<string, Record<string, unknown>>, product: null as unknown
}))
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const value = (id: string, text: string) => ({ id, value: text, sortOrder: 0, isActive: true })
  const requirement = (id: string, name: string, role: string, values: string[]) => ({
    attributeId: id, isRequired: true, allowsCustomValue: false, displayOrder: 1, role,
    attribute: { id, code: id, name, dataType: 'SINGLE_SELECT', isActive: true, version: 1, values: values.map(text => value(`${id}-${text}`, text)) }
  })
  const answer = async (path: string, init?: RequestInit) => {
    if (path === '/products/publication-readiness') return (await import('../../../test/publication-readiness-answers')).everyCardReady(init)
    if (path === '/products/p0') return world.product
    if (path.startsWith('/catalog/categories/c1/attribute-requirements')) return [requirement('renk', 'Renk', 'OPTION', ['Renk 0', 'Renk 1']), requirement('beden', 'Beden', 'OPTION', ['S', 'M']), requirement('web', 'Web Color', 'WEB_COLOR', ['Mavi'])]
    const status = /^\/products\/(.+)\/publication-status\/(.+)$/.exec(path)
    if (status) return { connectionId: status[2], actualStatus: 'UNKNOWN', lastJobStatus: null, profileId: null, ...world.status[`${status[1]}:${status[2]}`] }
    if (path.startsWith('/mappings/categories/')) return null
    if (path.includes('/capabilities') || path.includes('/attribute-defaults')) return []
    if (path === '/catalog/variant-codes/taken') return { items: [] }
    return null
  }
  const respond = async (path: string, init?: RequestInit) => {
    const request = { path, body: String(init?.body ?? ''), aborted: false }
    world.requests.push(request)
    const signal = init?.signal
    await new Promise<void>((resolve, reject) => {
      const timer = setTimeout(resolve, path === '/products/publication-readiness' ? 60 : 5)
      signal?.addEventListener('abort', () => { request.aborted = true; clearTimeout(timer); reject(new DOMException('aborted', 'AbortError')) })
    })
    return answer(path, init)
  }
  const lists: Record<string, unknown[]> = {
    '/connections': [],
    '/catalog/categories': [{ id: 'c1', name: 'Elbise', isLeaf: true, isActive: true, path: 'Elbise', depth: 0, version: 1 }],
    '/catalog/brands': [{ id: 'b1', name: 'Ravencia', isActive: true, version: 1 }]
  }
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(async (path: string) => ({ items: path.startsWith('/connections') ? connections : Object.entries(lists).find(([key]) => path.startsWith(key))?.[1] ?? [], nextCursor: null, hasMore: false })) }
})

import { cleanup, render, settleWhileBusy, until } from '../../../test/render'
import { NewProductPage } from './ProductEditorPages'

const colours = Array.from({ length: 17 }, (_, index) => `p${index}`)
const stores = ['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY']
const connections = stores.map(code => testConnection({ id: code, platformCode: code, displayName: code, status: 'ACTIVE', externalWritesEnabled: true }))
const model = () => testProduct({
  id: 'p0', version: 1, title: 'Elbise', description: 'Uzun', brandId: 'b1', categoryId: 'c1', status: 'ACTIVE', modelCode: 'M1', familyProductIds: colours,
  variants: colours.flatMap((card, index) => ['S', 'M'].map(size => testVariant({
    id: `${card}-${size}`, productId: card, sku: `${card}-${size}`, barcode: `${card}${size}`, modelCode: 'M1', optionSignature: `Renk: Renk ${index} | Beden: ${size}`, options: { Renk: `Renk ${index}`, Beden: size },
    defaultListPrice: 120, defaultSalePrice: 100, listPrice: 120, salePrice: 100, onHand: 3,
    platformStatuses: stores.map(code => testVariantPlatformStatus({ platform: code, platformCode: code, connectionId: code, isLinked: Boolean(world.linked[code]?.includes(card)), isMatched: Boolean(world.linked[code]?.includes(card)) }))
  })))
})

let client: QueryClient
beforeEach(() => {
  world.requests.length = 0; world.linked = {}; world.status = {}
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
})
afterEach(() => cleanup())

async function open() {
  world.product = model()
  render(<QueryClientProvider client={client}><MemoryRouter><main><NewProductPage editProductId="p0" publishOnly /></main></MemoryRouter></QueryClientProvider>)
  await until(() => document.querySelectorAll('article.publish-platform-card').length === 6 && !document.querySelector('article.is-settling'), 'the cards to show their state')
  await settleWhileBusy(client, 4, 20)
}
const statusReads = () => world.requests.filter(request => request.path.includes('/publication-status/'))
const checks = () => world.requests.filter(request => request.path === '/products/publication-readiness')

// The whole editor with 17 cards and 6 stores: a loaded machine needs more than the default 5 s.
describe('the requests of Platformlarda Yayınla as it opens', { timeout: 20_000 }, () => {
  it('asks the send once a store and drops no answer', async () => {
    await open()
    // PttAVM's card first reads its colours' statuses, so its question may come after the others'.
    const asked = checks().map(check => [JSON.parse(check.body).connectionIds[0], JSON.parse(check.body).productIds.length, check.aborted] as const)
    expect(asked.sort(([left], [right]) => stores.indexOf(left) - stores.indexOf(right))).toEqual(stores.map(code => [code, 17, false]))
  })

  it('reads the other colour cards only on the stores whose card rests on them', async () => {
    // Trendyol holds every card, Hepsiburada two of them, n11 none; Pazarama has this card live without a link; PttAVM has no record of it.
    world.linked = { TRENDYOL: colours, HEPSIBURADA: ['p0', 'p1'] }
    for (const code of ['TRENDYOL', 'HEPSIBURADA', 'PAZARAMA']) world.status[`p0:${code}`] = { actualStatus: 'LIVE', profileId: 'l0' }
    world.status['p3:PAZARAMA'] = { actualStatus: 'LIVE', profileId: 'l3' }
    await open()
    const reads = (code: string) => statusReads().filter(request => request.path.endsWith(`/${code}`)).length
    expect(stores.map(code => [code, reads(code)])).toEqual([['TRENDYOL', 1], ['HEPSIBURADA', 1], ['N11', 1], ['PAZARAMA', 17], ['PTTAVM', 17], ['SHOPIFY', 1]])
    expect(new Set(statusReads().map(request => request.path)).size).toBe(statusReads().length)
    const card = (code: string) => [...document.querySelectorAll('article.publish-platform-card')].find(item => item.textContent?.includes(code))!.textContent
    expect(card('HEPSIBURADA')).toContain('4/34')
    expect(card('PAZARAMA')).toContain('2/17')
  })
})
