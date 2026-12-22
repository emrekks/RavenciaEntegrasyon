import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fakePushShell, pushToken } from '../test/push-shell'
import { ApiRequestError } from './api/client'

const hubApi = vi.hoisted(() => vi.fn(async (_path: string, _init?: RequestInit): Promise<unknown> => undefined))
vi.mock('./api/client', async importOriginal => ({ ...(await importOriginal<typeof import('./api/client')>()), hubApi, hubPoll: hubApi }))

import { pushDeviceToken, pushTurnedOn, withPush } from './native-push-device'
import { setStorageScope } from './storage-scope'
import { disablePush, enablePush, installPushNavigation, keepPushCurrent, pushHref, pushPermission, refreshPush } from './native-push'

const sent = () => hubApi.mock.calls.map(([path, init]) => [init?.method ?? 'GET', path, init?.body ? JSON.parse(init.body as string) : null])
const device = { token: pushToken, environment: 'PRODUCTION' }
const registered = ['PUT', '/notifications/push/device', device]
const settle = async () => { for (let turn = 0; turn < 20; turn += 1) await Promise.resolve() }

beforeEach(() => { hubApi.mockReset().mockResolvedValue(undefined) })
afterEach(() => { setStorageScope(null, null); localStorage.clear(); vi.useRealTimers(); vi.unstubAllGlobals() })

describe('turning the phone on and off', () => {
  it('is unavailable in a browser and calls nothing there', async () => {
    await expect(pushPermission()).resolves.toBe('unavailable')
    await expect(enablePush()).resolves.toBe('unavailable')
    await refreshPush()
    await disablePush()
    expect(hubApi).not.toHaveBeenCalled()
  })
  it('asks only from enablePush', async () => {
    const shell = fakePushShell()
    await expect(pushPermission()).resolves.toBe('ask')
    await refreshPush()
    installPushNavigation(vi.fn())()
    expect(shell.requestPermissions).not.toHaveBeenCalled()
    await expect(enablePush()).resolves.toBe('granted')
    expect(shell.requestPermissions).toHaveBeenCalledOnce()
  })
  it('sends the token and environment', async () => {
    const shell = fakePushShell()
    await enablePush()
    expect(sent()).toEqual([registered])
    expect(pushTurnedOn()).toBe(true)
    expect(shell.listening('registration') + shell.listening('registrationError')).toBe(0)
  })
  it('reports denied without calling the server', async () => {
    const shell = fakePushShell({ answer: 'denied' })
    await expect(enablePush()).resolves.toBe('denied')
    expect(shell.register).not.toHaveBeenCalled()
    expect(hubApi).not.toHaveBeenCalled()
    expect(pushTurnedOn()).toBe(false)
  })
  it('registrationError rejects instead of waiting', async () => {
    const shell = fakePushShell({ register: 'error' })
    // The panel's own sentence: iOS's reason is English.
    await expect(enablePush()).rejects.toThrow('Bu telefon bildirimlere kaydedilemedi. Yeniden deneyin.')
    expect(shell.listening('registration')).toBe(0)
    expect(pushTurnedOn()).toBe(false)
  })
  it('gives up after 15 s when iOS never answers', async () => {
    vi.useFakeTimers()
    const shell = fakePushShell({ register: 'silent' })
    const outcome = vi.fn()
    void enablePush().catch(outcome)
    await vi.advanceTimersByTimeAsync(14_999)
    expect(outcome).not.toHaveBeenCalled()
    await vi.advanceTimersByTimeAsync(1)
    expect(outcome).toHaveBeenCalledOnce()
    expect(shell.listening('registration')).toBe(0)
  })
  it('stays off when the server refuses the phone, and forgets its token', async () => {
    fakePushShell()
    hubApi.mockRejectedValueOnce(new ApiRequestError('Geçersiz telefon.', 400))
    await expect(enablePush()).rejects.toThrow('Geçersiz telefon.')
    expect(pushTurnedOn()).toBe(false)
    expect(pushDeviceToken()).toBeNull()
  })
  it.each([['no answer', new TypeError('network')], ['a server error', new ApiRequestError('Sunucu hatası.', 503)]])('stays off after %s, keeps the token for sign-out, and the next start confirms it', async (_what, failure) => {
    fakePushShell()
    hubApi.mockRejectedValueOnce(failure)
    await expect(enablePush()).rejects.toBe(failure)
    expect(pushTurnedOn()).toBe(false)
    // The server may have the phone all the same: sign-out must name it.
    expect(pushDeviceToken()).toBe(pushToken)
    await refreshPush()
    expect(pushTurnedOn()).toBe(true)
  })
  it('a failed refresh leaves a confirmed phone on, but not for a new token or another person', async () => {
    const shell = fakePushShell()
    setStorageScope('t1', 'u1')
    await enablePush()
    hubApi.mockRejectedValue(new TypeError('network'))
    await expect(refreshPush()).rejects.toThrow()
    expect(pushTurnedOn()).toBe(true)
    setStorageScope('t1', 'u2')
    expect(pushTurnedOn()).toBe(false)
    setStorageScope('t1', 'u1')
    shell.register.mockImplementationOnce(async () => shell.emit('registration', { value: 'CD'.repeat(32) }))
    await expect(refreshPush()).rejects.toThrow()
    expect(pushTurnedOn()).toBe(false)
  })
  it('is on only for the person the server accepted last', async () => {
    fakePushShell()
    setStorageScope('t1', 'a')
    await enablePush()
    expect(pushTurnedOn()).toBe(true)
    // A's session expires and B signs in on the same phone: the token stays, B's registration takes the phone.
    setStorageScope('t1', 'b')
    expect(pushTurnedOn()).toBe(false)
    await refreshPush()
    expect(pushTurnedOn()).toBe(true)
    // A is back: the server still sends to B until it has accepted A again.
    setStorageScope('t1', 'a')
    expect(pushTurnedOn()).toBe(false)
    hubApi.mockRejectedValueOnce(new TypeError('network'))
    await expect(refreshPush()).rejects.toThrow()
    expect(pushTurnedOn()).toBe(false)
    await refreshPush()
    expect(pushTurnedOn()).toBe(true)
  })
  it('keeps the token when the session turned out to be over: sign-out must still name the phone', async () => {
    fakePushShell()
    hubApi.mockRejectedValueOnce(new ApiRequestError('Oturumunuz sona erdi; yeniden giriş yapın.', 401, 'AUTHENTICATION_REQUIRED'))
    await expect(enablePush()).rejects.toThrow()
    expect(pushTurnedOn()).toBe(false)
    expect(pushDeviceToken()).toBe(pushToken)
  })
  it('disablePush removes the phone, unregisters it and clears the badge', async () => {
    const shell = fakePushShell()
    await enablePush()
    hubApi.mockClear()
    await disablePush()
    expect(sent()).toEqual([['POST', '/notifications/push/device/remove', device]])
    expect(shell.unregister).toHaveBeenCalledOnce()
    expect(shell.setBadge).toHaveBeenLastCalledWith({ count: 0 })
    expect(pushTurnedOn()).toBe(false)
  })
  it('disablePush leaves the phone on when the server did not remove it', async () => {
    const shell = fakePushShell()
    await enablePush()
    hubApi.mockRejectedValueOnce(new TypeError('network'))
    await expect(disablePush()).rejects.toThrow()
    expect(shell.unregister).not.toHaveBeenCalled()
    expect(pushTurnedOn()).toBe(true)
  })
})

