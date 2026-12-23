import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'

const calls = vi.hoisted(() => [] as string[])
const state = vi.hoisted(() => ({ queued: false }))

function entry(status: string) {
  return {
    id: 'q-1', connectionId: 'c-1', platformCode: 'PTTAVM', storeName: 'PTT Mağazam', externalOrderId: 'PTT-TEST0001', reasonCode: 'ORDER_PACKAGE_INVALID',
    reason: 'Pazaryeri kaydında zorunlu bir alan eksik ya da okunamıyor.', status, statusLabel: status === 'REREAD_REQUESTED' ? 'Yeniden Okunacak' : 'Bekliyor', attemptCount: 2,
    firstSeenAt: '2026-12-02T08:00:00Z', lastSeenAt: '2026-12-02T09:00:00Z', lastAttemptAt: null, seenAt: null, resolvedAt: null, orderId: null
  }
}

vi.mock('../../../shared/api', () => {
  const hubApi = vi.fn(async (path: string, init?: { method?: string; body?: string }) => {
    calls.push(`${init?.method ?? 'GET'} ${path}${init?.body ? ` ${init.body}` : ''}`)
    if (path === '/order-quarantine/q-1/reread') { state.queued = true; return { outcome: 'QUEUED', message: 'PTT-TEST0001 numaralı siparişin okuması kuyruğa alındı; sonucu bu listede görünecek.', entry: entry('REREAD_REQUESTED'), jobId: 'job-1' } }
    if (path === '/order-quarantine/seen') return { marked: 1 }
    if (path.startsWith('/order-quarantine')) return { items: [entry(state.queued ? 'REREAD_REQUESTED' : 'WAITING')], openCount: 1, unseenCount: 1 }
    throw new Error(`Test API fixture does not handle ${path}`)
  })
  return { hubApi, hubPoll: hubApi }
})

import { UnreadableOrdersPage } from './UnreadableOrdersPage'
import { settleWhileBusy } from '../../../test/render'

let busyClient: QueryClient | null = null

let container: HTMLDivElement
let root: Root

async function settle() {
  await settleWhileBusy(busyClient, 1, 15)
}

async function mount(role: string) {
  calls.length = 0
  state.queued = false
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  busyClient = client
  client.setQueryData(queryKeys.me(), { role })
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><UnreadableOrdersPage /></MemoryRouter></QueryClientProvider>) })
  await settle()
}

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

const button = (text: string) => [...container.querySelectorAll('button')].find(item => item.textContent?.trim() === text)

describe('UnreadableOrdersPage', () => {
  it('lists the refused order with its store, number, reason, state and tries, and no customer column', async () => {
    await mount('OWNER')
    const text = container.textContent ?? ''
    for (const part of ['Okunamayan Siparişler', 'PTT Mağazam', 'PTT-TEST0001', 'zorunlu bir alan eksik', 'Bekliyor']) expect(text).toContain(part)
    expect(container.querySelector('td[data-l="Deneme"]')?.textContent).toBe('2')
    expect([...container.querySelectorAll('th')].map(th => th.textContent)).not.toContain('Müşteri')
  })

  it('queues a read of the order and shows the row waiting for it', async () => {
    await mount('OWNER')
    await act(async () => { button('Yeniden Oku')!.click() })
    await settle()
    expect(calls).toContain('POST /order-quarantine/q-1/reread')
    expect(container.textContent).toContain('kuyruğa alındı')
    expect(container.textContent).toContain('Yeniden Okunacak')
    expect(button('Yeniden Oku')!.disabled).toBe(true)
  })

  it('marks a row as seen', async () => {
    await mount('ADMINISTRATOR')
    await act(async () => { button('Görüldü')!.click() })
    await settle()
    expect(calls).toContain('POST /order-quarantine/seen {"ids":["q-1"]}')
  })

  it('shows a role that may not act the list without the buttons', async () => {
    await mount('READONLY')
    expect(container.textContent).toContain('PTT-TEST0001')
    expect(button('Yeniden Oku')).toBeUndefined()
    expect(button('Görüldü')).toBeUndefined()
    expect(button('Tümünü Görüldü Say')).toBeUndefined()
  })
})
