import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, click, render, waitFor } from '../../test/render'
import { OperationLogs } from './OperationLogs'

const read = vi.hoisted(() => [] as string[])
vi.mock('../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../shared/api')>(),
  hubPoll: async (path: string) => { read.push(path); return path.includes('/counts') ? [] : { items: [], nextCursor: null, hasMore: false, totalCount: 0, supportedFilters: null } }
}))
afterEach(() => { cleanup(); read.length = 0 })

const button = (text: string) => [...document.querySelectorAll('button')].find(item => item.textContent === text)!
const says = (text: string) => waitFor(() => document.body.textContent?.includes(text) || null)

// The lines a problem of the owner's counts, opened from Admin Paneli or Sorunlar; Tümünü Göster leads to the whole log.
it('shows only the refusals that still stand when a problem line opened the log, and all of it on request', async () => {
  render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><MemoryRouter initialEntries={['/jobs?sekme=loglar&kayit=gonderimler&ret=PRICE_REJECTED&magaza=0192f0aa-1111-7000-8000-000000000001']}><OperationLogs platformOptions={['TRENDYOL']} onOpenJob={() => {}} /></MemoryRouter></QueryClientProvider>)
  await says('Geçerli Ret Kalmadı')
  expect(document.body.textContent).toContain('Yalnız hâlâ geçerli retler gösteriliyor')
  expect(read.length).toBeGreaterThan(1)
  expect(read.every(path => path.includes('standing=PRICE_REJECTED') && path.includes('connectionId=0192f0aa-1111-7000-8000-000000000001'))).toBe(true)
  read.length = 0
  click(button('Tümünü Göster'))
  await says('Henüz Gönderim Yok')
  expect(read.some(path => path.includes('standing') || path.includes('connectionId'))).toBe(false)
})
