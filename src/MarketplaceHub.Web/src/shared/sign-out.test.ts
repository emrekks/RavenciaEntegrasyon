// @vitest-environment node
// Node: jsdom's window.location.replace can be neither replaced nor watched. The page's globals are stubbed below.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fakePushShell, pushToken } from '../test/push-shell'
import { enablePush, refreshPush } from './native-push'
import { registrationGuard } from './native-push-device'
import { querySnapshotKey } from './query-snapshot'
import { signOut } from './sign-out'

type Sent = { url: string; init: RequestInit | undefined }
let requests: Sent[]
let answerLogout: () => Promise<Response>
const replace = vi.fn()

function memoryStorage(entries: Record<string, string>) {
  const items = new Map(Object.entries(entries))
  return {
    get length() { return items.size },
    key: (index: number) => [...items.keys()][index] ?? null,
    getItem: (key: string) => items.get(key) ?? null,
    setItem: (key: string, value: string) => { items.set(key, value) },
    removeItem: (key: string) => { items.delete(key) },
    keys: () => [...items.keys()]
  }
}
// What was left in the browser's stores when the page was told to leave.
let leftBehind: string[]

const logouts = () => requests.filter(request => request.url.endsWith('/logout'))
const left = async () => { await signOut(); expect(replace).toHaveBeenCalledOnce() }

beforeEach(() => {
  requests = []
  leftBehind = []
  answerLogout = async () => new Response(null, { status: 204 })
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    requests.push({ url, init })
    if (url.endsWith('/csrf')) return Response.json({ token: 'csrf' })
    return url.endsWith('/logout') ? answerLogout() : new Response(null, { status: 204 })
  }))
  const local = memoryStorage({ 'ravencia.notification-history@t:u': '[]', 'ravencia.sidebarPinned': 'true' })
  const session = memoryStorage({ [querySnapshotKey]: '{}' })
  vi.stubGlobal('localStorage', local)
  vi.stubGlobal('sessionStorage', session)
  replace.mockReset().mockImplementation(() => { leftBehind = [...local.keys(), ...session.keys()] })
  vi.stubGlobal('window', { location: { origin: 'https://panel.test', replace }, setTimeout, clearTimeout })
})
afterEach(() => vi.unstubAllGlobals())

describe('signOut in a browser', () => {
  it('sends the request without a body, exactly as before, clears this person’s storage and leaves', async () => {
    await left()
    expect(logouts()).toHaveLength(1)
    const { url, init } = logouts()[0]
    expect(url).toBe('/api/v1/auth/logout')
    expect({ ...init, headers: undefined }).toEqual({ method: 'POST', credentials: 'same-origin', headers: undefined })
    expect('body' in init!).toBe(false)
    expect(Object.fromEntries(new Headers(init!.headers))).toEqual({ 'x-csrf-token': 'csrf' })
    expect(leftBehind).toEqual(['ravencia.sidebarPinned'])
    expect(replace.mock.calls[0][0]).toMatch(/^\/\?signedOut=\d+$/)
  })
  it.each([['is refused', 'signedOut', async () => Response.json({}, { status: 401 })], ['gets no answer', 'signOutFailed', async () => { throw new TypeError('network') }],
    ['meets a server error', 'signOutFailed', async () => Response.json({}, { status: 500 })]])('leaves all the same when the request %s, by the address %s', async (_how, param, answer) => {
    answerLogout = answer
    await left()
    expect(leftBehind).toEqual(['ravencia.sidebarPinned'])
    expect(replace.mock.calls[0][0]).toMatch(new RegExp(`^/\\?${param}=\\d+$`))
  })
})

describe('signOut on a page another account has replaced', () => {
  it('leaves the other account’s session, storage and page alone', async () => {
    answerLogout = async () => Response.json({ code: 'SESSION_OF_ANOTHER_ACCOUNT' }, { status: 401 })
    await signOut()
    expect(replace).not.toHaveBeenCalled()
    expect(localStorage.getItem('ravencia.notification-history@t:u')).toBe('[]')
    expect(registrationGuard()()).toBe(true)
  })
})

describe('signOut in the app', () => {
  it('names the phone, unregisters it and clears the badge', async () => {
    const shell = fakePushShell()
    await enablePush()
    await left()
    expect(JSON.parse(logouts()[0].init!.body as string)).toEqual({ deviceToken: pushToken })
    expect(shell.unregister).toHaveBeenCalledOnce()
    expect(shell.setBadge).toHaveBeenLastCalledWith({ count: 0 })
    expect(leftBehind).toEqual(['ravencia.sidebarPinned'])
  })
  it('sends no body when the phone’s notifications were never turned on', async () => {
    fakePushShell()
    await left()
    expect('body' in logouts()[0].init!).toBe(false)
  })
  it('a failed request still unregisters, clears storage and leaves', async () => {
    const shell = fakePushShell()
    await enablePush()
    answerLogout = async () => { throw new TypeError('network') }
    await left()
    expect(shell.unregister).toHaveBeenCalledOnce()
    expect(leftBehind).toEqual(['ravencia.sidebarPinned'])
  })
  it.each(['before', 'during'])('a registration that started %s the request and ends while it waits sends no PUT', async started => {
    const shell = fakePushShell()
    await enablePush()
    const puts = () => requests.filter(request => request.url.endsWith('/push/device')).length
    const putsBefore = puts()
    shell.register.mockImplementation(async () => undefined)
    let answer = () => undefined as void
    answerLogout = () => new Promise(resolve => { answer = () => resolve(new Response(null, { status: 204 })) })
    let refreshing = started === 'before' ? refreshPush() : undefined
    const leaving = signOut()
    await vi.waitFor(() => expect(logouts()).toHaveLength(1))
    refreshing ??= refreshPush()
    await vi.waitFor(() => expect(shell.register).toHaveBeenCalledTimes(2))
    shell.emit('registration', { value: pushToken })
    await refreshing
    expect(puts()).toBe(putsBefore)
    answer()
    await leaving
    expect(leftBehind).toEqual(['ravencia.sidebarPinned'])
  })
  it('leaves even when the shell never answers', async () => {
    const shell = fakePushShell()
    await enablePush()
    shell.unregister.mockImplementation(() => new Promise(() => undefined))
    shell.setBadge.mockImplementation(() => { throw new Error('gone') })
    await left()
  })
})
