import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeAll, beforeEach, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render, type as typeInto, waitFor } from '../test/render'
import { fakePushShell, pushToken } from '../test/push-shell'

vi.mock('@microsoft/signalr', () => {
  class HubConnectionBuilder {
    withUrl() { return this }
    withAutomaticReconnect() { return this }
    configureLogging() { return this }
    build() { return { state: 'Disconnected', start: async () => {}, stop: async () => {}, on() {}, onreconnecting() {}, onreconnected() {}, onclose() {} } }
  }
  return { HttpError: class extends Error {}, HubConnectionBuilder, LogLevel: { Warning: 3 } }
})

import { App } from './App'
import { acceptedMark, confirmMark, keepDeviceToken, pushTurnedOn } from '../shared/native-push-device'
import { setStorageScope } from '../shared/storage-scope'

// The page's chunk is loaded outside any test's clock (as in App.test.tsx).
beforeAll(async () => { await Promise.all([import('../features/settings/SystemSettingsPage'), import('../shared/native-push')]) }, 60_000)

let state = 'ACTIVE'
let calls: string[] = []
beforeEach(() => {
  state = 'ACTIVE'
  calls = []
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const path = url.replace('/api/v1', '')
    if (init?.method && init.method !== 'GET') calls.push(`${init.method} ${path}`)
    if (path === '/auth/change-password') state = 'MFA_CHALLENGE'
    if (path === '/auth/mfa/challenge') state = 'ACTIVE'
    const answers: Record<string, unknown> = {
      '/auth/csrf': { token: 'csrf' },
      // Until the second factor is given the server names no workspace and no role.
      '/auth/me': { id: 'u1', email: 'ayse@example.invalid', displayName: 'Ayşe', role: state === 'ACTIVE' ? 'READONLY' : null, state, tenantId: state === 'ACTIVE' ? 't1' : null },
      '/auth/change-password': { state }, '/auth/mfa/challenge': { state },
      '/auth/security-status': { totpState: 'ENABLED', recoveryCodesRemaining: 8, mfaRequired: false }, '/auth/sessions': []
    }
    return new Response(JSON.stringify(answers[path] ?? { metrics: {}, items: [], totalCount: 0, dueSoonCount: 0, count: 0 }), { status: 200, headers: { 'Content-Type': 'application/json' } })
  }))
})
afterEach(() => { cleanup(); localStorage.clear(); sessionStorage.clear(); vi.unstubAllGlobals() })

it('a change that needs the second factor again shows its screen, and the phone is registered once the workspace is back', async () => {
  fakePushShell({ permission: 'granted' })
  setStorageScope('t1', 'u1')
  keepDeviceToken(pushToken)
  confirmMark(acceptedMark(pushToken))
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/settings?tab=password']}><App /></MemoryRouter></QueryClientProvider>)
  click(await waitFor(() => byText(host, 'button', 'Parolayı Değiştir')))
  const registrations = () => calls.filter(call => call === 'PUT /notifications/push/device').length
  await waitFor(() => registrations() > 0 && pushTurnedOn())
  calls = []
  const field = (name: string) => document.querySelector<HTMLInputElement>(`#ss-password-form input[name="${name}"]`)!
  typeInto(field('current'), 'Eski-Ornek-Deger-1!')
  typeInto(field('next'), 'Yeni-Ornek-Deger-2!')
  typeInto(field('confirm'), 'Yeni-Ornek-Deger-2!')
  act(() => { document.querySelector<HTMLFormElement>('#ss-password-form')!.requestSubmit() })
  const code = await waitFor(() => host.querySelector<HTMLInputElement>('#mfa-code'))
  expect(document.querySelector('[role="dialog"]')).toBeNull()
  expect(registrations()).toBe(0)
  setStorageScope('t1', 'u1')
  expect(pushTurnedOn()).toBe(false)
  code.value = '123456'
  act(() => { host.querySelector('form')!.requestSubmit() })
  await waitFor(() => host.querySelector('.ss-page'))
  await waitFor(() => registrations() > 0 && pushTurnedOn())
})
