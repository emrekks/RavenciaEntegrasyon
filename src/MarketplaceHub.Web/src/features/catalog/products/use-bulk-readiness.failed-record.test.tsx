import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'

// A record whose check fails in a way nobody foresaw (here: data the checks cannot take). The window still ends its check and says the
// record could not be read; before 26 Dec 2026 it stayed at "1/2 ürün kontrol edildi" and Yayınla never opened.
const world = vi.hoisted(() => ({ broken: '', refusal: '' }))
vi.mock('../product-editor/publication-readiness', async importOriginal => {
  const original = await importOriginal<typeof import('../product-editor/publication-readiness')>()
  return {
    ...original,
    publicationReadinessDraftFromProduct: (product: { id: string }, ...rest: unknown[]) => {
      if (world.broken === product.id) throw new TypeError('draft')
      return (original.publicationReadinessDraftFromProduct as (...args: unknown[]) => unknown)(product, ...rest)
    },
    missingPublicationChecks: (...args: Parameters<typeof original.missingPublicationChecks>) => {
      if (world.refusal === args[1]) throw new TypeError('checks')
      return original.missingPublicationChecks(...args)
    }
  }
})
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const { everyCardReady } = await import('../../../test/publication-readiness-answers')
  const product = (id: string) => ({
    id, title: `Ürün ${id}`, description: 'x', brandId: 'b', categoryId: 'c1', modelCode: `M${id}`, familyProductIds: [id], variants: [], mediaUrls: ['https://cdn.example/a.jpg'], attributes: []
  })
  const respond = async (path: string, init?: RequestInit) => {
    if (path === '/products/publication-readiness') return everyCardReady(init)
    if (path === '/products/views') return { items: (JSON.parse(String(init!.body)) as { productIds: string[] }).productIds.map(product), siblings: [] }
    if (path.startsWith('/mappings/categories/')) return { externalId: '10', snapshotId: 's', status: 'VERIFIED', version: 1 }
    if (path.startsWith('/reference-data/categories?')) return { snapshotId: 's', items: [{ externalId: '10', name: 'Bluz', isActive: true, isLeaf: true }] }
    if (path.startsWith('/reference-data') && path.includes('/attributes?')) return { snapshotId: 'a', items: [] }
    if (path.includes('/publication-status/')) return { actualStatus: 'UNKNOWN', lastJobStatus: null }
    return []
  }
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(async () => ({ items: [{ id: 'c1', name: 'Bluz' }], nextCursor: null, hasMore: false })) }
})

import { act } from 'react'
import { cleanup, render, until } from '../../../test/render'
import { useBulkPublicationReadiness, type BulkReadiness } from './use-bulk-readiness'

afterEach(() => { cleanup(); world.broken = ''; world.refusal = ''; vi.restoreAllMocks() })

const connections = ['PAZARAMA', 'N11'].map(code => ({ id: code, platformCode: code, displayName: code }))
let latest: BulkReadiness
function Probe() { latest = useBulkPublicationReadiness(['1', '2'], connections, null); return null }
const open = async () => {
  render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><Probe /></QueryClientProvider>)
  await until(() => latest.done, 'the selection checked')
}
const unread = (connectionId: string) => latest.byConnection.get(connectionId)!.unread.map(entry => entry.productId)

describe('a record whose check fails unexpectedly', () => {
  it('is unread on every store, the check ends, and reading it again puts it right', async () => {
    world.broken = '2'
    await open()
    expect([unread('PAZARAMA'), unread('N11')]).toEqual([['2'], ['2']])
    world.broken = ''
    await act(() => latest.recheckProducts(['2']))
    expect([unread('PAZARAMA'), unread('N11'), [...latest.rechecking]]).toEqual([[], [], []])
  })

  it('is unread only on the store whose check failed, also in a recheck of that store', async () => {
    const logged = vi.spyOn(console, 'error').mockImplementation(() => undefined)
    world.refusal = 'N11'
    await open()
    expect([unread('PAZARAMA'), unread('N11')]).toEqual([[], ['1', '2']])
    await act(() => latest.recheck([{ connectionId: 'N11', categoryIds: ['c1'] }]))
    expect([unread('N11'), [...latest.rechecking]]).toEqual([['1', '2'], []])
    expect(logged).toHaveBeenCalled()
    world.refusal = ''
    await act(() => latest.recheck([{ connectionId: 'N11', categoryIds: ['c1'] }]))
    expect(unread('N11')).toEqual([])
  })
})
