import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, useLocation } from 'react-router'
import { afterEach, expect, it, vi } from 'vitest'
import type { Me } from '../../shared/api'
import { byText, cleanup, render, settleWhileBusy, typeLetters, until } from '../../test/render'

vi.mock('../../shared/api', () => {
  const hubApi = vi.fn(async (path: string) => {
    if (path.startsWith('/jobs/page?')) return { items: [], nextCursor: null, hasMore: false }
    if (path === '/operational-issues/counts') return { open: 0, seen: 0, history: 0, connections: [] }
    return []
  })
  return { hubApi, hubPoll: hubApi, backgroundPollHeaders: {}, loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})

import { JobsPage } from './pages'

const me = { id: 'user-1', email: 'ops@example.test', displayName: 'Operasyon', role: 'OWNER', state: 'ACTIVE', tenantId: 'tenant-1' } as unknown as Me
let address = ''
function LocationProbe() { address = useLocation().search; return null }

async function open(url: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, refetchInterval: false } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[url]}><JobsPage me={me} /><LocationProbe /></MemoryRouter></QueryClientProvider>)
  await settleWhileBusy(client, 2, 10)
  return { host, field: host.querySelector<HTMLInputElement>('input[aria-label="Correlation ID ile işlem ara"]')! }
}
afterEach(cleanup)

// The address changes a moment after a key press (the router updates it in a transition); the next key must land on what was
// typed, not on the older text still in the address ("saç örgü" came out as "gü").
it('loses no letter however fast the search is typed, and the address ends with the whole text', async () => {
  const { field } = await open('/jobs?sayfa=2')
  await act(async () => typeLetters(field, 'saç örgü'))
  expect(field.value).toBe('saç örgü')
  await until(() => new URLSearchParams(address).get('ara') === 'saç örgü', 'the search in the address')
  expect(new URLSearchParams(address).has('sayfa')).toBe(false)
  expect(field.value).toBe('saç örgü')
})

it('Enter writes the search at once; Temizle right after typing leaves no search behind', async () => {
  const { host, field } = await open('/jobs?aralik=7g')
  await act(async () => typeLetters(field, 'corr'))
  await act(async () => { field.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })) })
  expect(new URLSearchParams(address).get('ara')).toBe('corr')
  await act(async () => typeLetters(field, '-1'))
  await act(async () => { byText<HTMLButtonElement>(host, 'button', 'Temizle').click() })
  await act(async () => { await new Promise(resolve => setTimeout(resolve, 320)) })
  expect(field.value).toBe('')
  expect(address).toBe('')
})
