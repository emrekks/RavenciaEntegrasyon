import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// Two checks at once (a mapping saved while the products are read again, and the other way round), and a window that closes while its
// requests are out. The test holds the answers of the send's check and of the products, and gives them one by one.
type Held = { path: string; connectionIds?: string[]; signal?: AbortSignal | null; answer: () => void }
const world = vi.hoisted(() => ({ holding: false, held: [] as unknown[], asked: 0 }))
const held = () => world.held as Held[]
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const { everyCardReady } = await import('../../../test/publication-readiness-answers')
  const product = (id: string) => ({
    id, title: `Ürün ${id}`, description: 'x', brandId: 'b', categoryId: 'c1', modelCode: 'M1', familyProductIds: [id], variants: [], mediaUrls: ['https://cdn.example/a.jpg'], attributes: []
  })
  const hold = (path: string, init?: RequestInit) => {
    world.asked += 1
    return !world.holding ? undefined : new Promise<void>((resolve, reject) => {
      const entry = { path, connectionIds: JSON.parse(String(init?.body)).connectionIds, signal: init?.signal, answer: () => { world.held.splice(world.held.indexOf(entry), 1); resolve() } }
      world.held.push(entry)
      init?.signal?.addEventListener('abort', () => reject(init.signal!.reason))
    })
  }
  const respond = async (path: string, init?: RequestInit) => {
    if (path === '/products/publication-readiness') { await hold(path, init); return everyCardReady(init) }
    if (path === '/products/views') { await hold(path, init); return { items: (JSON.parse(String(init!.body)) as { productIds: string[] }).productIds.map(product), siblings: [] } }
    if (path.startsWith('/mappings/categories/')) return { externalId: '10', snapshotId: 's', status: 'VERIFIED', version: 1 }
    if (path.startsWith('/reference-data/categories?')) return { snapshotId: 's', items: [{ externalId: '10', name: 'Bluz', isActive: true, isLeaf: true }] }
    if (path.startsWith('/reference-data') && path.includes('/attributes?')) return { snapshotId: 'a', items: [] }
    if (path.includes('/publication-status/')) return { actualStatus: 'UNKNOWN', lastJobStatus: null }
    return []
  }
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(async () => ({ items: [{ id: 'c1', name: 'Bluz' }], nextCursor: null, hasMore: false })) }
})

import { cleanup, render, until } from '../../../test/render'
import { useBulkPublicationReadiness, type BulkReadiness } from './use-bulk-readiness'

beforeEach(() => { world.holding = false; world.held = []; world.asked = 0 })
afterEach(() => cleanup())

const connections = ['PAZARAMA', 'N11'].map(code => ({ id: code, platformCode: code, displayName: code }))
let latest: BulkReadiness
let draws = 0
function Probe({ ids }: { ids: string[] }) { latest = useBulkPublicationReadiness(ids, connections, null); draws += 1; return null }
const client = () => new QueryClient({ defaultOptions: { queries: { retry: false } } })
const page = (queries: QueryClient, ids: string[]) => <QueryClientProvider client={queries}><Probe ids={ids} /></QueryClientProvider>
const opened = async () => {
  const view = render(page(client(), ['1', '2']))
  await until(() => latest.done, 'the selection checked')
  world.holding = true
  return view
}
const locked = () => [...latest.rechecking].sort().join()
const answerAll = async (still: () => boolean) => { while (still()) { await act(async () => { held().slice().forEach(entry => entry.answer()); await new Promise(resolve => setTimeout(resolve, 2)) }) } }
const start = async (check: () => Promise<void>) => {
  const state = { ended: false }
  await act(async () => { void check().then(() => { state.ended = true }); await new Promise(resolve => setTimeout(resolve, 5)) })
  return state
}

describe('two checks of the bulk window at once', () => {
  it('keeps a store locked until the products are read too', async () => {
    await opened()
    const store = await start(() => latest.recheck([{ connectionId: 'PAZARAMA', categoryIds: ['c1'] }]))
    expect(locked()).toBe('PAZARAMA')
    const products = await start(() => latest.recheckProducts(['1']))
    expect(locked()).toBe('N11,PAZARAMA')
    await answerAll(() => !store.ended)
    expect([products.ended, locked()]).toEqual([false, 'N11,PAZARAMA'])
    await answerAll(() => !products.ended)
    expect(locked()).toBe('')
  })

  it('keeps a store locked until its own check is done, which follows the products', async () => {
    await opened()
    const products = await start(() => latest.recheckProducts(['1']))
    const store = await start(() => latest.recheck([{ connectionId: 'PAZARAMA', categoryIds: ['c1'] }]))
    // The products' check began before the mapping was saved: the store's own is asked after it, so it is the one that stands.
    expect(held().map(entry => entry.connectionIds?.join())).not.toContain('PAZARAMA')
    expect(locked()).toBe('N11,PAZARAMA')
    await answerAll(() => !products.ended)
    expect([store.ended, locked()]).toEqual([false, 'PAZARAMA'])
    await until(() => held().length > 0, 'the store check asked')
    expect(held().map(entry => entry.connectionIds?.join())).toEqual(['PAZARAMA'])
    await answerAll(() => !store.ended)
    expect(locked()).toBe('')
  })
})

describe('a bulk window that closes, or whose selection changes, while it reads', () => {
  it.each(['the opening check', 'a store check', 'a products check'])('aborts the requests of %s and draws nothing more', async which => {
    const view = which === 'the opening check' ? (world.holding = true, render(page(client(), ['1', '2']))) : await opened()
    if (which === 'a store check') await start(() => latest.recheck([{ connectionId: 'PAZARAMA', categoryIds: ['c1'] }]))
    if (which === 'a products check') await start(() => latest.recheckProducts(['1']))
    await until(() => held().length > 0, 'requests on their way')
    const out = held().slice()
    view.unmount()
    expect(out.map(entry => entry.signal?.aborted)).toEqual(out.map(() => true))
    const [asked, drawn] = [world.asked, draws]
    await act(async () => { out.forEach(entry => entry.answer()); await new Promise(resolve => setTimeout(resolve, 200)) })
    expect([world.asked, draws]).toEqual([asked, drawn])
  })

  it('forgets the locks of the old selection', async () => {
    const queries = client()
    const view = render(page(queries, ['1', '2']))
    await until(() => latest.done, 'the selection checked')
    world.holding = true
    const products = await start(() => latest.recheckProducts(['1']))
    const out = held().slice()
    world.holding = false
    view.rerender(page(queries, ['2']))
    expect(out.every(entry => entry.signal?.aborted)).toBe(true)
    await until(() => products.ended && latest.done, 'the new selection checked')
    expect(locked()).toBe('')
    expect([latest.byConnection.get('N11')!.entries.length, latest.byConnection.get('N11')!.unread.length]).toEqual([1, 0])
  })
})
