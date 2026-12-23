import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { busyExcept, cleanup, render, settleWhileBusy, type BusySource } from '../../../test/render'
import { queryKeys } from '../../../shared/api/query-keys'

// How one of the three reads the backup is written from behaves in a case.
type Read = 'mappings' | 'categories' | 'attributes'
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
    hubApi: vi.fn(async (path: string) => path.startsWith('/mappings/categories') ? answer('mappings', []) : null),
    loadAllPages: vi.fn(async (path: string) => {
      if (path.startsWith('/connections')) return { items: [{ id: 't1', platformCode: 'TRENDYOL', status: 'ACTIVE', displayName: 'Trendyol' }] }
      return answer(path.startsWith('/catalog/categories') ? 'categories' : 'attributes', { items: [] })
    })
  }
})

import { MappingPage } from './MappingPages'

let client: QueryClient
beforeEach(() => { client = new QueryClient({ defaultOptions: { queries: { retry: false } } }); state.fails = ''; state.waits = '' })
afterEach(cleanup)

const open = async (busy: BusySource = client) => {
  render(<QueryClientProvider client={client}><MemoryRouter><MappingPage /></MemoryRouter></QueryClientProvider>)
  await settleWhileBusy(busy, 6, 5)
}
const backupButton = () => [...document.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.trim() === 'Dışa Aktar')!

describe('the saved category mappings when their read fails', () => {
  it('are reported unread, not empty, and no backup is offered', async () => {
    state.fails = 'mappings'
    await open()
    const table = document.querySelector('.mapping-saved-table')!
    expect(table.textContent).toContain('Eşleştirmeler Okunamadı')
    expect(table.textContent).not.toContain('Henüz Eşleştirme Yok')
    expect(document.body.textContent).toContain('— eşleştirme')
    expect(backupButton().disabled).toBe(true)
    expect(backupButton().title).toBe('Kayıtlı eşleştirmeler okunamadığı için yedek alınamıyor')
  })
})

describe('the mapping backup', () => {
  it('is not offered when the panel categories or attributes could not be read', async () => {
    for (const [read, reason] of [['categories', 'Panel kategorileri okunamadığı için yedek alınamıyor'], ['attributes', 'Panel özellikleri okunamadığı için yedek alınamıyor']] as const) {
      state.fails = read
      await open()
      expect(backupButton().disabled, read).toBe(true)
      expect(backupButton().title).toBe(reason)
      cleanup()
      client.clear()
    }
  })

  it('waits for each read it is written from', async () => {
    const held = [['mappings', queryKeys.categoryMappings('t1')], ['categories', queryKeys.categories('mapping')], ['attributes', queryKeys.attributes('mapping-builder')]] as const
    for (const [read, queryKey] of held) {
      state.waits = read
      await open(busyExcept(client, { queries: [{ queryKey }] }))
      expect(backupButton().disabled, read).toBe(true)
      expect(backupButton().title).toBe('Yedeğe girecek kayıtlar yükleniyor')
      cleanup()
      client.clear()
    }
  })

  it('is offered once all of them have answered', async () => {
    await open()
    expect(backupButton().disabled).toBe(false)
    expect(backupButton().title).toBe('Dışa aktarılacak alanları seç')
  })
})
