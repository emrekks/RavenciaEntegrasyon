import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'
import type { Me } from '../shared/api'

const sent = vi.hoisted(() => [] as Array<{ path: string; body: Record<string, unknown> }>)
vi.mock('../shared/api', async importOriginal => ({ ...(await importOriginal<typeof import('../shared/api')>()), api: vi.fn(async (path: string, init?: RequestInit) => {
  if (init?.body) sent.push({ path, body: JSON.parse(init.body as string) as Record<string, unknown> })
  return { id: 'u', tenantId: 't', state: sent.length < 2 ? 'MFA_CHALLENGE' : 'ACTIVE' }
}) }))

vi.mock('../shared/query-snapshot', async importOriginal => ({ ...(await importOriginal<typeof import('../shared/query-snapshot')>()), leaveForAnotherAccount: vi.fn() }))
vi.mock('../shared/support-leave', () => ({ endSupport: vi.fn(async () => true) }))

import { api, ApiRequestError } from '../shared/api'
import { byText, cleanup, click, flush, render, type } from '../test/render'
import { leaveForAnotherAccount } from '../shared/query-snapshot'
import { endSupport } from '../shared/support-leave'
import { SessionExpiredDialog } from './SessionExpiredDialog'
import { noWorkspaceMessage } from './no-workspace'

afterEach(cleanup)

const his = { id: 'u', tenantId: 't', email: 'kisi@example.com', state: 'ACTIVE' } as Me
const inFirm = { ...his, tenantId: 'firma', support: { tenantName: 'Örnek Butik', endsAt: '2026-12-30T13:00:00Z' } } as Me
const open = (elsewhere: boolean | string, onResumed = vi.fn()) => { render(<QueryClientProvider client={new QueryClient()}><SessionExpiredDialog me={his} elsewhere={elsewhere} onResumed={onResumed} /></QueryClientProvider>); return onResumed }

it('takes a recovery code when the phone is not at hand, so the open form is not lost (39-5)', async () => {
  const onResumed = vi.fn()
  render(<QueryClientProvider client={new QueryClient()}><SessionExpiredDialog me={{ id: 'u', tenantId: 't', email: 'kisi@example.com', state: 'ACTIVE' } as Me} onResumed={onResumed} /></QueryClientProvider>)
  const form = document.querySelector<HTMLFormElement>('#session-expired-form')!
  type(form.querySelector('[name="password"]')!, 'x')
  act(() => form.requestSubmit())
  await flush()
  click(byText(form, 'button', 'Kurtarma Kodu Gir'))
  type(form.querySelector('[name="code"]')!, 'ABCD-1234')
  act(() => form.requestSubmit())
  await flush()
  expect(sent[1]).toEqual({ path: '/mfa/challenge', body: { code: null, recoveryCode: 'ABCD-1234' } })
  expect(onResumed).toHaveBeenCalledOnce()
})

it('says that the workspace is closed, not that the connection failed', async () => {
  render(<QueryClientProvider client={new QueryClient()}><SessionExpiredDialog me={{ id: 'u', tenantId: 't', email: 'kisi@example.com', state: 'ACTIVE' } as Me} onResumed={vi.fn()} /></QueryClientProvider>)
  // The window's own look at who is signed in comes first.
  await flush()
  vi.mocked(api).mockRejectedValueOnce(new ApiRequestError('x', 403, 'TENANT_NOT_AVAILABLE'))
  const form = document.querySelector<HTMLFormElement>('#session-expired-form')!
  type(form.querySelector('[name="password"]')!, 'x')
  act(() => form.requestSubmit())
  await flush()
  expect(document.body.textContent).toContain(noWorkspaceMessage)
})

it('says that a firm is open in this browser, and goes on by itself once he is back in his own panel', async () => {
  vi.mocked(api).mockResolvedValue(inFirm)
  const onResumed = open(true)
  await flush()
  const window_ = document.querySelector('.rv-session-expired')!
  expect(window_.textContent).toContain('Örnek Butik Paneli Açık')
  expect(window_.textContent).toContain('Kendi panelin, firmanın panelinden dönünce burada devam eder.')
  expect(window_.querySelector('input')).toBeNull()
  click(byText(window_, 'button', 'Yenile'))
  expect(leaveForAnotherAccount).toHaveBeenCalledOnce()
  // The button is off for two seconds, for a browser that asks before it leaves; a look in that time changes nothing.
  cleanup()
  const resumed = open('Örnek Butik')
  await flush()
  act(() => { window.dispatchEvent(new Event('focus')) })
  await flush()
  expect(resumed).not.toHaveBeenCalled()
  vi.mocked(api).mockResolvedValue(his)
  act(() => { window.dispatchEvent(new Event('focus')) })
  await flush(6)
  expect(resumed).toHaveBeenCalledOnce()
  expect(onResumed).not.toHaveBeenCalled()
  // Who is signed in is asked as a poll: a waiting page keeps no session alive.
  expect(vi.mocked(api).mock.lastCall).toEqual(['/me', { headers: { 'X-Background-Poll': '1' } }])
})

it('ends a support session that ran out once, and goes on', async () => {
  vi.mocked(api).mockRejectedValue(new ApiRequestError('x', 401, 'SUPPORT_SESSION_ENDED'))
  vi.mocked(endSupport).mockImplementation(async () => { vi.mocked(api).mockResolvedValue(his); return true })
  const resumed = open(true)
  await flush(8)
  expect(endSupport).toHaveBeenCalledOnce()
  expect(resumed).toHaveBeenCalledOnce()
})
