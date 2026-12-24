import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { testConnection } from '../../../test/connection'
import { testProduct, testVariant } from '../../../test/product'
import { platformUpdateChoiceRecord } from '../product-editor/platform-update-fields'
import type { Product } from '../shared'

// Ürün Bilgilerini Güncelle over a whole filter (owner, 19 Dec 2026): the cards are checked in bulk, a card whose pictures go but
// lack a picture of its colour waits (the editor's rule), Gönder asks first with the count, and the jobs go in one bulk request.
const status = (platform: string, platformCode: string) => ({ platform, platformCode, status: 'ACTIVE', matchedVariantCount: 1, variantCount: 1 })
const card = (id: string, modelCode: string, stores: Array<[string, string]>): Product =>
  testProduct({
    id, title: `Ürün ${id}`, modelCode, brandId: 'b1', variants: [testVariant({ id: `${id}-v1`, productId: id, modelCode, optionSignature: 'Renk: Siyah | Beden: S' })],
    platformStatuses: stores.map(([name, code]) => status(name, code)) as Product['platformStatuses'] })
const cards = [
  card('a', 'M-A', [['Ravencia Trendyol', 'TRENDYOL'], ['Ravencia HB', 'HEPSIBURADA']]),
  card('b', 'M-B', [['Ravencia Trendyol', 'TRENDYOL']]),
  card('c', 'M-C', [['Ravencia Trendyol', 'TRENDYOL']])
]
// What GET /products/{id} answers: a's variant has no picture at all, b's card holds one in its gallery.
const reads: Record<string, Product> = {
  a: { ...cards[0], mediaUrls: [] },
  b: { ...cards[1], mediaUrls: ['https://cdn.example/b-1.jpg'] }
}
const sent = vi.hoisted(() => [] as unknown[])
const hubApi = vi.hoisted(() => vi.fn())
const previewBodies: { bulk?: boolean }[] = []
vi.mock('../../../shared/api', async importOriginal => ({ ...await importOriginal<typeof import('../../../shared/api')>(), hubApi, hubPoll: hubApi }))

import { BulkPlatformUpdateDialog } from './BulkPlatformUpdateDialog'

let container: HTMLElement
let root: Root
let client: QueryClient
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  sent.length = 0
  previewBodies.length = 0
  hubApi.mockReset()
  hubApi.mockImplementation(async (path: string, init?: RequestInit) => {
    if (path === '/settings/platform-update') return { version: 1, settings: platformUpdateChoiceRecord({ fields: ['TITLE', 'IMAGES'], openGroups: ['product', 'shipping', 'sales'] }, null) }
    if (path === '/products/update-readiness') return { items: [{ productId: 'a', status: 'ACTIVE', gaps: [] }, { productId: 'b', status: 'ACTIVE', gaps: [] }, { productId: 'c', status: 'ACTIVE', gaps: ['Desi'] }] }
    if (path.startsWith('/products/') && !init?.method) return reads[path.slice('/products/'.length)]
    if (path === '/products/bulk-update-jobs') { const items = JSON.parse(String(init?.body)).items as unknown[]; sent.push(...items); return { items: items.map((_, index) => ({ status: 202, jobId: `job-${index}` })) } }
    if (path === '/products/update-preview') { previewBodies.push(JSON.parse(String(init?.body))); return { connections: [], problems: [] } }
    throw new Error(`Test API fixture does not handle ${path}`)
  })
  container = document.createElement('main')
  document.body.append(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  root = createRoot(container)
})
afterEach(() => {
  act(() => root.unmount())
  container.remove()
  document.body.innerHTML = ''
})

async function until(test: () => boolean, timeoutMs = 3000) {
  const started = Date.now()
  while (!test()) {
    if (Date.now() - started > timeoutMs) throw new Error('Timed out waiting for the window.')
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 10)) })
  }
}
const stateOf = (title: string) => Array.from(document.querySelectorAll('.bulk-platform-update-products li')).find(item => item.textContent?.includes(title))?.querySelector('.publish-platform-status')?.textContent
const button = (label: string) => Array.from(document.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent === label)

