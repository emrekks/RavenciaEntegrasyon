import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// Live RYP004 (17 Dec 2026): the bulk publish window said "108 varyantın 72'sinde görsel yok" while the product page showed no picture
// gap. Each of its six colour cards keeps its two pictures in its gallery and on one size; the other sizes have none of their own and
// go out with the gallery (PublicationVariantMedia). The editor's publish card and the bulk check now ask variant-pictures.ts the same
// question, so they list the same picture gap, or none.
const connection = { id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağaza', externalStoreId: '930112', status: 'ACTIVE', externalWritesEnabled: true }

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const { cardView } = await import('../../../test/publish-gaps-family')
  const respond = async (path: string, init?: RequestInit) => {
    if (path === '/products/publication-readiness') return (await import('../../../test/publication-readiness-answers')).everyCardReady(init)
    const { pathname } = new URL(path, 'http://x')
    if (/^\/products\/[\w-]+$/.test(pathname)) return cardView(pathname.split('/').pop()!)
    if (pathname.endsWith('/attribute-requirements')) return []
    if (pathname.includes('/publication-status/')) return { actualStatus: 'UNKNOWN', lastJobStatus: null, profileId: null }
    if (pathname.startsWith('/mappings/categories/')) return null
    if (pathname.includes('/capabilities')) return []
    return null
  }
  const pages = async (path: string) => ({
    items: path.startsWith('/connections') ? [connection]
      : path.startsWith('/catalog/categories') ? [{ id: 'bluz', name: 'Bluz', isLeaf: true, isActive: true, path: 'Bluz' }]
        : path.startsWith('/catalog/brands') ? [{ id: 'ravencia', name: 'Ravencia', isActive: true }]
          : [],
    nextCursor: null,
    hasMore: false
  })
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(pages) }
})

import { NewProductPage } from './ProductEditorPages'
import { checkProductReadiness } from '../products/bulk-publish-readiness'
import { resetFamily } from '../../../test/publish-gaps-family'
import { settleWhileBusy } from '../../../test/render'
import { readyRun } from '../../../test/publication-readiness-answers'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let busyClient: QueryClient | null = null
let container: HTMLDivElement
let root: Root

beforeEach(() => { container = document.createElement('div'); document.body.append(container); root = createRoot(container) })
afterEach(() => { act(() => root.unmount()); container.remove() })

// The picture gaps of the Haki card: on its product page (publish step), and in the bulk publish check with what it gives
// "Eksikleri Gider" (the model's variants and those without a picture).
async function pictureGaps() {
  const editorClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  busyClient = editorClient
  await act(async () => { root.render(<QueryClientProvider client={editorClient}><MemoryRouter><main><NewProductPage editProductId="ryp004-haki" publishOnly /></main></MemoryRouter></QueryClientProvider>) })
  await settleWhileBusy(busyClient, 8, 10)
  const editor = [...document.querySelectorAll('.publish-issue-required .publish-issue-chip')].map(item => item.getAttribute('aria-label')?.replace(/\s+/g, ' ').trim() ?? '')
  const bulkClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  busyClient = bulkClient
  const entry = (await checkProductReadiness(bulkClient, 'ryp004-haki', null, [connection], readyRun(['ty']))).get('ty')!
  const bulk = entry.issues.map(issue => `${issue.attribute}. ${issue.detail}`.replace(/\s+/g, ' ').trim())
  expect(editor.length).toBeGreaterThan(0)
  expect(bulk).toEqual(editor)
  return { pictures: bulk.filter(issue => issue.startsWith('Varyant Görselleri')), counts: [entry.variantCount, entry.variantsWithoutMedia], gaps: entry.productGaps?.map(gap => gap.field) ?? [] }
}

describe('variant pictures: product page and bulk publish window', () => {
  it('see no gap where every colour card has pictures, assigned to one size only (live RYP004)', async () => {
    resetFamily({ ryp004: true })
    const { pictures, counts, gaps } = await pictureGaps()
    expect(pictures).toEqual([])
    expect(counts).toEqual([18, 0])
    expect(gaps).not.toContain('variantImages')
  })

  it('both name the same variants when a colour card holds no picture', async () => {
    resetFamily({ taba: true })
    const { pictures, counts, gaps } = await pictureGaps()
    expect(pictures).toEqual(['Varyant Görselleri. 21 varyanttan 3 tanesinin görseli eşlenmemiş. Görsel yükleyin veya Seçeneklere Görsel Ata ile eşleyin.'])
    expect(counts).toEqual([21, 3])
    expect(gaps).toContain('variantImages')
  })
})
