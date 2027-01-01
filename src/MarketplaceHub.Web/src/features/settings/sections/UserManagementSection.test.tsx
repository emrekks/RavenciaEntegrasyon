import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'

const server = vi.hoisted(() => ({ refuse: true, posts: [] as Array<Record<string, unknown>>, items: [] as Array<Record<string, unknown>> }))
vi.mock('../../../shared/api', async importOriginal => {
  const actual = await importOriginal<typeof import('../../../shared/api')>()
  const hubApi = vi.fn(async (path: string, init?: RequestInit) => {
    if (path === '/settings/users/u1/status') return { temporaryPassword: null, invitationCode: 'ABCD-EFGH' }
    if (path !== '/settings/users') throw new Error(`Test API fixture does not handle ${path}`)
    if (init?.method !== 'POST') return { currentRole: 'OWNER', items: server.items, invitations: [] }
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

afterEach(() => { cleanup(); server.items = [] })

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

describe('Yönet', () => {
  const phones = 'Bu oturumlardan kayıtlı telefonlara bildirim de gitmez.'
  const openWindow = async (role: string, active = true) => {
    server.items = [{ id: 'u1', displayName: 'Deneme Kişi', email: 'deneme@example.test', role, active, lockedOut: false, passwordChangePending: false, mfaEnabled: true, openSessions: 2, lastLoginAt: null, self: false }]
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    render(<QueryClientProvider client={client}><main><UserManagementSection mfa={false} /></main></QueryClientProvider>)
    await settleWhileBusy(client, 3, 5)
    click(byText(document, 'button', 'Yönet'))
  }
  const choose = (label: string) => click(Array.from(document.querySelectorAll<HTMLElement>('.ss-users-action')).find(item => item.querySelector('b')?.textContent === label)!)
  const warning = () => document.querySelector('#ss-user-action .ss-callout.is-warn')?.textContent ?? ''

  it('says of every change that ends sessions that their phones get no notifications either', async () => {
    await openWindow('OPERATIONS')
    for (const label of ['Oturumları Kapat', 'Pasife Al', 'Şifre Sıfırla', 'İki Adımlı Doğrulamayı Sıfırla']) {
      choose(label)
      expect(warning(), label).toContain(phones)
      click(byText(document, 'button', 'Geri'))
    }
    // This role's change keeps the sessions, so nothing is said of them.
    choose('Rol Değiştir')
    expect(warning()).toBe('')
  })

  it('warns when the new role takes an administrator role away, not before one is chosen', async () => {
    await openWindow('ADMINISTRATOR')
    choose('Rol Değiştir')
    expect(warning()).toBe('')
    click(document.querySelector<HTMLElement>('#ss-user-action [aria-label^="Yeni Rol"]')!)
    click(Array.from(document.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.includes('Salt Okunur'))!)
    expect(warning()).toContain(phones)
  })

  it('shows the code of the invitation that enabling a person of another workspace sends', async () => {
    await openWindow('OPERATIONS', false)
    choose('Etkinleştir')
    type(document.querySelector<HTMLInputElement>('#ss-user-action input[type="password"]')!, 'gizli-parola')
    await act(async () => { document.querySelector<HTMLFormElement>('#ss-user-action')!.requestSubmit() })
    expect(document.body.textContent).toContain('Davet kodu ABCD-EFGH:')
    expect(document.body.textContent).not.toContain('etkinleştirildi')
  })
})
