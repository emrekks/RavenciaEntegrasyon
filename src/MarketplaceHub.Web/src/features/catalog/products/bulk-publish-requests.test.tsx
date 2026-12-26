import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'

// A big selection (live 22 Dec 2026: 65 models, 577 records on five stores: 102 requests to the send's check, five or six records each,
// 577 reads of a product and 83 s): what opening the bulk window asks the server for.
const { calls, stores } = vi.hoisted(() => ({ calls: [] as Array<{ path: string; body: { productIds: string[]; connectionIds?: string[] } }>, stores: ['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM'] }))
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const { everyCardReady } = await import('../../../test/publication-readiness-answers')
  // Nine colour cards a model.
  const product = (id: string) => ({
    id, title: `Ürün ${id}`, description: 'x', brandId: 'b', categoryId: 'c1', modelCode: `M${Math.floor(Number(id) / 9)}`, familyProductIds: [id], variants: [], mediaUrls: ['https://cdn.example/a.jpg'], attributes: []
  })
  const respond = async (path: string, init?: RequestInit) => {
    calls.push({ path, body: init?.body ? JSON.parse(String(init.body)) : {} })
    await new Promise(resolve => setTimeout(resolve, 2))
    if (path === '/products/publication-readiness') return everyCardReady(init)
    if (path === '/products/views') return { items: (JSON.parse(String(init!.body)) as { productIds: string[] }).productIds.map(product), siblings: [] }
    if (/^\/products\/\d+$/.test(path)) return product(path.split('/').pop()!)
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

afterEach(() => cleanup())

const connections = stores.map(code => ({ id: code, platformCode: code, displayName: code }))

describe('the bulk window opening on 577 records of five stores', () => {
  it('asks the send about each record once, in full requests, and reads the products many at a time', async () => {
    const ids = Array.from({ length: 577 }, (_, index) => String(index + 1))
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    let latest: BulkReadiness | undefined
    function Probe() { latest = useBulkPublicationReadiness(ids, connections, null); return null }
    render(<QueryClientProvider client={client}><Probe /></QueryClientProvider>)
    await until(() => latest?.done, 'the whole selection checked')

    for (const path of ['/products/publication-readiness', '/products/views']) {
      const requests = calls.filter(call => call.path === path)
      expect(requests, path).toHaveLength(24)
      expect(requests.slice(0, -1).every(request => request.body.productIds.length === 25), path).toBe(true)
      expect(requests.flatMap(request => request.body.productIds).sort(), path).toEqual([...ids].sort())
    }
    expect(calls.filter(call => /^\/products\/\d+$/.test(call.path))).toEqual([])
    expect(latest!.byConnection.get('PAZARAMA')!.entries).toHaveLength(577)
    expect(latest!.byConnection.get('PAZARAMA')!.unread).toEqual([])
  }, 20_000)

  it('reads the products again for a store list that changes while they are read', async () => {
    const ids = Array.from({ length: 120 }, (_, index) => String(index + 1))
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    let latest: BulkReadiness | undefined
    function Probe({ count }: { count: number }) { latest = useBulkPublicationReadiness(ids, connections.slice(0, count), null); return null }
    const page = (count: number) => <QueryClientProvider client={client}><Probe count={count} /></QueryClientProvider>
    const { rerender } = render(page(1))
    rerender(page(2))
    await until(() => latest?.done && latest.byConnection.size === 2, 'the second store list checked')
    expect(latest!.byConnection.get('HEPSIBURADA')!.unread).toEqual([])
  })
})
