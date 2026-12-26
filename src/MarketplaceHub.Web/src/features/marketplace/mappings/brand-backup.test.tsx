import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { busyExcept, cleanup, render, settleWhileBusy, type BusySource } from '../../../test/render'
import { queryKeys } from '../../../shared/api/query-keys'

// How one of the two reads the brand backup is written from behaves in a case.
type Read = 'mappings' | 'brands'
const state = vi.hoisted(() => ({ fails: '' as string, waits: '' as string }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async <T,>(read: Read, value: T) => {
    if (state.fails === read) throw new Error('okunamadı')
    if (state.waits === read) return new Promise<T>(() => undefined)
    return value
  }
  return {
    ...original,
    hubApi: vi.fn(async (path: string) => path.startsWith('/mappings/brands?') ? answer('mappings', []) : null),
    loadAllPages: vi.fn(async (path: string) => path.startsWith('/connections')
      ? { items: [{ id: 't1', platformCode: 'TRENDYOL', status: 'ACTIVE', displayName: 'Trendyol' }] }
      : answer('brands', { items: [] }))
  }
})

import { BrandMappingPage } from './mapping-pages/BrandMappingPage'

let client: QueryClient
beforeEach(() => { client = new QueryClient({ defaultOptions: { queries: { retry: false } } }); state.fails = ''; state.waits = '' })
afterEach(cleanup)

const open = async (busy: BusySource = client) => {
  render(<QueryClientProvider client={client}><MemoryRouter><BrandMappingPage /></MemoryRouter></QueryClientProvider>)
  await settleWhileBusy(busy, 6, 5)
}
const backupButton = () => [...document.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.trim() === 'Dışa Aktar')!

describe('the brand mapping backup', () => {
  it('is not offered when the saved mappings or the panel brands could not be read', async () => {
    for (const [read, reason] of [['mappings', 'Kayıtlı marka eşleştirmeleri okunamadığı için yedek alınamıyor'], ['brands', 'Panel markaları okunamadığı için yedek alınamıyor']] as const) {
      state.fails = read
      await open()
      expect(backupButton().disabled, read).toBe(true)
      expect(backupButton().title).toBe(reason)
      cleanup()
      client.clear()
    }
  })

  it('waits for each read it is written from', async () => {
    for (const [read, queryKey] of [['mappings', queryKeys.brandMappings('t1')], ['brands', queryKeys.brands('mapping')]] as const) {
      state.waits = read
      await open(busyExcept(client, { queries: [{ queryKey }] }))
      expect(backupButton().disabled, read).toBe(true)
      expect(backupButton().title).toBe('Yedeğe girecek kayıtlar yükleniyor')
      cleanup()
      client.clear()
    }
  })

  it('is offered once both have answered', async () => {
    await open()
    expect(backupButton().disabled).toBe(false)
  })
})
