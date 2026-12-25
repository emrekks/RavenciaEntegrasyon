import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

type Call = { path: string; body: unknown }
const server = vi.hoisted(() => ({ calls: [] as Call[], refuse: null as unknown, hold: null as null | Promise<void> }))
vi.mock('../../../shared/api/client', async importOriginal => {
  const actual = await importOriginal<typeof import('../../../shared/api/client')>()
  const hubApi = async (path: string, init?: RequestInit) => {
    server.calls.push({ path, body: JSON.parse(String(init?.body ?? 'null')) })
    await server.hold
    if (server.refuse) { const reason = server.refuse; server.refuse = null; throw reason }
    if (path === '/auth/mfa/setup') return { otpauthUri: 'otpauth://totp/x', secret: 'JBSW Y3DP', qrSvg: '<svg xmlns="http://www.w3.org/2000/svg"/>', expiresAt: '2026-12-25T10:00:00Z' }
    if (path === '/auth/mfa/confirm' || path === '/auth/recovery-codes/regenerate') return { recoveryCodes: ['ABCD-EFGH-JKMN', 'PQRS-TVWX-YZ01'] }
    if (path === '/auth/mfa/disable') return undefined
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  return { ...actual, hubApi }
})

import { ApiRequestError } from '../../../shared/api/client'
import { queryKeys } from '../../../shared/api/query-keys'
import { cleanup, click, flush, key, render, type, waitFor } from '../../../test/render'
import { AuthenticatorSection } from './AuthenticatorSection'

const buttons = () => Array.from(document.querySelectorAll('button'))
const labels = () => Array.from(document.querySelectorAll('.ss-auth-side button')).map(item => item.textContent)
const button = (label: string, root: ParentNode = document) => Array.from(root.querySelectorAll('button')).find(item => item.textContent?.trim() === label && !item.hasAttribute('aria-label'))!
const field = (name: string) => document.querySelector<HTMLInputElement>(`.ss-modal input[name="${name}"]`)!
const alert = () => document.querySelector('.ss-modal [role="alert"]')?.textContent
const codes = () => document.querySelector('.ss-codes')
let client: QueryClient

function open(status: Partial<Parameters<typeof AuthenticatorSection>[0]['status']> = {}, path = '/settings') {
  client = new QueryClient()
  vi.spyOn(client, 'invalidateQueries')
  render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[path]}>
    <AuthenticatorSection status={{ totpState: 'ENABLED', recoveryCodesRemaining: 7, mfaRequired: false, ...status }} /></MemoryRouter></QueryClientProvider>)
}
async function submit(form: string) {
  act(() => { document.querySelector<HTMLFormElement>(`#${form}`)!.requestSubmit() })
  await flush()
}
async function prove(form: string, factor: string) {
  type(field('password'), 'gizli-parola')
  type(field('factor'), factor)
  await submit(form)
}
/** Presses a card's button; the windows' code is downloaded with the first one. */
async function openWindow(label: string) {
  click(button(label, document.querySelector('.ss-auth')!.parentElement!))
  await waitFor(() => document.querySelector('.ss-modal'))
}
const refreshed = () => vi.mocked(client.invalidateQueries).mock.calls.map(([filters]) => filters?.queryKey)

beforeEach(() => Object.assign(server, { calls: [], refuse: null, hold: null }))
afterEach(() => { cleanup(); localStorage.clear() })

describe('what is offered', () => {
  it('a second factor that is on can be replaced, turned off and given new recovery codes', () => {
    open()
    expect(labels()).toEqual(['Authenticator’ı Değiştir', 'Kapat', 'Kurtarma Kodlarını Yenile'])
    expect(document.body.textContent).toContain('kalan kurtarma kodu 7')
  })
  it('one the workspace requires cannot be turned off, and the card says why', () => {
    open({ mfaRequired: true })
    expect(labels()).toEqual(['Authenticator’ı Değiştir', 'Kurtarma Kodlarını Yenile'])
    expect(document.body.textContent).toContain('zorunlu olduğundan kapatılamaz')
  })
  it('one that is off can only be set up, with the password alone', async () => {
    open({ totpState: 'DISABLED', recoveryCodesRemaining: 0 })
    expect(labels()).toEqual(['Authenticator’ı Etkinleştir'])
    await openWindow('Authenticator’ı Etkinleştir')
    expect(field('factor')).toBeNull()
  })
  it('the reminder’s link opens the set-up, never over an authenticator that is on', async () => {
    open({ totpState: 'DISABLED' }, '/settings?kurulum=authenticator')
    await waitFor(() => document.querySelector('.ss-modal'))
    expect(document.querySelector('.ss-modal h2')?.textContent).toContain('Authenticator Kurulumu')
    cleanup()
    open({}, '/settings?kurulum=authenticator')
    expect(document.querySelector('.ss-modal')).toBeNull()
  })
})

