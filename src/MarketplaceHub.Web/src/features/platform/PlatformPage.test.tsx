import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

const server = vi.hoisted(() => ({ refusal: null as string | null, openingEnabled: true, sent: [] as { path: string; body: unknown }[], answer: null as unknown }))
vi.mock('../../shared/api/client', async importOriginal => {
  const actual = await importOriginal<typeof import('../../shared/api/client')>()
  const row = { id: 't1', code: 'ada-moda', displayName: 'Ada Moda', state: 'ACTIVE', own: false, ownerName: 'Ece Kara', ownerEmail: 'ece@example.invalid', stores: 2, failingStores: 1, lastLoginAt: null, lastOrderReadAt: null, waitingJobs: 5, createdAt: '2026-10-01T10:00:00Z', closedAt: null }
  const items = [{ ...row, id: 't0', code: 'biz', displayName: 'Biz', own: true, failingStores: 0 }, row]
  const hubApi = async (path: string, init?: RequestInit) => {
    if (init?.method === 'POST') { server.sent.push({ path, body: JSON.parse(String(init.body)) }); if (server.answer instanceof Error) throw server.answer; return server.answer }
    if (server.refusal) throw new actual.ApiRequestError('Olmaz.', 403, server.refusal)
    if (path === '/platform/tenants') return { total: 2, open: 2, closed: 0, failing: 1, openingEnabled: server.openingEnabled, items }
    return {
      tenant: items.find(item => path.endsWith(item.id)), owners: [{ userId: 'u1', displayName: 'Ece Kara', email: 'ece@example.invalid', lockedOut: false, passwordChangePending: false, mfaEnabled: true, lastLoginAt: null }], invitedOwners: [],
      stores: [{ platformCode: 'N11', displayName: 'Ada n11', status: 'ACTIVE', errorCode: 'N11_CREDENTIALS_REJECTED', lastOrderReadAt: null, orderReadStalled: true }],
      queue: [{ status: 'PENDING', count: 5 }], errors: [{ code: 'N11_CREDENTIALS_REJECTED', count: 3, lastAt: null }, { code: 'SOMETHING_ELSE', count: 1, lastAt: null }], history: []
    }
  }
  return { ...actual, hubApi, hubPoll: hubApi }
})

import { ApiRequestError } from '../../shared/api'
import { byText, cleanup, click, render, type, waitFor } from '../../test/render'
import { PlatformPage } from './PlatformPage'
import { isShortName, shortNameFrom } from './platform-tenants'

function open() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(<QueryClientProvider client={client}><MemoryRouter><main><PlatformPage /></main></MemoryRouter></QueryClientProvider>).host
}
const manage = async (host: HTMLElement, name: string) => click(await waitFor(() => host.querySelector(`[aria-label="${name} çalışma alanını yönet"]`)))
const button = (text: string) => [...document.querySelectorAll('button')].find(item => item.textContent === text)
const field = (label: string) => [...document.querySelectorAll('label')].find(item => item.querySelector('small')?.textContent?.startsWith(label))!.querySelector('input')!
const send = (form: string) => act(() => { document.querySelector<HTMLFormElement>(form)!.requestSubmit() })

beforeEach(() => { Object.assign(server, { refusal: null, openingEnabled: true, sent: [], answer: null }) })
afterEach(cleanup)

it('lists the workspaces and says why one is in trouble', async () => {
  const host = open()
  await manage(host, 'Ada Moda')
  const window = await waitFor(() => document.querySelector('.pt-parts'))
  expect(window.textContent).toContain('Sipariş okuması durdu, kimlik bilgileri reddedildi')
  // A code without a plain name is shown as it is.
  expect([...window.querySelectorAll('.pt-name')].map(item => item.textContent)).toEqual(expect.arrayContaining(['Kimlik bilgileri reddedildi', 'SOMETHING_ELSE']))
})

it('closes a workspace only with a reason, the password and a code, and asks for a fresh code after a refusal', async () => {
  const host = open()
  await manage(host, 'Ada Moda')
  click(await waitFor(() => button('Çalışma Alanını Kapat')))
  type(field('Neden'), 'Ödeme yok'); type(field('Parolanız'), 'gizli'); type(field('Doğrulama Kodu'), '123456')
  server.answer = new ApiRequestError('Kod kabul edilmedi.', 401, 'SECOND_FACTOR_FAILED')
  send('#pt-step')
  await waitFor(() => document.querySelector('[role="alert"]')?.textContent?.includes('Kod kabul edilmedi.'))
  expect(field('Doğrulama Kodu').value).toBe('')
  server.answer = null
  type(field('Doğrulama Kodu'), '654321')
  send('#pt-step')
  await waitFor(() => !document.querySelector('#pt-step'))
  expect(server.sent.map(item => item.path)).toEqual(['/platform/tenants/t1/close', '/platform/tenants/t1/close'])
  expect(server.sent[1].body).toMatchObject({ reason: 'Ödeme yok', password: 'gizli', code: '654321' })
})

it('offers neither closing nor a password reset for the workspace of the administrator', async () => {
  const host = open()
  await manage(host, 'Biz')
  await waitFor(() => document.querySelector('.pt-parts'))
  expect([button('Çalışma Alanını Kapat'), button('Parolasını Sıfırla')]).toEqual([undefined, undefined])
})

it('opens a workspace with a short name made from the company, and shows the owner password once', async () => {
  const host = open()
  click(await waitFor(() => byText(host, 'button', 'Yeni Kiracı')))
  type(field('Firma Adı'), 'Çınar Örme')
  expect(field('Kısa Ad').value).toBe('cinar-orme')
  type(field('Sahibinin Adı'), 'Ali Çınar'); type(field('Sahibinin E-postası'), 'ali@example.invalid'); type(field('Neden'), 'Anlaşma'); type(field('Parolanız'), 'gizli'); type(field('Doğrulama Kodu'), '123456')
  server.answer = { tenantId: 't9', temporaryPassword: 'Tek-Seferlik#1', invited: false }
  send('#pt-new')
  await waitFor(() => document.body.textContent?.includes('Tek-Seferlik#1'))
  expect(server.sent).toEqual([{ path: '/platform/tenants', body: expect.objectContaining({ displayName: 'Çınar Örme', shortName: 'cinar-orme', ownerEmail: 'ali@example.invalid' }) }])
})

it('keeps Yeni Kiracı off until the installation opens it, and asks for the authenticator when it is off', async () => {
  server.openingEnabled = false
  const off = open()
  expect(await waitFor(() => byText<HTMLButtonElement>(off, 'button', 'Yeni Kiracı'))).toHaveProperty('disabled', true)
  cleanup()
  server.refusal = 'MFA_ENROLLMENT_REQUIRED'
  const host = open()
  await waitFor(() => host.textContent?.includes('Admin Paneli iki adımlı doğrulama ister.'))
  expect(host.querySelector('a')?.getAttribute('href')).toBe('/settings?tab=auth')
})

it('makes short names the server takes', () => {
  expect(shortNameFrom('  İpek & Işık Tekstil A.Ş. ')).toBe('ipek-isik-tekstil-a-s')
  expect(isShortName(shortNameFrom(`${'a'.repeat(39)} b`))).toBe(true)
  expect(['ab', '-abc', 'a--b', 'Abc'].map(isShortName)).toEqual([false, false, false, false])
})
