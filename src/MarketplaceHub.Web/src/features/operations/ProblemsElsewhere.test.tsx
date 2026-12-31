// @vitest-environment jsdom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render, waitFor } from '../../test/render'
import ProblemsElsewhere from './ProblemsElsewhere'

const server = vi.hoisted(() => ({ lines: [] as unknown[], read: 0 }))
vi.mock('../../shared/api', () => ({ hubPoll: async () => { server.read++; return server.lines } }))
afterEach(cleanup)
const show = () => render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><ProblemsElsewhere /></MemoryRouter></QueryClientProvider>)

// Refused prices and invoices are no records of Sorunlar: they stand above its list and lead to their own page.
it('names what waits on another screen and leads there, and is gone when nothing waits', async () => {
  server.lines = [{ kind: 'INVOICE_PROBLEM', connectionId: 'hb', platformCode: 'HEPSIBURADA', title: 'Hepsiburada: 2 Fatura Düzeltme Bekliyor', count: 2, since: '2026-12-02T10:12:00Z', href: '/invoices?tab=REVIEW&platforms=HEPSIBURADA' }]
  show()
  const box = await waitFor(() => document.querySelector('.pe-box'))
  expect(box.textContent).toBe('Başka Ekranda BekleyenlerHepsiburada: 2 Fatura Düzeltme Bekliyor02.12.2026 tarihinden beriAç')
  expect(box.querySelector('a')?.getAttribute('href')).toBe('/invoices?tab=REVIEW&platforms=HEPSIBURADA')
  cleanup(); Object.assign(server, { lines: [], read: 0 })
  show()
  await waitFor(() => server.read || null)
  expect(document.querySelector('.pe-box')).toBeNull()
})
