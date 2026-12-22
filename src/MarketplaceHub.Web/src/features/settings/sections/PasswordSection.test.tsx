import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

type Call = { method: string; path: string; body: unknown }
const server = vi.hoisted(() => ({ calls: [] as Call[], state: 'ACTIVE', onChange: null as null | (() => Promise<void>), refusePhone: false }))
vi.mock('../../../shared/api/client', async importOriginal => {
  const actual = await importOriginal<typeof import('../../../shared/api/client')>()
  const hubApi = async (path: string, init?: RequestInit) => {
    server.calls.push({ method: init?.method ?? 'GET', path, body: init?.body ? JSON.parse(init.body as string) : null })
    if (path === '/auth/change-password') { await server.onChange?.(); return { state: server.state } }
    if (path === '/notifications/push/device') { if (server.refusePhone) throw new actual.ApiRequestError('Kaydedilemedi.', 503); return undefined }
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  return { ...actual, hubApi, hubPoll: hubApi }
})

import { ApiRequestError } from '../../../shared/api/client'
import { queryKeys } from '../../../shared/api/query-keys'
import { acceptedMark, confirmMark, keepDeviceToken, pushTurnedOn } from '../../../shared/native-push-device'
import { cleanup, click, flush, key, render, type as typeInto, waitFor } from '../../../test/render'
import { fakePushShell, pushToken } from '../../../test/push-shell'
import { PasswordSection } from './PasswordSection'

// Made-up values.
const current = 'Eski-Ornek-Deger-1!'
const next = 'Yeni-Ornek-Deger-2!'
// The toast draws the first sentence as its title and the second as its line.
const doneMessage = 'Diğer cihazlardaki oturumlar kapatıldı.'

beforeEach(() => { Object.assign(server, { calls: [], state: 'ACTIVE', onChange: null, refusePhone: false }) })
afterEach(() => { cleanup(); localStorage.clear(); vi.unstubAllGlobals() })

function open() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { id: 'u1', email: 'ayse@example.invalid', displayName: 'Ayşe', role: 'READONLY', state: 'ACTIVE', tenantId: 't1' })
  client.setQueryData(queryKeys.sessions(), [])
  const { host } = render(<QueryClientProvider client={client}><PasswordSection /></QueryClientProvider>)
  click(button('Parolayı Değiştir', host))
  return { client, host }
}
const button = (label: string, root: ParentNode = document) => Array.from(root.querySelectorAll('button')).find(item => item.textContent?.trim() === label)!
const dialog = () => document.querySelector<HTMLElement>('[role="dialog"]')
const field = (name: string) => dialog()!.querySelector<HTMLInputElement>(`input[name="${name}"]`)!
const alertText = () => dialog()?.querySelector('[role="alert"]')?.textContent ?? null
const sent = () => server.calls.filter(call => call.path === '/auth/change-password')
const stale = (client: QueryClient, queryKey: readonly unknown[]) => client.getQueryState(queryKey)?.isInvalidated
function submit(values: { current?: string; next?: string; confirm?: string } = {}) {
  typeInto(field('current'), values.current ?? current)
  typeInto(field('next'), values.next ?? next)
  typeInto(field('confirm'), values.confirm ?? values.next ?? next)
  act(() => { dialog()!.querySelector('form')!.requestSubmit() })
}

describe('the window', () => {
  it('names the account for password managers and marks each field', () => {
    open()
    const user = field('username')
    expect([user.value, user.autocomplete, user.readOnly, user.tabIndex]).toEqual(['ayse@example.invalid', 'username', true, -1])
    expect(['current', 'next', 'confirm'].map(name => [field(name).type, field(name).autocomplete])).toEqual([['password', 'current-password'], ['password', 'new-password'], ['password', 'new-password']])
    expect(Array.from(dialog()!.querySelectorAll('label')).map(label => label.textContent)).toEqual(['Geçerli Parola', 'Yeni Parola', 'Yeni Parola (Tekrar)'])
  })
  it('shows and hides what is typed', () => {
    open()
    const toggle = field('next').parentElement!.querySelector('button')!
    expect(Array.from(dialog()!.querySelectorAll('form button')).map(item => item.getAttribute('aria-label')))
      .toEqual(['Geçerli Parolayı Göster', 'Yeni Parolayı Göster', 'Yeni Parolayı (Tekrar) Göster'])
    click(toggle)
    expect([field('next').type, field('current').type, toggle.getAttribute('aria-label')]).toEqual(['text', 'password', 'Yeni Parolayı Gizle'])
  })
  it('keeps nothing typed once closed', () => {
    const { host } = open()
    typeInto(field('current'), current)
    click(button('Vazgeç'))
    expect(dialog()).toBeNull()
    click(button('Parolayı Değiştir', host))
    expect(field('current').value).toBe('')
  })
})

