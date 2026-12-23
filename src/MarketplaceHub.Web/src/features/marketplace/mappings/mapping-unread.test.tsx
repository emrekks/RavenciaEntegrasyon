import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, settleWhileBusy } from '../../../test/render'

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return {
    ...original,
    hubApi: vi.fn(async (path: string) => {
      if (path.startsWith('/mappings/categories')) throw new Error('okunamadı')
      return null
    }),
    loadAllPages: vi.fn(async (path: string) => ({ items: path.startsWith('/connections') ? [{ id: 't1', platformCode: 'TRENDYOL', status: 'ACTIVE', displayName: 'Trendyol' }] : [] }))
  }
})

import { MappingPage } from './MappingPages'

let client: QueryClient
beforeEach(() => { client = new QueryClient({ defaultOptions: { queries: { retry: false } } }) })
afterEach(cleanup)

describe('the saved category mappings when their read fails', () => {
  it('are reported unread, not empty, and no backup is offered', async () => {
    render(<QueryClientProvider client={client}><MemoryRouter><MappingPage /></MemoryRouter></QueryClientProvider>)
    await settleWhileBusy(client, 6, 5)
    const table = document.querySelector('.mapping-saved-table')!
    expect(table.textContent).toContain('Eşleştirmeler Okunamadı')
    expect(table.textContent).not.toContain('Henüz Eşleştirme Yok')
    expect(document.body.textContent).toContain('— eşleştirme')
    const backup = [...document.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.trim() === 'Dışa Aktar')!
    expect(backup.disabled).toBe(true)
    expect(backup.title).toBe('Kayıtlı eşleştirmeler okunamadığı için yedek alınamıyor')
  })
})
