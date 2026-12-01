import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, waitFor } from '../../test/render'

vi.mock('../../shared/api', async importOriginal => ({
  ...(await importOriginal<typeof import('../../shared/api')>()),
  hubPoll: vi.fn(async () => { throw new Error('Sunucuya ulaşılamadı.') })
}))

import { MarketplaceComparison } from './MarketplaceComparison'

afterEach(cleanup)

// Scan D-8 (1 Dec 2026): a list that could not be read showed "Henüz Karşılaştırma Yok", as if there were none.
describe('Pazaryeri Karşılaştırması list', () => {
  it('says the list could not be read instead of showing it empty', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    render(<QueryClientProvider client={client}><MarketplaceComparison /></QueryClientProvider>)
    await waitFor(() => document.body.textContent?.includes('Sunucuya ulaşılamadı.'))
    expect(document.body.textContent).not.toContain('Henüz Karşılaştırma Yok')
  })
})