describe('what is checked before sending', () => {
  it.each([
    ['a different repeat', { confirm: `${next}x` }, 'Yeni parola ile tekrarı aynı değil.'],
    ['14 characters', { next: 'Ab1!Ab1!Ab1!Ab' }, 'Yeni parola 15-64 karakter olmalı.'],
    ['65 characters', { next: 'Ab1!x'.repeat(13) }, 'Yeni parola 15-64 karakter olmalı.'],
    ['the current one', { next: current }, 'Yeni parola geçerli paroladan farklı olmalı.']
  ])('refuses %s', (_what, values, message) => {
    open()
    submit(values)
    expect(alertText()).toBe(message)
    expect(sent()).toEqual([])
  })
  it.each([15, 64])('sends %i characters', async length => {
    open()
    const value = 'Ab1!x'.repeat(13).slice(0, length)
    submit({ next: value })
    await waitFor(() => !dialog())
    expect(sent()).toEqual([{ method: 'POST', path: '/auth/change-password', body: { currentPassword: current, newPassword: value } }])
  })
  it('sends nothing while an answer is awaited, and stays open', async () => {
    let answer = () => undefined as void
    server.onChange = () => new Promise(resolve => { answer = resolve })
    open()
    submit()
    act(() => { dialog()!.querySelector('form')!.requestSubmit() })
    key(document, 'Escape')
    expect(dialog()).not.toBeNull()
    expect(button('Vazgeç').disabled).toBe(true)
    // What is offered to the password manager is what was sent: it cannot be typed over meanwhile.
    expect(['current', 'next', 'confirm'].map(name => [field(name).readOnly, field(name).disabled])).toEqual([[true, false], [true, false], [true, false]])
    await act(async () => answer())
    await waitFor(() => !dialog())
    expect(sent()).toHaveLength(1)
  })
})

describe('a refusal', () => {
  it.each([
    ['CURRENT_PASSWORD_INVALID', new ApiRequestError('Mevcut parola doğrulanamadı.', 400, 'CURRENT_PASSWORD_INVALID'), 'Mevcut parola doğrulanamadı.'],
    ['PASSWORD_POLICY_FAILED', new ApiRequestError('Yeni parola yaygın olmamalıdır.', 400, 'PASSWORD_POLICY_FAILED'), 'Yeni parola yaygın olmamalıdır.'],
    ['PASSWORD_CHANGE_FAILED', new ApiRequestError('Parola değiştirilemedi; simge içermelidir.', 400, 'PASSWORD_CHANGE_FAILED'), 'Parola değiştirilemedi; simge içermelidir.'],
    ['429', new ApiRequestError('Çok fazla istek gönderildi.', 429, 'RATE_LIMITED'), 'Çok fazla deneme yapıldı. Bir dakika bekleyip yeniden deneyin.'],
    ['a dropped connection', new TypeError('Failed to fetch'), 'Yanıt alınamadı; parolanız değişmiş olabilir. Bağlantınızı kontrol edip yeniden deneyin.'],
    ['a gateway without an answer', new ApiRequestError('İşlem tamamlanamadı (502).', 502), 'Yanıt alınamadı; parolanız değişmiş olabilir. Bağlantınızı kontrol edip yeniden deneyin.'],
    ['a time-out', new ApiRequestError('Liste yenileniyor', 0, 'CLIENT_TIMEOUT'), 'Yanıt alınamadı; parolanız değişmiş olabilir. Bağlantınızı kontrol edip yeniden deneyin.'],
    ['an ended session (its own window opens)', new ApiRequestError('Oturum bulunamadı.', 401, 'AUTHENTICATION_REQUIRED'), null]
  ])('%s is said in the window', async (_what, reason, message) => {
    server.onChange = () => Promise.reject(reason)
    const { client } = open()
    submit()
    await waitFor(() => !button('Vazgeç').disabled)
    expect(alertText()).toBe(message)
    expect(document.body.textContent).not.toContain(doneMessage)
    expect(stale(client, queryKeys.me())).toBe(false)
  })
})

