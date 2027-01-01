import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, expect, it, vi } from 'vitest'
import { ApiRequestError } from '../../../shared/api'
import { setSupportView } from '../../../shared/support-view'
import { cleanup, render, settleWhileBusy } from '../../../test/render'

const sent = vi.hoisted(() => [] as string[])
// No brand list was read for the store yet: the page asks for it by itself.
vi.mock('../../../shared/api', async importOriginal => ({
  ...(await importOriginal<typeof import('../../../shared/api')>()),
  hubApi: vi.fn(async (path: string, init?: RequestInit) => {
    if (init?.method) { sent.push(`${init.method} ${path}`); return {} }
    if (path.startsWith('/mappings/brands?')) return []
    throw new ApiRequestError('Liste yok', 409, 'REFERENCE_SNAPSHOT_UNAVAILABLE')
  }),
  loadAllPages: vi.fn(async (path: string) => path.startsWith('/connections') ? { items: [{ id: store.id, platformCode: 'TRENDYOL', status: 'ACTIVE', displayName: 'Trendyol' }] } : { items: [] })
}))
const store = vi.hoisted(() => ({ id: '' }))

import { BrandMappingPage } from './mapping-pages/BrandMappingPage'

afterEach(() => { cleanup(); setSupportView(null); sent.length = 0 })

it.each([['a firm\'s own user', 'own', false], ['a platform owner looking at the firm\'s panel', 'support', true]])('reads a missing brand list by itself for %s: %s', async (_name, id, support) => {
  store.id = id
  if (support) setSupportView({ tenantName: 'Örnek Firma' } as Parameters<typeof setSupportView>[0])
  const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  render(<QueryClientProvider client={client}><MemoryRouter><BrandMappingPage /></MemoryRouter></QueryClientProvider>)
  await settleWhileBusy(client, 10, 10)
  // Support view is read only: the request would only answer with an error window.
  expect(sent.length > 0).toBe(!support)
})
