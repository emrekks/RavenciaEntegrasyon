import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

type Kind = { kind: string; label: string; enabled: boolean }
type Call = { method: string; path: string; body: unknown }
const server = vi.hoisted(() => ({
  configured: true, kinds: [] as Kind[], keyId: null as string | null, calls: [] as Call[],
  /** Holds or refuses the next write. */
  onWrite: null as null | (() => Promise<void>)
}))
vi.mock('../../../shared/api/client', async importOriginal => {
  const hubApi = async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    const body = init?.body ? JSON.parse(init.body as string) as Record<string, unknown> : null
    if (method !== 'GET') {
      server.calls.push({ method, path, body })
      const onWrite = server.onWrite
      server.onWrite = null
      await onWrite?.()
    }
    if (path === '/notifications/push/kinds') server.kinds = server.kinds.map(item => ({ ...item, enabled: (body!.kinds as Record<string, boolean>)[item.kind] ?? item.enabled }))
    else if (path === '/notifications/push/apns') {
      server.configured = method === 'PUT'; server.keyId = method === 'PUT' ? body!.keyId as string : null
      // 204 without a body: the screen reads the settings again.
      if (method === 'DELETE') return undefined
    }
    else if (path.startsWith('/notifications/push/device')) return undefined
    else if (path !== '/notifications/push') throw new Error(`Test API fixture does not handle ${path}`)
    return { configured: server.configured, deviceCount: 0, kinds: structuredClone(server.kinds), ...(server.keyId ? { apnsKeyId: server.keyId } : {}) }
  }
  return { ...(await importOriginal<typeof import('../../../shared/api/client')>()), hubApi, hubPoll: hubApi }
})

import { ApiRequestError } from '../../../shared/api/client'
import { byText, cleanup, click, render, settleWhileBusy, type, waitFor } from '../../../test/render'
import { fakePushShell, pushToken } from '../../../test/push-shell'
import { PushNotificationsSection } from './PushNotificationsSection'

const browserNote = 'Bildirimler iPhone uygulamasından açılır.'
const deniedNote = 'iPhone Ayarları › Bildirimler › Ravencia bölümünden izin verin.'
const notConfiguredNote = 'Bildirim gönderimi henüz kurulmadı.'

beforeEach(() => {
  Object.assign(server, { configured: true, keyId: null, calls: [], onWrite: null })
  server.kinds = [{ kind: 'NEW_ORDERS', label: 'Yeni Siparişler', enabled: true }, { kind: 'JOB_ERRORS', label: 'İşlem Hataları', enabled: false }]
})
afterEach(() => { cleanup(); localStorage.clear(); vi.unstubAllGlobals() })

async function open(role = 'OPERATIONS') {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter><PushNotificationsSection role={role} /></MemoryRouter></QueryClientProvider>)
  await settleWhileBusy(client, 3, 5)
  return host
}
const button = (host: ParentNode, label: string) => Array.from(host.querySelectorAll('button')).find(item => item.textContent?.trim() === label)
const toggle = (host: ParentNode, label: string) => host.querySelector<HTMLInputElement>(`input[role="switch"][aria-label="${label}"]`)!
const shown = (host: ParentNode) => Array.from(host.querySelectorAll<HTMLInputElement>('input[role="switch"]')).map(input => [input.getAttribute('aria-label'), input.checked])

describe('the kind switches', () => {
  it('show the server’s values and save one at a time', async () => {
    const host = await open()
    expect(shown(host)).toEqual([['Yeni Siparişler', true], ['İşlem Hataları', false]])
    let answer = () => undefined as void
    server.onWrite = () => new Promise(resolve => { answer = resolve })
    click(toggle(host, 'İşlem Hataları'))
    // The new value shows before the answer; the other switch waits for it.
    await waitFor(() => toggle(host, 'Yeni Siparişler').disabled)
    expect(toggle(host, 'İşlem Hataları').checked).toBe(true)
    click(toggle(host, 'İşlem Hataları'))
    await act(async () => answer())
    await waitFor(() => !toggle(host, 'Yeni Siparişler').disabled)
    expect(server.calls).toEqual([{ method: 'PUT', path: '/notifications/push/kinds', body: { kinds: { JOB_ERRORS: true } } }])
    expect(shown(host)).toEqual([['Yeni Siparişler', true], ['İşlem Hataları', true]])
  })
  it('return to the old value on an error and say why', async () => {
    const host = await open()
    let refuse = () => undefined as void
    server.onWrite = () => new Promise((_resolve, reject) => { refuse = () => reject(new ApiRequestError('Bu bildirim türü açılamaz.', 400)) })
    click(toggle(host, 'Yeni Siparişler'))
    await waitFor(() => !toggle(host, 'Yeni Siparişler').checked)
    await act(async () => refuse())
    await waitFor(() => expect(host.querySelector('[role="alert"]')?.textContent).toContain('Bu bildirim türü açılamaz.'))
    expect(toggle(host, 'Yeni Siparişler').checked).toBe(true)
  })
})