describe('refreshPush', () => {
  it('does nothing when the phone was never turned on or permission was withdrawn', async () => {
    const shell = fakePushShell({ permission: 'granted' })
    await refreshPush()
    expect(shell.register).not.toHaveBeenCalled()
    await enablePush()
    shell.register.mockClear(); hubApi.mockClear()
    shell.permission = 'denied'
    await refreshPush()
    expect(shell.register).not.toHaveBeenCalled()
    expect(hubApi).not.toHaveBeenCalled()
  })
  it('registers a phone that was turned on again', async () => {
    fakePushShell()
    await enablePush()
    hubApi.mockClear()
    await refreshPush()
    expect(sent()).toEqual([registered])
  })
  it('does not bring a phone back that was turned off while iOS was answering', async () => {
    const shell = fakePushShell()
    await enablePush()
    shell.register.mockImplementationOnce(async () => undefined)
    const refreshing = refreshPush()
    await settle()
    await disablePush()
    hubApi.mockClear()
    shell.emit('registration', { value: pushToken })
    await refreshing
    expect(hubApi).not.toHaveBeenCalled()
    expect(pushTurnedOn()).toBe(false)
  })
})

describe('keepPushCurrent', () => {
  const paths = () => sent().map(([, path]) => path)
  it('registers again and sets the server’s count as the badge at the start and on every return to the app', async () => {
    const shell = fakePushShell()
    await enablePush()
    hubApi.mockClear().mockImplementation(async path => path === '/notifications/push/badge' ? { count: 4 } : undefined)
    const stop = keepPushCurrent()
    await vi.waitFor(() => expect(shell.setBadge).toHaveBeenLastCalledWith({ count: 4 }))
    expect(paths().sort()).toEqual(['/notifications/push/badge', '/notifications/push/device'])
    hubApi.mockClear()
    document.dispatchEvent(new Event('visibilitychange'))
    await vi.waitFor(() => expect(paths()).toHaveLength(2))
    stop()
    hubApi.mockClear()
    document.dispatchEvent(new Event('visibilitychange'))
    await settle()
    expect(hubApi).not.toHaveBeenCalled()
  })
  it('asks nothing in a browser or on a phone that is off', async () => {
    keepPushCurrent()()
    fakePushShell({ permission: 'granted' })
    const stop = keepPushCurrent()
    await settle()
    stop()
    expect(hubApi).not.toHaveBeenCalled()
  })
})

