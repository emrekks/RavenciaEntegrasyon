import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import type { UserRole } from '../../settings/user-management'

// İadeler › Okunamayan İadeler (scan 4 Dec 2026, B8): the header link shows only while claims wait, with their count; the
// page lists them and marks them "Görüldü".
const apiState = vi.hoisted(() => ({ calls: [] as Array<{ path: string; method: string; body?: string }>, open: 0, unseen: 0 }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    apiState.calls.push({ path, method, body: typeof init?.body === 'string' ? init.body : undefined })
    if (path === '/return-quarantine/count') return { openCount: apiState.open, unseenCount: apiState.unseen } satisfies ApiAnswer<'getReturnQuarantineCount'>
    if (path === '/return-quarantine') return {
      items: [
        {
          id: 'row-1',
          connectionId: 'c-1',
          platformCode: 'TRENDYOL',
          storeName: 'Ravencia TY',
          externalClaimId: 'CLAIM-9',
          reasonCode: 'RETURN_CLAIM_CONTRACT_INVALID',
          reason: 'Pazaryeri iade kaydında bir alan beklenen biçimde değil.',
          status: 'WAITING',
          statusLabel: 'Bekliyor',
          attemptCount: 2,
          firstSeenAt: '2026-12-03T08:00:00Z',
          lastSeenAt: '2026-12-03T09:00:00Z',
          seenAt: null,
          resolvedAt: null,
          returnClaimId: null
        }
      ],
      openCount: 1, unseenCount: 1
    } satisfies ApiAnswer<'getReturnQuarantine'>
    if (path === '/return-quarantine/seen' && method === 'POST') return { marked: 1 } satisfies ApiAnswer<'postReturnQuarantineSeen'>
    throw new Error(`Test API fixture does not handle ${method} ${path}`)
  }
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond) }
})

import { UnreadableReturnsLink } from './UnreadableReturnsLink'
import { UnreadableReturnsPage } from './UnreadableReturnsPage'
import { settleWhileBusy } from '../../../test/render'

let busyClient: QueryClient | null = null

let container: HTMLDivElement
let root: Root

async function render(element: React.ReactNode, role: UserRole = 'OWNER') {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  busyClient = client
  client.setQueryData(queryKeys.me(), { role })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter>{element}</MemoryRouter></QueryClientProvider>) })
  await settleWhileBusy(busyClient, 1, 15)
}

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  apiState.calls = []
  container = document.createElement('div')
  document.body.appendChild(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

describe('Okunamayan İadeler', () => {
  it('shows the header link only while claims wait, with their count', async () => {
    apiState.open = 0
    await render(<UnreadableReturnsLink />)
    expect(container.textContent).toBe('')
    act(() => root.unmount())

    apiState.open = 3
    apiState.unseen = 1
    await render(<UnreadableReturnsLink />)
    expect(container.textContent).toContain('Okunamayan İadeler (3)')
    expect(container.querySelector('a')?.getAttribute('href')).toBe('/returns/unreadable')
  })

  it('does not ask for the count for a role that may not read it', async () => {
    apiState.open = 3
    await render(<UnreadableReturnsLink />, 'OPERATIONS')
    expect(container.textContent).toBe('')
    expect(apiState.calls).toHaveLength(0)
  })

  it('lists a waiting claim and marks it seen', async () => {
    await render(<UnreadableReturnsPage />)
    expect(container.textContent).toContain('CLAIM-9')
    expect(container.textContent).toContain('Bekliyor')
    const seen = [...container.querySelectorAll('button')].find(button => button.textContent === 'Görüldü')!
    await act(async () => { seen.click() })
    await settleWhileBusy(busyClient, 1, 15)
    const post = apiState.calls.find(call => call.path === '/return-quarantine/seen')
    expect(post?.body).toBe(JSON.stringify({ ids: ['row-1'] }))
  })
})
