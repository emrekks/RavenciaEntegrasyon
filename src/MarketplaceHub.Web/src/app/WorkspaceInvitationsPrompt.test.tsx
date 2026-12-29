import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { WorkspaceInvitationsPrompt } from './WorkspaceInvitationsPrompt'
import { setBrowserTimeZone } from '../test/browser-time-zone'
import { queryKeys } from '../shared/api/query-keys'
import { type } from '../test/render'

const sent = vi.hoisted(() => [] as Array<{ path: string; method: string | undefined; body?: unknown }>)
const failure = vi.hoisted(() => ({ reason: null as unknown }))
vi.mock('../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../shared/api')>(),
  hubApi: vi.fn(async (path: string, init?: RequestInit) => {
    sent.push({ path, method: init?.method, ...(init?.body ? { body: JSON.parse(String(init.body)) } : {}) })
    if (failure.reason !== null) throw failure.reason
    return path.endsWith('/accept') ? { tenantId: 't1', workspaceName: 'X Tekstil' } : undefined
  })
}))

const invitation = { id: 'i1', workspaceName: 'X Tekstil', invitedBy: 'Ayşe Yılmaz', role: 'READONLY', invitedAt: '2026-11-16T09:00:00Z', expiresAt: '2026-11-30T09:00:00Z' }

let container: HTMLDivElement
let root: Root
const closed: string[] = []
const render = (client = new QueryClient()) => act(() => root.render(<QueryClientProvider client={client}>
  <WorkspaceInvitationsPrompt invitations={[invitation]} onClose={() => closed.push('close')} onSignOut={() => closed.push('sign-out')} />
</QueryClientProvider>))
const button = (label: string) => Array.from(document.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent === label)!
const typeCode = (value: string) => type(document.querySelector<HTMLInputElement>('#davet-i1')!, value)

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  sent.length = 0
  closed.length = 0
  failure.reason = null
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(() => { act(() => root.unmount()); container.remove() })

// API-GUVENLIK-6: the invited account sees who invited it to which workspace with which role, and answers it.
describe('WorkspaceInvitationsPrompt', () => {
  it('lists the workspace, the inviter and the role, and accepts with Kabul Et and the code', async () => {
    render()
    const text = document.body.textContent ?? ''
    expect(text).toContain('X Tekstil')
    expect(text).toContain('Ayşe Yılmaz')
    expect(text).toContain('Salt Okunur')

    await act(async () => { button('Kabul Et').click() })
    expect(document.querySelector('[role="alert"]')?.textContent).toContain('Davet kodunu yazın')
    expect(sent).toEqual([])
    typeCode(' ABCD-EFGH ')
    await act(async () => { button('Kabul Et').click() })

    expect(sent).toEqual([{ path: '/auth/invitations/i1/accept', method: 'POST', body: { code: 'ABCD-EFGH' } }])
    expect(document.body.textContent).toContain('X Tekstil çalışma alanına katıldınız')
    act(() => button('Oturumu Kapat ve Geç').click())
    expect(closed).toEqual(['sign-out'])
  })

  // COD-010: the expiry day is Istanbul's, not the browser's (30 Nov 21:30Z is already 1 Dec in Istanbul).
  it('names the expiry day in Istanbul time under a browser clock outside Istanbul', () => {
    const restore = setBrowserTimeZone('America/Los_Angeles')
    try {
      act(() => root.render(<QueryClientProvider client={new QueryClient()}>
        <WorkspaceInvitationsPrompt invitations={[{ ...invitation, expiresAt: '2026-11-30T21:30:00Z' }]} onClose={() => undefined} onSignOut={() => undefined} />
      </QueryClientProvider>))
      expect(document.body.textContent).toContain('1 Aralık 2026')
      expect(document.body.textContent).not.toContain('30 Kasım 2026')
    } finally { restore() }
  })

  it('declines with Reddet', async () => {
    render()
    await act(async () => { button('Reddet').click() })
    expect(sent).toEqual([{ path: '/auth/invitations/i1/decline', method: 'POST' }])
  })

  it.each(['Kabul Et', 'Reddet'])('shows why %s failed, reads the list again and lets it be answered again', async label => {
    const client = new QueryClient()
    const invalidate = vi.spyOn(client, 'invalidateQueries')
    failure.reason = new Error('Davetin süresi dolmuş.')
    render(client)
    typeCode('ABCD-EFGH')

    await act(async () => { button(label).click() })

    expect(document.querySelector('[role="alert"]')?.textContent).toBe('Davetin süresi dolmuş.')
    expect(document.body.textContent).not.toContain('çalışma alanına katıldınız')
    expect(invalidate.mock.calls.map(([filters]) => filters?.queryKey)).toEqual([queryKeys.myInvitations()])
    expect(closed).toEqual([])
    expect([button('Kabul Et').disabled, button('Reddet').disabled, button('Sonra Karar Ver').disabled]).toEqual([false, false, false])

    failure.reason = null
    await act(async () => { button(label).click() })
    expect(document.querySelector('[role="alert"]')).toBeNull()
  })

  it('has its own sentence for a failure that carries none', async () => {
    failure.reason = 'offline'
    render()
    await act(async () => { button('Reddet').click() })
    expect(document.querySelector('[role="alert"]')?.textContent).toBe('Davet yanıtlanamadı.')
  })
})
