import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'

const server = vi.hoisted(() => ({ refuse: true, posts: [] as Array<Record<string, unknown>> }))
vi.mock('../../../shared/api', async importOriginal => {
  const actual = await importOriginal<typeof import('../../../shared/api')>()
  const hubApi = vi.fn(async (path: string, init?: RequestInit) => {
    if (path !== '/settings/users') throw new Error(`Test API fixture does not handle ${path}`)
    if (init?.method !== 'POST') return { currentRole: 'OWNER', items: [], invitations: [] }
    server.posts.push(JSON.parse(String(init.body)) as Record<string, unknown>)
    if (server.refuse) throw new actual.ApiRequestError('Bu kişi zaten bu çalışma alanında.', 409, 'USER_EXISTS')
    return { temporaryPassword: 'fake-temp-123' }
  })
  return { ...actual, hubApi }
})
const copy = vi.hoisted(() => vi.fn(async () => true))
vi.mock('../../../shared/copy-text', () => ({ copyText: copy }))

import { byText, cleanup, click, render, settleWhileBusy, type } from '../../../test/render'
import { UserManagementSection } from './UserManagementSection'

afterEach(cleanup)

const field = (selector: string) => document.querySelector<HTMLInputElement>(`#ss-user-add ${selector}`)!
const code = () => field('input[autocomplete="one-time-code"]')
const toasts = () => document.querySelectorAll('.app-toast').length

describe('Kullanıcı Ekle', () => {
  it('empties the used code after a refusal, and shows the same result again when the step is repeated', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    render(<QueryClientProvider client={client}><UserManagementSection mfa /></QueryClientProvider>)
    const settle = () => settleWhileBusy(client, 3, 5)
    const submit = async () => {
      await act(async () => { document.querySelector<HTMLFormElement>('#ss-user-add')!.requestSubmit() })
      await settle()
    }
    await settle()
    click(byText(document, 'button', 'Kullanıcı Ekle'))
    type(field('input:not([type])'), 'Deneme Kişi')
    type(field('input[type="email"]'), 'deneme@example.test')
    type(field('input[type="password"]'), 'gizli-parola')
    type(code(), '123456')
    await submit()
    expect(document.querySelector('#ss-user-add [role="alert"]')?.textContent).toContain('zaten bu çalışma alanında')
    // A code works once (L54-10); what else was typed stays.
    expect(code().value).toBe('')
    expect(field('input[type="email"]').value).toBe('deneme@example.test')

    server.refuse = false
    type(code(), '654321')
    await submit()
    expect(server.posts.map(post => post.code)).toEqual(['123456', '654321'])

    // L54-12: the same step done twice gives the same words, and both times a notification.
    const copyPassword = async () => { await act(async () => { byText(document, 'button', 'Kopyala').click() }) }
    await copyPassword()
    expect(toasts()).toBe(1)
    click(document.querySelector<HTMLElement>('.app-toast button')!)
    expect(toasts()).toBe(0)
    await copyPassword()
    expect(toasts()).toBe(1)
  })
})