describe('Ürün Bilgilerini Güncelle over a filter', () => {
  it('holds back a card without its pictures where they go, asks with the count, and sends the rest in one bulk request', async () => {
    const onDone = vi.fn()
    const connections = [testConnection({ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Ravencia Trendyol' }), testConnection({ id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Ravencia HB' })]
    await act(async () => {
      root.render(<QueryClientProvider client={client}><BulkPlatformUpdateDialog productIds={['a', 'b', 'c']} cardCount={3} scope="filter" connections={connections} products={cards} onClose={vi.fn()} onDone={onDone} /></QueryClientProvider>)
    })
    await until(() => stateOf('Ürün a') === 'Görseli eşlenmemiş: 1 varyant')
    // One read for the checks of the three cards, one read a model for the pictures: no read a card.
    expect(hubApi.mock.calls.filter(([path]) => path === '/products/update-readiness')).toHaveLength(1)
    expect(hubApi.mock.calls.filter(([path]) => /^\/products\/[abc]$/.test(String(path))).map(([path]) => path).sort()).toEqual(['/products/a', '/products/b'])
    expect(document.querySelector('#bulk-platform-update-products-title')?.textContent).toBe('Filtredeki Ürünler')
    expect(stateOf('Ürün b')).toBe('Hazır, 1 Mağazada Yayında')
    expect(stateOf('Ürün c')).toBe('Zorunlu eksik: Desi')
    expect(document.querySelector('.bulk-platform-update-products header small')?.textContent).toBe('1 model hazır, 1 görseli eşlenmemiş, 1 gönderilmez')

    // The summary is asked as the list's send (Hepsiburada's name and description do not go alone from here).
    await until(() => previewBodies.length > 0)
    expect(previewBodies.every(body => body.bulk === true)).toBe(true)

    await act(async () => { button('Gönder')!.click() })
    await until(() => Boolean(document.querySelector('.rv-confirm-dialog')))
    expect(Array.from(document.querySelectorAll('.rv-confirm-message p')).map(line => line.textContent)).toEqual([
      'Filtredeki 1 modelin seçili bilgileri 1 mağazaya gönderilecek.',
      '1 modelin görseli eşlenmemiş; görsel giden mağazalara gönderilmeyecek: M-A.',
      '1 model zorunlu eksik ya da taslak olduğu için gönderilmeyecek.'
    ])
    expect(sent).toEqual([])
    await act(async () => { button('1 Modeli Gönder')!.click() })
    await until(() => onDone.mock.calls.length > 0)
    expect(sent).toEqual([{ productId: 'b', connectionId: 'ty', kind: 'PRODUCT', fields: ['TITLE', 'IMAGES'] }])
    expect(hubApi.mock.calls.filter(([path]) => path === '/products/bulk-update-jobs')).toHaveLength(1)
    expect(onDone.mock.calls[0][0].lines).toContain('1 renk kartının görseli eşlenmemiş; görsel giden mağazalara gönderilmedi.')
  })
})