describe('this phone', () => {
  it('a browser shows no “Bildirimleri Aç”, only where to turn them on', async () => {
    server.configured = false
    const host = await open()
    expect(host.textContent).toContain(browserNote)
    expect(button(host, 'Bildirimleri Aç')).toBeUndefined()
    expect(host.textContent).not.toContain(notConfiguredNote)
  })
  it('turns on and off in the app, and asks iOS only after the tap', async () => {
    const shell = fakePushShell()
    const host = await open()
    expect(host.textContent).not.toContain(browserNote)
    expect(shell.requestPermissions).not.toHaveBeenCalled()
    click(button(host, 'Bildirimleri Aç')!)
    await waitFor(() => button(host, 'Bildirimleri Kapat'))
    click(button(host, 'Bildirimleri Kapat')!)
    await waitFor(() => button(host, 'Bildirimleri Aç'))
    const device = { token: pushToken, environment: 'PRODUCTION' }
    expect(server.calls).toEqual([{ method: 'PUT', path: '/notifications/push/device', body: device }, { method: 'POST', path: '/notifications/push/device/remove', body: device }])
  })
  it('says where to allow them when iOS denied, and offers the button again once allowed there', async () => {
    const shell = fakePushShell({ answer: 'denied' })
    const host = await open()
    click(button(host, 'Bildirimleri Aç')!)
    await waitFor(() => expect(host.textContent).toContain(deniedNote))
    expect(button(host, 'Bildirimleri Aç')).toBeUndefined()
    // The person allows them in iPhone Ayarları and comes back.
    shell.permission = 'granted'
    act(() => { document.dispatchEvent(new Event('visibilitychange')) })
    await waitFor(() => button(host, 'Bildirimleri Aç'))
    expect(host.textContent).not.toContain(deniedNote)
  })
  it('says that sending is not set up yet', async () => {
    server.configured = false
    fakePushShell()
    const host = await open()
    expect(host.textContent).toContain(notConfiguredNote)
    expect(button(host, 'Bildirimleri Aç')).toBeUndefined()
  })
  it('shows why the phone could not be turned on', async () => {
    fakePushShell({ register: 'error' })
    const host = await open()
    click(button(host, 'Bildirimleri Aç')!)
    await waitFor(() => expect(host.querySelector('[role="alert"]')?.textContent).toContain('Bu telefon bildirimlere kaydedilemedi.'))
    expect(button(host, 'Bildirimleri Aç')!.disabled).toBe(false)
  })
  it.each([['Load failed', new TypeError('Load failed'), 'Bildirimler açılamadı.'], ['a server error', new ApiRequestError('Sunucu yanıt vermiyor.', 503), 'Sunucu yanıt vermiyor.']])('after %s the phone is not shown as on, and can be tried again', async (_what, failure, message) => {
    fakePushShell()
    const host = await open()
    server.onWrite = async () => { throw failure }
    click(button(host, 'Bildirimleri Aç')!)
    await waitFor(() => expect(host.querySelector('[role="alert"]')?.textContent).toBe(message))
    expect(host.querySelector('.ss-auth .ss-tag')?.textContent).toBe('Kapalı')
    expect(host.textContent).not.toContain('Seçtiğiniz bildirimler bu telefona gelir.')
    expect(button(host, 'Bildirimleri Kapat')).toBeUndefined()
    click(button(host, 'Bildirimleri Aç')!)
    await waitFor(() => button(host, 'Bildirimleri Kapat'))
    expect(host.querySelector('.ss-auth .ss-tag')?.textContent).toBe('Açık')
    expect(host.querySelector('[role="alert"]')).toBeNull()
  })
  it('leaves an ended session to the sign-in screen instead of calling it a notification error', async () => {
    fakePushShell()
    const host = await open()
    server.onWrite = async () => { throw new ApiRequestError('Oturumunuz sona erdi; yeniden giriş yapın.', 401, 'AUTHENTICATION_REQUIRED') }
    click(button(host, 'Bildirimleri Aç')!)
    await waitFor(() => server.calls.length === 1 && !button(host, 'Bildirimleri Aç')!.disabled)
    expect(host.querySelector('[role="alert"]')).toBeNull()
    expect(host.querySelector('.ss-auth .ss-tag')?.textContent).toBe('Kapalı')
  })
  it('asks for an app update in a build without phone notifications', async () => {
    vi.stubGlobal('Capacitor', { Plugins: {}, isNativePlatform: () => true })
    const host = await open()
    expect(host.textContent).toContain('Bildirimler için uygulamayı güncelleyin.')
    expect(host.textContent).not.toContain(browserNote)
  })
})

