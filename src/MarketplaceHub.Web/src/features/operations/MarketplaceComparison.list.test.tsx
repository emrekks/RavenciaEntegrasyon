// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { MarketplaceComparison } from './MarketplaceComparison'
import { until } from '../../test/render'

const hubPoll = vi.fn()
const hubApi = vi.fn()
vi.mock('../../shared/api', () => ({ hubPoll: (...args: unknown[]) => hubPoll(...args), hubApi: (...args: unknown[]) => hubApi(...args) }))
vi.mock('./MarketplaceComparisonResult', () => ({ default: ({ run }: { run: { id: string } }) => <p>Sonuç {run.id}</p> }))

;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
let container: HTMLDivElement
let root: Root
beforeEach(() => { hubPoll.mockReset(); container = document.createElement('div'); document.body.appendChild(container) })
afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = '' })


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

  // Owner, 25 Dec 2026 ("Son 7 Gün"): the history comes a page at a time, and a result that is not in the list opens by its id.
  it('pages the history of a marketplace and opens an older result', async () => {
    const run = (id: string, more: object = {}) => ({ id, connectionId: 'ty', connectionName: 'Trendyol', platformCode: 'TRENDYOL', scope: 'ALL', scopeModelCount: 0, fields: ['STOCK'], status: 'COMPLETED', statusLabel: 'Tamamlandı',
      listingsRead: 10, same: 9, different: 1, unmatched: 0, missing: 0, unreadable: 0, skipped: 0, passiveOffer: 0, secondListing: 0, notApproved: 0, createdAt: '2026-12-25T06:05:00Z', ...more })
    hubPoll.mockImplementation(async (path: string) => path === '/marketplace-comparisons' ? [run('new', { historyCount: 170 })] : run(path.split('/').pop()!))
    hubApi.mockImplementation(async (path: string) => { const page = Number(new URLSearchParams(path.split('?')[1]).get('page')); return { items: [run(`old-${page}`, { statusLabel: `Sayfa ${page}` })], page, pageSize: 25, totalCount: 170 } })
    root = createRoot(container)
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><MarketplaceComparison /></MemoryRouter></QueryClientProvider>) })
    await until(() => container.querySelector('.mpc-card-history') != null, 'the card')
    expect(container.querySelector('.mpc-card-history')?.textContent).toBe('Geçmiş (170)')
    await act(async () => container.querySelector<HTMLButtonElement>('.mpc-card-history')!.click())
    await until(() => document.querySelector('.mpc-history li') != null, 'the first page')
    expect(hubApi.mock.calls[0][0]).toBe('/marketplace-comparisons/history?connectionId=ty&page=1&pageSize=25')
    expect(document.body.textContent).toContain('son 7 gün')
    const next = [...document.querySelectorAll<HTMLButtonElement>('.mpc-history-modal button')].find(button => /Sonraki/.test(button.getAttribute('aria-label') ?? button.textContent ?? ''))
    await act(async () => next!.click())
    await until(() => document.querySelector('.mpc-history li')?.textContent?.includes('Sayfa 2') === true, 'the second page')
    await act(async () => document.querySelector<HTMLButtonElement>('.mpc-history li button')!.click())
    await until(() => container.textContent?.includes('Sonuç old-2') === true, 'the older result')
    await until(() => hubPoll.mock.calls.some(call => call[0] === '/marketplace-comparisons/old-2'), 'its own read')
  })
})