// Write-flow review (20 Dec 2026): Gönder of a selection (no question first) on a double click, and a bulk answer that queues
// some jobs and refuses others. The title is the field picked.
describe('Ürün Bilgilerini Güncelle over a selection', () => {
  const connections = [testConnection({ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Ravencia Trendyol' }), testConnection({ id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Ravencia HB' })]
  const bulkRequests = () => hubApi.mock.calls.filter(([path]) => path === '/products/bulk-update-jobs')
  async function openSelection(onDone: (notice: unknown) => void, refuse: (item: { productId: string; connectionId: string }) => boolean = () => false) {
    const fallback = hubApi.getMockImplementation()!
    hubApi.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === '/settings/platform-update') return { version: 1, settings: platformUpdateChoiceRecord({ fields: ['TITLE'], openGroups: ['product', 'shipping', 'sales'] }, null) }
      if (path === '/products/bulk-update-jobs') {
        const items = JSON.parse(String(init?.body)).items as Array<{ productId: string; connectionId: string }>
        sent.push(...items)
        return { items: items.map((item, index) => refuse(item) ? { status: 409, code: 'JOB_ALREADY_RUNNING', message: 'Bu ürün için güncelleme zaten sürüyor.' } : { status: 202, jobId: `job-${index}` }) }
      }
      return fallback(path, init)
    })
    await act(async () => {
      root.render(<QueryClientProvider client={client}><BulkPlatformUpdateDialog productIds={['a', 'b', 'c']} cardCount={3} connections={connections} products={cards} onClose={vi.fn()} onDone={onDone} /></QueryClientProvider>)
    })
    await until(() => stateOf('Ürün c') === 'Zorunlu eksik: Desi' && !button('Gönder')?.disabled)
  }

  // L44-8: a passing fault left the cards "okunamadı, gönderilmez" until the window was closed and opened again.
  it('reads again, with Yeniden Dene, only the cards that could not be read', async () => {
    await openSelection(vi.fn())
    act(() => root.unmount())
    root = createRoot(container)
    const working = hubApi.getMockImplementation()!
    const asked: string[][] = []
    let down = true
    hubApi.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === '/products/update-readiness') { asked.push(JSON.parse(String(init?.body)).productIds); if (down) throw new Error('Bağlantı koptu.') }
      return working(path, init)
    })
    await act(async () => {
      root.render(<QueryClientProvider client={client}><BulkPlatformUpdateDialog productIds={['a', 'b', 'c']} cardCount={3} connections={connections} products={cards} onClose={vi.fn()} onDone={vi.fn()} /></QueryClientProvider>)
    })
    await until(() => stateOf('Ürün a') === 'Ürün okunamadı, gönderilmez')
    down = false
    await act(async () => { button('Yeniden Dene')!.click() })
    await until(() => stateOf('Ürün a') === 'Görseli eşlenmemiş: 1 varyant')
    expect(asked).toEqual([['a', 'b', 'c'], ['a', 'b', 'c']])
    expect(button('Yeniden Dene')).toBeUndefined()
  })

  it('a double click on Gönder queues the jobs once', async () => {
    const onDone = vi.fn()
    await openSelection(onDone)
    const send = button('Gönder')!
    await act(async () => { send.click(); send.click() })
    await until(() => onDone.mock.calls.length > 0)
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    expect(bulkRequests()).toHaveLength(1)
    expect(sent).toHaveLength(2)
    expect(onDone.mock.calls.filter(([notice]) => String(notice.title).startsWith('Toplu Güncelleme'))).toHaveLength(1)
  })

  it('says how many jobs were queued and how many were refused, with each refusal named', async () => {
    const onDone = vi.fn()
    await openSelection(onDone, item => item.productId === 'b')
    await act(async () => { button('Gönder')!.click() })
    await until(() => onDone.mock.calls.length > 0)
    expect(sent.map(item => `${(item as { productId: string }).productId}-${(item as { connectionId: string }).connectionId}`).sort()).toEqual(['a-ty', 'b-ty'])
    const notice = onDone.mock.calls[0][0]
    expect([notice.title, notice.kind]).toEqual(['Toplu Güncelleme Kısmen Başladı', 'error'])
    // a waits on Hepsiburada (its pictures go there with every update), c is held back, b's job is refused: one job queued.
    expect(notice.lines).toEqual([
      '1 güncelleme işi kuyruğa alındı (1 model, 1 mağaza).',
      '1 renk kartı zorunlu eksik ya da taslak olduğu için gönderilmedi.',
      '1 renk kartının görseli eşlenmemiş; görsel giden mağazalara gönderilmedi.',
      '1 iş oluşturulamadı; nedenleri bildirimlerde.'
    ])
    expect(JSON.stringify(notice.details)).toContain('Bu ürün için güncelleme zaten sürüyor.')
    expect(JSON.stringify(notice.details)).toContain('Ürün b')
  })
})
