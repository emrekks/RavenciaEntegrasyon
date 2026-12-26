import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'

// Hepsiburada ilan sayfa boyutu denemesi (22 Dec 2026): the owner's and administrators' button posts once, the window names
// each page size's answer, and "10'luk Sayfaya Dön" puts the size back. Made-up store and numbers.
const state = vi.hoisted(() => ({ calls: [] as { path: string; method?: string }[] }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const attempt = { size: 100, outcome: 'ACCEPTED', requests: 1, httpStatus: 200, echoedLimit: 100, total: 1237, received: 100, elapsedMs: 420, note: null }
  const answer = async (path: string, init?: RequestInit) => {
    state.calls.push({ path, method: init?.method })
    return init?.method === 'DELETE' ? undefined : { verdict: 'PROVEN', summary: 'Hepsiburada büyük sayfayı kabul etti.', pageSizeBefore: 10, pageSize: 100, attempts: [attempt], startedAt: '2026-12-22T10:00:00Z' }
  }
  return { ...original, hubApi: vi.fn(answer) }
})

import { HepsiburadaListingProbeButton } from './hepsiburada-listing-probe'

describe('HepsiburadaListingProbeButton', () => {
  let container: HTMLDivElement
  let root: Root
  beforeEach(() => { state.calls = []; container = document.createElement('div'); document.body.appendChild(container) })
  afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = '' })

  async function render(role: string) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(queryKeys.me(), { role })
    root = createRoot(container)
    await act(async () => { root.render(<QueryClientProvider client={client}><HepsiburadaListingProbeButton connectionId="c1" /></QueryClientProvider>) })
  }

  it('posts the probe once, names each size and puts the size back on request', async () => {
    await render('OWNER')
    const button = container.querySelector('button')!
    expect(button.textContent).toBe('Sayfa Boyutunu Dene')
    await act(async () => { button.click() })
    expect(state.calls).toEqual([{ path: '/connections/c1/hepsiburada-listing-page-probe', method: 'POST' }])
    expect(document.body.textContent).toContain('Büyük sayfa kabul edildi')
    expect(document.body.textContent).toContain('100\'lük sayfa: Kabul edildi, aynı ilanlar geldi, HTTP 200, 1 istek, 100 ilan, yanıttaki sayfa boyutu 100, toplam 1.237, 420 ms')
    const undo = [...document.querySelectorAll('button')].find(item => item.textContent === '10\'luk Sayfaya Dön')!
    await act(async () => { undo.click() })
    expect(state.calls[1]).toEqual({ path: '/connections/c1/hepsiburada-listing-page-probe', method: 'DELETE' })
    expect(document.body.textContent).toContain('10\'luk sayfayla yapılır')
  })

  it('is not shown to other roles', async () => {
    await render('OPERATIONS')
    expect(container.querySelector('button')).toBeNull()
  })
})