describe('after the change', () => {
  it.each(['ACTIVE', 'MFA_CHALLENGE'])('%s: closes, says so and reads the account and the sessions again', async state => {
    server.state = state
    const { client } = open()
    submit()
    await waitFor(() => stale(client, queryKeys.sessions()))
    expect(dialog()).toBeNull()
    expect(document.body.textContent).toContain(doneMessage)
    expect(stale(client, queryKeys.me())).toBe(true)
  })
  it('offers the new password to the browser, only once the server has accepted it', async () => {
    const store = vi.fn(() => Promise.resolve())
    const seen: Array<Record<string, FormDataEntryValue>> = []
    vi.stubGlobal('PasswordCredential', class { constructor(form: HTMLFormElement) { seen.push(Object.fromEntries(new FormData(form))) } })
    vi.stubGlobal('navigator', Object.assign(Object.create(navigator) as Navigator, {}))
    Object.defineProperty(navigator, 'credentials', { value: { store }, configurable: true })
    server.onChange = () => Promise.reject(new ApiRequestError('Mevcut parola doğrulanamadı.', 400, 'CURRENT_PASSWORD_INVALID'))
    open()
    submit()
    await waitFor(alertText)
    expect(store).not.toHaveBeenCalled()
    server.onChange = null
    submit()
    await waitFor(() => !dialog())
    expect(seen).toEqual([{ username: 'ayse@example.invalid', current, next, confirm: next }])
    expect(store).toHaveBeenCalledOnce()
  })
  it('offers the new password to iOS in the app, once and only after the server has accepted it', async () => {
    const savePassword = vi.fn(() => Promise.resolve())
    vi.stubGlobal('Capacitor', { Plugins: { RavenciaShell: { savePassword } }, isNativePlatform: () => true })
    server.onChange = () => Promise.reject(new ApiRequestError('Mevcut parola doğrulanamadı.', 400, 'CURRENT_PASSWORD_INVALID'))
    open()
    submit()
    await waitFor(alertText)
    expect(savePassword).not.toHaveBeenCalled()
    server.onChange = null
    submit()
    await waitFor(() => !dialog())
    expect(savePassword.mock.calls).toEqual([[{ user: 'ayse@example.invalid', password: next, changed: true, changedAt: null }]])
  })
})

describe('this phone, which the server has just taken off its list', () => {
  const phoneCalls = () => server.calls.filter(call => call.path === '/notifications/push/device')
  function phoneOn() {
    keepDeviceToken(pushToken)
    confirmMark(acceptedMark(pushToken))
    expect(pushTurnedOn()).toBe(true)
  }
  it('is registered again without asking iOS', async () => {
    const shell = fakePushShell({ permission: 'granted' })
    phoneOn()
    open()
    submit()
    await waitFor(() => phoneCalls().length > 0 && pushTurnedOn())
    expect(phoneCalls()).toHaveLength(1)
    expect(server.calls.map(call => call.path)).toEqual(['/auth/change-password', '/notifications/push/device'])
    expect(shell.requestPermissions).not.toHaveBeenCalled()
  })
  it('is off, without a word, when it cannot be registered', async () => {
    fakePushShell({ permission: 'granted' })
    server.refusePhone = true
    phoneOn()
    open()
    submit()
    await waitFor(() => phoneCalls().length > 0)
    await flush()
    expect(pushTurnedOn()).toBe(false)
    expect(document.body.textContent).not.toContain('Kaydedilemedi.')
  })
  describe.each([
    ['a dropped connection', () => new TypeError('Failed to fetch')],
    ['a gateway without an answer', () => new ApiRequestError('İşlem tamamlanamadı (502).', 502)]
  ])('after %s, when the password may have changed', (_what, reason) => {
    it.each([['is on again once the server accepts it', false], ['is off when the server refuses it', true]])('%s', async (_result, refused) => {
      fakePushShell({ permission: 'granted' })
      server.onChange = () => Promise.reject(reason())
      server.refusePhone = refused
      phoneOn()
      open()
      submit()
      await waitFor(() => phoneCalls().length > 0)
      await flush()
      expect(pushTurnedOn()).toBe(!refused)
      expect(alertText()).toContain('Yanıt alınamadı')
    })
  })
  it('is left alone when the server refuses the change', async () => {
    fakePushShell({ permission: 'granted' })
    server.onChange = () => Promise.reject(new ApiRequestError('Mevcut parola doğrulanamadı.', 400, 'CURRENT_PASSWORD_INVALID'))
    phoneOn()
    open()
    submit()
    await waitFor(alertText)
    await flush()
    expect([phoneCalls().length, pushTurnedOn()]).toEqual([0, true])
  })
  it('waits for the second factor: off until the workspace opens again', async () => {
    fakePushShell({ permission: 'granted' })
    server.state = 'MFA_CHALLENGE'
    phoneOn()
    const { client } = open()
    submit()
    await waitFor(() => stale(client, queryKeys.sessions()))
    await flush()
    expect([phoneCalls().length, pushTurnedOn()]).toEqual([0, false])
  })
  it('stays off when notifications were never turned on', async () => {
    fakePushShell({ permission: 'granted' })
    const { client } = open()
    submit()
    await waitFor(() => stale(client, queryKeys.sessions()))
    await flush()
    expect(phoneCalls()).toEqual([])
  })
})
