import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// "Yalnız Eşleme Özeti" of the import window: it opens ticked, only PttAVM's request carries it, and the button says what starts.
const connection = (id: string, platformCode: string) => ({ id, platformCode, platformName: platformCode, displayName: platformCode, externalStoreId: id, environment: 'PRODUCTION', status: 'ACTIVE', operationalStatus: 'READY', capabilities: [] })
const connections = [connection('c-ptt', 'PTTAVM'), connection('c-n11', 'N11')]
const started: Record<string, URLSearchParams> = {}
let refuses = false
const shown = vi.hoisted(() => vi.fn())
vi.mock('../../../shared/components/toast-stack-context', () => ({ useToastStack: () => ({ show: shown }) }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string) => {
    const start = /^\/connections\/([^/]+)\/product-sync-jobs\?(.*)$/.exec(path)
    if (start && refuses) throw new Error('Bağlantı meşgul.')
    if (start) { started[start[1]] = new URLSearchParams(start[2]); return { jobId: `job-${start[1]}` } }
    if (path.startsWith('/products/summary')) return { totalCount: 0, activeCount: 0, outOfStockCount: 0, lowStockCount: 0, platforms: [] }
    if (path.startsWith('/connections')) return { items: connections, nextCursor: null, hasMore: false }
    if (path.startsWith('/jobs')) return []
    return { items: [], nextCursor: null, hasMore: false, totalCount: 0 }
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(answer) }
})

import { ProductsPage } from './ProductsPage'
import { settleWhileBusy } from '../../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient

beforeEach(async () => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  localStorage.clear()
  for (const id of Object.keys(started)) delete started[id]
  refuses = false
  shown.mockClear()
  container = document.createElement('div')
  document.body.append(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['me'], { id: 'u1', email: 'a@example.test', displayName: 'A', role: 'OWNER', state: 'ACTIVE', tenantId: 't1' })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/products']}><ProductsPage /></MemoryRouter></QueryClientProvider>) })
  await settleWhileBusy(client, 1, 5)
  act(() => button(document.body, /Ürün Çek/u).click())
  act(() => dialog().querySelector<HTMLInputElement>('input[value="MAPPING_ONLY"]')!.click())
})
afterEach(() => { act(() => root.unmount()); container.remove() })

const button = (scope: ParentNode, label: RegExp) => Array.from(scope.querySelectorAll<HTMLButtonElement>('button')).find(item => label.test(item.textContent ?? ''))!
const dialog = () => document.body.querySelector<HTMLElement>('[role="dialog"][aria-label="Platformdan Ürün Çekme"]')!
const pick = (code: string) => act(() => dialog().querySelector<HTMLInputElement>(`label[title^="${code},"] input`)!.click())
const box = () => Array.from(dialog().querySelectorAll('label')).find(item => item.textContent?.startsWith('Yalnız Eşleme Özeti'))
const startButton = () => dialog().querySelector<HTMLButtonElement>('button.rr-primary')!
async function start() {
  await act(async () => { startButton().click() })
  await settleWhileBusy(client, 1, 5)
}

describe('Ürün Eşleme with PttAVM among the picked marketplaces', () => {
  it('asks PttAVM alone for the summary and says both results', async () => {
    pick('N11')
    expect(box()).toBeUndefined()
    expect(startButton().textContent).toBe('Çekimi Başlat')
    pick('PTTAVM')
    expect(box()?.querySelector('input')?.checked).toBe(true)
    expect(box()?.textContent).toContain('PttAVM için yalnız özet çıkar; öteki pazaryerlerinde eşleme yapılır.')
    await start()
    expect([started['c-ptt'].get('mappingPreview'), started['c-n11'].get('mappingPreview')]).toEqual(['true', null])
    expect([started['c-ptt'].get('mappingOnly'), started['c-n11'].get('mappingOnly')]).toEqual(['true', 'true'])
  })

  it('names the summary when it cannot start', async () => {
    refuses = true
    pick('PTTAVM')
    await start()
    expect(JSON.stringify(shown.mock.calls)).toContain('Eşleme Özeti Başlatılamadı')
    expect(JSON.stringify(shown.mock.calls)).not.toContain('Ürün Çekimi')
  })

  it('opens ticked: the button takes the summary, and maps only once the box is cleared', async () => {
    pick('PTTAVM')
    expect(startButton().textContent).toBe('Özeti Al')
    expect(dialog().textContent).toContain('1 bağlantı seçili, Yalnız Eşleme Özeti')
    act(() => box()!.querySelector('input')!.click())
    expect(startButton().textContent).toBe('Eşlemeyi Başlat')
    pick('N11')
    await start()
    expect([started['c-ptt'].has('mappingPreview'), started['c-n11'].has('mappingPreview')]).toEqual([false, false])
  })
})
