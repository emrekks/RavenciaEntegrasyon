import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const calls = vi.hoisted(() => [] as string[])
const state = vi.hoisted(() => ({ resolved: false }))

function entry(status: string) {
  return {
    id: 'q-1', connectionId: 'c-1', platformCode: 'PTTAVM', storeName: 'PTT Mağazam', externalOrderId: 'PTT-TEST0001', reasonCode: 'ORDER_PACKAGE_INVALID',
    reason: 'Pazaryeri kaydında zorunlu bir alan eksik ya da okunamıyor.', status, statusLabel: status === 'RESOLVED' ? 'Çözüldü' : 'Bekliyor', attemptCount: 2,
    firstSeenAt: '2026-12-02T08:00:00Z', lastSeenAt: '2026-12-02T09:00:00Z', lastAttemptAt: null, seenAt: null, resolvedAt: null, orderId: null
  }
}

vi.mock('../../../shared/api', () => {
  const hubApi = vi.fn(async (path: string, init?: { method?: string; body?: string }) => {
    calls.push(`${init?.method ?? 'GET'} ${path}${init?.body ? ` ${init.body}` : ''}`)
    if (path === '/order-quarantine/q-1/reread') { state.resolved = true; return { outcome: 'RESOLVED', message: 'PTT-TEST0001 numaralı sipariş okundu ve panele alındı.', entry: entry('RESOLVED') } }
    if (path === '/order-quarantine/seen') return { marked: 1 }
    if (path.startsWith('/order-quarantine')) return state.resolved ? { items: [], openCount: 0, unseenCount: 0 } : { items: [entry('WAITING')], openCount: 1, unseenCount: 1 }
    throw new Error(`Test API fixture does not handle ${path}`)
  })
  return { hubApi, hubPoll: hubApi }
})

import { UnreadableOrdersPage } from './UnreadableOrdersPage'

let container: HTMLDivElement
let root: Root

async function settle() {
  await act(async () => { await new Promise(resolve => setTimeout(resolve, 15)) })
}

beforeEach(async () => {
  calls.length = 0
  state.resolved = false
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><UnreadableOrdersPage /></MemoryRouter></QueryClientProvider>) })
  await settle()
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

const button = (text: string) => [...container.querySelectorAll('button')].find(item => item.textContent?.includes(text))

describe('UnreadableOrdersPage', () => {
  it('lists the refused order with its store, number, reason, state and tries, and no customer column', () => {
    const text = container.textContent ?? ''
    for (const part of ['Okunamayan Siparişler', 'PTT Mağazam', 'PTT-TEST0001', 'zorunlu bir alan eksik', 'Bekliyor', '2']) expect(text).toContain(part)
    expect([...container.querySelectorAll('th')].map(th => th.textContent)).not.toContain('Müşteri')
  })

  it('reads the order again by its number and shows the result', async () => {
    await act(async () => { button('Yeniden Oku')!.click() })
    await settle()
    expect(calls).toContain('POST /order-quarantine/q-1/reread')
    expect(container.textContent).toContain('okundu ve panele alındı')
    expect(container.textContent).toContain('Okunamayan Sipariş Yok')
  })

  it('marks a row as seen', async () => {
    await act(async () => { button('Görüldü')!.click() })
    await settle()
    expect(calls).toContain('POST /order-quarantine/seen {"ids":["q-1"]}')
  })
})
