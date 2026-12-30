import { act, useState } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'
import type { Me } from '../shared/api'

vi.mock('../shared/api', async importOriginal => ({ ...(await importOriginal<typeof import('../shared/api')>()), api: vi.fn() }))
vi.mock('../shared/query-snapshot', async importOriginal => ({ ...(await importOriginal<typeof import('../shared/query-snapshot')>()), leaveForAnotherAccount: vi.fn() }))
vi.mock('../shared/support-leave', () => ({ endSupport: vi.fn(async () => true) }))

import { api, ApiRequestError } from '../shared/api'
import { leaveForAnotherAccount } from '../shared/query-snapshot'
import { endSupport } from '../shared/support-leave'
import { byText, cleanup, click, flush, render } from '../test/render'
import { RrModal } from '../shared/ui/rr-modal'
import { SessionElsewhere } from './SessionElsewhere'

afterEach(cleanup)

const his = { id: 'u', tenantId: 't', email: 'kisi@example.com', state: 'ACTIVE' } as Me
const inFirm = { ...his, tenantId: 'firma', support: { tenantName: 'Örnek Butik', endsAt: '2026-12-30T13:00:00Z' } } as Me
function Held({ start, onResumed }: { start: boolean | string; onResumed: () => void }) {
  const [opened, setOpened] = useState(start)
  return <SessionElsewhere Window={RrModal} me={his} opened={opened} onOpened={setOpened} onResumed={onResumed} />
}
const open = (start: boolean | string, onResumed = vi.fn()) => { render(<QueryClientProvider client={new QueryClient()}><Held start={start} onResumed={onResumed} /></QueryClientProvider>); return onResumed }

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