describe('the page of a tapped notification', () => {
  const tap = (href: unknown) => ({ actionId: 'tap', notification: { data: { href } } })

  it('opens only same-origin panel paths', async () => {
    const refused = ['https://x', '//', '///', '//[', '//x:99999', '//x', '/\\x', '/api/v1/orders', '/api', '/x/../api/v1/orders', '/..//x', '/.//x', '/a\nb', '/\t/x', '', 'orders', 7, null, undefined, `/${'a'.repeat(500)}`]
    for (const value of refused) expect(pushHref(value), String(value)).toBeNull()
    for (const value of ['/orders?status=NEW&page=1#son', '/', '/apis', '/jobs?tab=problems']) expect(pushHref(value)).toBe(value)

    const shell = fakePushShell()
    const navigate = vi.fn()
    const remove = installPushNavigation(navigate)
    await settle()
    for (const value of refused) shell.emit('pushNotificationActionPerformed', tap(value))
    shell.emit('pushNotificationActionPerformed', { notification: {} })
    expect(navigate).not.toHaveBeenCalled()
    shell.emit('pushNotificationActionPerformed', tap('/orders'))
    expect(navigate).toHaveBeenCalledExactlyOnceWith('/orders')
    remove()
    await settle()
    expect(shell.listening('pushNotificationActionPerformed')).toBe(0)
  })
  it('opens the tap that launched the app', async () => {
    fakePushShell({ launchHref: '/orders?id=1' })
    const navigate = vi.fn()
    installPushNavigation(navigate)
    await settle()
    expect(navigate).toHaveBeenCalledExactlyOnceWith('/orders?id=1')
  })
  it.each(['before', 'after'])('opens one tap once (the event comes %s the launch answer)', async order => {
    const shell = fakePushShell({ launchHref: '/orders' })
    let answerLaunch = () => undefined as void
    if (order === 'before') shell.takeLaunchPush.mockImplementationOnce(() => new Promise(resolve => { answerLaunch = () => resolve({ href: '/orders' }) }))
    const navigate = vi.fn()
    installPushNavigation(navigate)
    await settle()
    shell.emit('pushNotificationActionPerformed', tap('/orders'))
    answerLaunch()
    await settle()
    expect(navigate).toHaveBeenCalledOnce()
  })
  it('opens the same page again for a later tap', async () => {
    vi.useFakeTimers()
    const shell = fakePushShell()
    const navigate = vi.fn()
    installPushNavigation(navigate)
    await settle()
    shell.emit('pushNotificationActionPerformed', tap('/orders'))
    vi.advanceTimersByTime(10_000)
    shell.emit('pushNotificationActionPerformed', tap('/orders'))
    expect(navigate).toHaveBeenCalledTimes(2)
  })
  it('installs nothing in a browser', () => {
    const navigate = vi.fn()
    installPushNavigation(navigate)()
    expect(navigate).not.toHaveBeenCalled()
  })
})

describe('withPush', () => {
  it('starts in the app and stops what it started', async () => {
    fakePushShell()
    const stop = vi.fn(), start = vi.fn(() => stop)
    const end = withPush(start)
    await vi.waitFor(() => expect(start).toHaveBeenCalledOnce())
    end()
    expect(stop).toHaveBeenCalledOnce()
  })
  it('starts nothing in a browser, or when it was stopped before the code arrived', async () => {
    const start = vi.fn(() => () => undefined)
    withPush(start)
    fakePushShell()
    withPush(start)()
    await import('./native-push')
    await settle()
    expect(start).not.toHaveBeenCalled()
  })
})
