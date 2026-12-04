// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { MarketplaceComparison } from './MarketplaceComparison'

const hubPoll = vi.fn()
vi.mock('../../shared/api', () => ({ hubPoll: (...args: unknown[]) => hubPoll(...args), hubApi: vi.fn() }))

;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
let container: HTMLDivElement
let root: Root
beforeEach(() => { hubPoll.mockReset(); container = document.createElement('div'); document.body.appendChild(container) })
afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = '' })

async function until(ready: () => unknown, what: string) {
  const deadline = Date.now() + 15000
  while (!ready()) {
    if (Date.now() > deadline) throw new Error(`Timed out waiting for ${what}`)
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 5)) })
  }
}

// Scan D-8: a list that could not be read is an error with a retry, never "Henüz Karşılaştırma Yok".
describe('İşlem Takibi › Pazaryeri Karşılaştırması list', () => {
  it('says the runs could not be read instead of showing an empty list', async () => {
    hubPoll.mockRejectedValue(new Error('Sunucuya ulaşılamadı.'))
    root = createRoot(container)
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><MarketplaceComparison /></MemoryRouter></QueryClientProvider>) })
    await until(() => container.textContent?.includes('Sunucuya ulaşılamadı.'), 'the read error')
    expect(container.textContent).not.toContain('Henüz Karşılaştırma Yok')
    expect(container.textContent).toContain('Sunucuya ulaşılamadı.')
  })
})
