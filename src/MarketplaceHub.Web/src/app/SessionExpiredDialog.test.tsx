import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'
import type { Me } from '../shared/api'

const sent = vi.hoisted(() => [] as Array<{ path: string; body: Record<string, unknown> }>)
vi.mock('../shared/api', async importOriginal => ({ ...(await importOriginal<typeof import('../shared/api')>()), api: vi.fn(async (path: string, init?: RequestInit) => {
  if (init?.body) sent.push({ path, body: JSON.parse(init.body as string) as Record<string, unknown> })
  return { id: 'u', tenantId: 't', state: sent.length < 2 ? 'MFA_CHALLENGE' : 'ACTIVE' }
}) }))

import { api, ApiRequestError } from '../shared/api'
import { byText, cleanup, click, flush, render, type } from '../test/render'
import { RrModal } from '../shared/ui/rr-modal'
import { SessionExpiredDialog } from './SessionExpiredDialog'
import { noWorkspaceMessage } from './no-workspace'

afterEach(cleanup)

it('takes a recovery code when the phone is not at hand, so the open form is not lost (39-5)', async () => {
  const onResumed = vi.fn()
  render(<QueryClientProvider client={new QueryClient()}><SessionExpiredDialog Window={RrModal} me={{ id: 'u', tenantId: 't', email: 'kisi@example.com', state: 'ACTIVE' } as Me} onResumed={onResumed} /></QueryClientProvider>)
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
  vi.mocked(api).mockRejectedValueOnce(new ApiRequestError('x', 403, 'TENANT_NOT_AVAILABLE'))
  render(<QueryClientProvider client={new QueryClient()}><SessionExpiredDialog Window={RrModal} me={{ id: 'u', tenantId: 't', email: 'kisi@example.com', state: 'ACTIVE' } as Me} onResumed={vi.fn()} /></QueryClientProvider>)
  const form = document.querySelector<HTMLFormElement>('#session-expired-form')!
  type(form.querySelector('[name="password"]')!, 'x')
  act(() => form.requestSubmit())
  await flush()
  expect(document.body.textContent).toContain(noWorkspaceMessage)
})
