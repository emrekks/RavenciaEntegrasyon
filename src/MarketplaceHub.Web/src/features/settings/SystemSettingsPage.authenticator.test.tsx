import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

const server = vi.hoisted(() => ({ failing: false, reads: [] as string[] }))
vi.mock('../../shared/api/client', async importOriginal => {
  const actual = await importOriginal<typeof import('../../shared/api/client')>()
  const hubApi = async (path: string, init?: RequestInit) => {
    if (path === '/auth/recovery-codes/regenerate' && init?.method === 'POST') return { recoveryCodes: ['ABCD-EFGH-JKMN', 'PQRS-TVWX-YZ01'] }
    server.reads.push(path)
    if (path === '/auth/security-status' && !server.failing) return { totpState: 'ENABLED', recoveryCodesRemaining: 7, mfaRequired: false }
    throw new actual.ApiRequestError('Sunucuya ulaşılamadı.', 503, 'UNAVAILABLE')
  }
  return { ...actual, hubApi, hubPoll: hubApi }
})

import { queryKeys } from '../../shared/api/query-keys'
import { byText, cleanup, click, render, type, waitFor } from '../../test/render'
import { SystemSettingsPage } from './SystemSettingsPage'

const statusReads = () => server.reads.filter(path => path === '/auth/security-status').length
let client: QueryClient
function open() {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/settings']}><SystemSettingsPage /></MemoryRouter></QueryClientProvider>).host
}

beforeEach(() => { Object.assign(server, { failing: false, reads: [] }) })
afterEach(() => { cleanup(); localStorage.clear() })

// The codes are shown once and the earlier ones no longer work: nothing the page reads meanwhile may take them off the screen.
it('keeps the new recovery codes on the screen while the account cannot be read, and reads it once they are saved', async () => {
  const host = open()
  click(await waitFor(() => byText(host, '.ss-auth button', 'Kurtarma Kodlarını Yenile')))
  type(await waitFor(() => document.querySelector<HTMLInputElement>('.ss-modal input[name="password"]')), 'gizli-parola')
  type(document.querySelector<HTMLInputElement>('.ss-modal input[name="factor"]')!, '123456')
  server.failing = true
  const before = statusReads()
  act(() => { document.querySelector<HTMLFormElement>('#ss-mfa-password')!.requestSubmit() })
  await waitFor(() => document.querySelector('.ss-codes'))
  expect(statusReads()).toBe(before)
  // Any other read of it: the window gets the focus again, another part of the page asks.
  await act(async () => { await client.refetchQueries({ queryKey: queryKeys.security() }); await new Promise(resolve => setTimeout(resolve, 20)) })
  expect(client.getQueryState(queryKeys.security())?.status).toBe('error')
  expect(document.querySelector('.ss-codes')?.textContent).toContain('PQRS-TVWX-YZ01')

  const asked = statusReads()
  click(byText(document.body, '.ss-modal button', 'Kodları Sakladım'))
  await waitFor(() => statusReads() > asked)
  expect(document.querySelector('.ss-codes')).toBeNull()
})

it('says so when the account was never read', async () => {
  server.failing = true
  const host = open()
  await waitFor(() => host.textContent?.includes('Güvenlik durumu alınamadı.'))
})