describe('turning it off', () => {
  it('sends the password and the code, closes and reads the account again', async () => {
    open()
    await openWindow('Kapat')
    expect([field('password').autocomplete, field('factor').autocomplete, field('password').type]).toEqual(['current-password', 'one-time-code', 'password'])
    await prove('ss-mfa-form', '123 456')
    expect(server.calls).toEqual([{ path: '/auth/mfa/disable', body: { password: 'gizli-parola', code: '123456' } }])
    expect(document.querySelector('.ss-modal')).toBeNull()
    expect(document.body.textContent).toContain('İki Adımlı Doğrulama Kapatıldı')
    expect(refreshed()).toEqual([queryKeys.security(), queryKeys.sessions(), queryKeys.me()])
  })
  it('a refused code says so, keeps the window and empties the code alone', async () => {
    open()
    await openWindow('Kapat')
    server.refuse = new ApiRequestError('İkinci doğrulama kodu kabul edilmedi.', 401, 'SECOND_FACTOR_FAILED')
    await prove('ss-mfa-form', 'ABCD-EFGH-JKMN')
    expect(server.calls[0].body).toEqual({ password: 'gizli-parola', recoveryCode: 'ABCD-EFGH-JKMN' })
    expect(alert()).toBe('Mevcut doğrulayıcı kodu veya kurtarma kodu kabul edilmedi.')
    expect([field('password').value, field('factor').value]).toEqual(['gizli-parola', ''])
    expect(refreshed()).toEqual([])
  })
  it('without an answer it does not claim either way and reads the account again', async () => {
    open()
    await openWindow('Kapat')
    server.refuse = new TypeError('Failed to fetch')
    await prove('ss-mfa-form', '123456')
    expect(alert()).toContain('doğrulama kapanmış olabilir')
    // Not /me: while the server restarts that read can fail too, and its error takes the place of the whole panel and of this message.
    expect(refreshed()).toEqual([queryKeys.security(), queryKeys.sessions()])
  })
  it('sends once however often it is submitted', async () => {
    open()
    await openWindow('Kapat')
    let answer = () => {}
    server.hold = new Promise(resolve => { answer = resolve })
    await prove('ss-mfa-form', '123456')
    await submit('ss-mfa-form')
    answer()
    await flush()
    expect(server.calls).toHaveLength(1)
  })
})

describe('recovery codes', () => {
  it('are shown once after a renewal: Escape keeps them, Kodları Sakladım forgets them', async () => {
    open()
    await openWindow('Kurtarma Kodlarını Yenile')
    expect(Array.from(document.querySelectorAll('.ss-mfa-step > span')).map(item => item.textContent)).toEqual(['Parola', 'Kurtarma Kodları'])
    await prove('ss-mfa-form', '123456')
    expect(server.calls).toEqual([{ path: '/auth/recovery-codes/regenerate', body: { password: 'gizli-parola', code: '123456' } }])
    expect(codes()?.textContent).toContain('PQRS-TVWX-YZ01')
    key(document.querySelector('.ss-mfa')!, 'Escape')
    expect(codes()).not.toBeNull()
    expect(alert()).toContain('yeniden gösterilmez')
    click(button('Kodları Sakladım'))
    expect(document.querySelector('.ss-modal')).toBeNull()
    expect(document.body.textContent).toContain('Kurtarma Kodları Yenilendi')
    expect(document.body.textContent).not.toContain('PQRS-TVWX-YZ01')
    await openWindow('Kurtarma Kodlarını Yenile')
    expect(codes()).toBeNull()
  })
})

describe('replacing', () => {
  it('asks for the password and a code, then the new app’s code, and shows the new recovery codes', async () => {
    open()
    await openWindow('Authenticator’ı Değiştir')
    expect(document.querySelector('.ss-modal')?.textContent).toContain('bugünkü Authenticator geçerli kalır')
    await prove('ss-mfa-form', '123456')
    expect(document.querySelector('.ss-man code')?.textContent).toBe('JBSW Y3DP')
    await submit('ss-mfa-form')
    expect(alert()).toBe('6 haneli doğrulama kodunu girin.')
    Array.from(document.querySelectorAll<HTMLInputElement>('.ss-otp input')).forEach((digit, index) => type(digit, String(index + 1)))
    server.refuse = new ApiRequestError('Doğrulama kodu geçersiz.', 400, 'MFA_CODE_INVALID')
    await submit('ss-mfa-form')
    expect([alert(), codes()]).toEqual(['Doğrulama kodu geçersiz. Uygulamadaki güncel 6 haneli kodu girin.', null])
    await submit('ss-mfa-form')
    expect(server.calls.map(call => call.path)).toEqual(['/auth/mfa/setup', '/auth/mfa/confirm', '/auth/mfa/confirm'])
    expect(server.calls[2].body).toEqual({ code: '123456' })
    expect(codes()?.textContent).toContain('ABCD-EFGH-JKMN')
    click(button('Kodları Sakladım'))
    expect(document.body.textContent).toContain('Authenticator Değiştirildi')
    expect(buttons().some(item => item.textContent === 'Kodları Sakladım')).toBe(false)
  })
})