describe('APNs Anahtarı', () => {
  const secret = '-----BEGIN PRIVATE KEY-----\ntest-only\n-----END PRIVATE KEY-----'
  const field = (host: ParentNode, label: string) => Array.from(host.querySelectorAll('label')).find(item => item.querySelector('small')?.textContent === label)!.querySelector('input')!
  async function fill(host: HTMLElement) {
    type(field(host, 'Key ID'), ' ABC1234567 ')
    type(field(host, 'Team ID'), 'TEAM123456')
    const input = field(host, '.p8 Dosyası')
    Object.defineProperty(input, 'files', { configurable: true, value: [new File([secret], 'AuthKey_ABC1234567.p8')] })
    act(() => { input.dispatchEvent(new Event('change', { bubbles: true })) })
    await waitFor(() => !button(host, 'Kaydet')!.disabled)
  }
  beforeEach(() => { server.configured = false })

  it.each(['ADMINISTRATOR', 'OPERATIONS', 'ACCOUNTING', 'READONLY', undefined])('is hidden for %s', async role => {
    const host = await open(role ?? '')
    expect(host.textContent).not.toContain('APNs Anahtarı')
  })
  it('sends the three values, shows “Kurulu” and never the file’s text', async () => {
    const host = await open('OWNER')
    const pages: string[] = []
    const watch = new MutationObserver(() => pages.push(document.documentElement.outerHTML))
    watch.observe(document.documentElement, { subtree: true, childList: true, characterData: true, attributes: true })
    expect(button(host, 'Kaydet')!.disabled).toBe(true)
    await fill(host)
    click(button(host, 'Kaydet')!)
    await waitFor(() => expect(host.textContent).toContain('Kurulu'))
    watch.disconnect()
    expect(server.calls).toEqual([{ method: 'PUT', path: '/notifications/push/apns', body: { keyId: 'ABC1234567', teamId: 'TEAM123456', privateKey: secret } }])
    expect(host.textContent).toContain('ABC1234567')
    expect(host.querySelector('input[type="file"]')).toBeNull()
    expect(pages.length).toBeGreaterThan(0)
    expect([...pages, JSON.stringify(localStorage), JSON.stringify(sessionStorage)].filter(text => text.includes('test-only'))).toEqual([])
  })
  it('shows the server’s message on a refusal and keeps the form', async () => {
    const host = await open('OWNER')
    await fill(host)
    server.onWrite = async () => { throw new ApiRequestError('Dosya bir APNs anahtarı değil.', 400) }
    click(button(host, 'Kaydet')!)
    await waitFor(() => expect(host.querySelector('[role="alert"]')?.textContent).toContain('Dosya bir APNs anahtarı değil.'))
    expect(field(host, 'Key ID').value).toBe(' ABC1234567 ')
    expect(host.textContent).not.toContain('Kurulu')
  })
  it('Kaldır asks first', async () => {
    Object.assign(server, { configured: true, keyId: 'ABC1234567' })
    const host = await open('OWNER')
    click(button(host, 'Kaldır')!)
    const dialog = await waitFor(() => document.querySelector<HTMLElement>('[role="dialog"]'))
    expect(server.calls).toEqual([])
    click(byText(dialog, 'button', 'Vazgeç'))
    await waitFor(() => !document.querySelector('[role="dialog"]'))
    expect(server.calls).toEqual([])
    click(button(host, 'Kaldır')!)
    click(byText(await waitFor(() => document.querySelector<HTMLElement>('[role="dialog"]')), 'button', 'Kaldır'))
    await waitFor(() => button(host, 'Kaydet'))
    expect(server.calls).toEqual([{ method: 'DELETE', path: '/notifications/push/apns', body: null }])
  })
})

describe('an owner who must set up the authenticator first', () => {
  const message = 'Yönetici rolleri için iki adımlı doğrulama zorunludur; değişiklik yapmadan önce Güvenlik ayarlarından kurun.'
  const refuse = async () => { throw new ApiRequestError(message, 403, 'MFA_ENROLLMENT_REQUIRED') }
  const alerts = (host: ParentNode) => Array.from(host.querySelectorAll('[role="alert"]')).map(item => item.textContent)

  it('reads the server’s sentence for the phone, which stays off, and for a kind', async () => {
    fakePushShell()
    const host = await open('OWNER')
    server.onWrite = refuse
    click(button(host, 'Bildirimleri Aç')!)
    await waitFor(() => expect(alerts(host)).toEqual([message]))
    expect(host.querySelector('.ss-auth .ss-tag')?.textContent).toBe('Kapalı')
    server.onWrite = refuse
    click(toggle(host, 'Yeni Siparişler'))
    await waitFor(() => expect(alerts(host)).toEqual([message, message]))
    expect(toggle(host, 'Yeni Siparişler').checked).toBe(true)
  })
  it('reads it for the APNs key', async () => {
    Object.assign(server, { configured: true, keyId: 'ABC1234567' })
    const host = await open('OWNER')
    server.onWrite = refuse
    click(button(host, 'Kaldır')!)
    click(byText(await waitFor(() => document.querySelector<HTMLElement>('[role="dialog"]')), 'button', 'Kaldır'))
    await waitFor(() => expect(alerts(host)).toEqual([message]))
    expect(host.textContent).toContain('Kurulu')
  })
})
