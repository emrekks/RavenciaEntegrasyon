import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'

const server = vi.hoisted(() => ({ tariffs: ['big', 'small'], rows: [] as string[] }))
vi.mock('../../../shared/api', async importOriginal => {
  const row = (id: string) => ({ id, barcode: `B-${id}`, sellerSku: null, modelCode: null, productName: `Ürün ${id}`, size: 'S', basisPrice: 100, currentSalePrice: 100, currentRate: 20, currentTier: 1, currentBandRate: 20,
    bands: [{ tier: 1, min: null, max: null, rate: 20 }], nextLowerBand: null, matchesPanel: true, costPrice: null, choices: [], stock: 4 })
  const respond = async (path: string, init?: RequestInit) => {
    if (init?.method === 'DELETE') { server.tariffs = server.tariffs.filter(id => !path.includes(id)); return null }
    if (path.endsWith('/commission-tariffs')) return server.tariffs.map((id, index) => ({ id, platformCode: 'TRENDYOL', periodStart: `2026-1${index}-01T05:00:00Z`, periodEnd: `2026-1${index}-08T05:00:00Z`, periodText: id, fileName: `${id}.xlsx`, uploadedAt: '2026-10-01T00:00:00Z', rowCount: 1, matchedRowCount: 1, isCurrent: index === 0, periodLabel: null, groupId: id }))
    if (path.includes('/selection')) return { bulk: null, tier: null, minRate: null, minAmount: null, maxRate: null, maxAmount: null, choices: [] }
    if (path.includes('/facets')) return { categories: [], brands: [] }
    if (!path.includes('/rows')) throw new Error(`unexpected ${path}`)
    const after = new URLSearchParams(path.split('?')[1]).get('after') // the offset, "o50" in base64
    const page = after ? Number(atob(after).slice(1)) / 50 : 0
    const total = path.includes('/big/') ? 120 : 1
    server.rows.push(path)
    return (await import('./commission-tariff-rows.test-util')).compactRowPage({ items: page * 50 < total ? [row(`${path.includes('/big/') ? 'big' : 'small'}-${page}`)] : [], totalCount: total, page, pageSize: 50 })
  }
  return { ...await importOriginal<typeof import('../../../shared/api')>(), hubApi: vi.fn(respond) }
})

import { byText, cleanup, click, render, until } from '../../../test/render'
import { CommissionTariffsPanel } from './CommissionTariffsPanel'

afterEach(cleanup)

// G5: deleting a tariff from its later page left the page number, so the next tariff's shorter table opened empty.
it('opens the next tariff on its first page after the one shown is deleted from a later page', async () => {
  const { host } = render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><CommissionTariffsPanel connectionId="c1" platformName="Trendyol" /></QueryClientProvider>)
  await until(() => host.textContent!.includes('Ürün big-0'), 'the first tariff')
  click(byText(host, '.commission-pager button', 'Sonraki'))
  await until(() => host.textContent!.includes('Ürün big-1'), 'its second page')
  click(host.querySelector<HTMLButtonElement>('button[aria-label="big tarifesini sil"]')!)
  await until(() => document.body.textContent!.includes('Tarifeyi Sil'), 'the question')
  click(byText(document.body, 'button', 'Tarifeyi Sil'))
  await until(() => host.textContent!.includes('Ürün small-0'), 'the other tariff\'s first page')
  expect(server.rows.filter(path => path.includes('/small/') && path.includes('after='))).toEqual([])
})
