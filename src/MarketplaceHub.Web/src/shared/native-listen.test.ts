import { afterEach, describe, expect, it, vi } from 'vitest'
import { nativeHas, nativeListen } from './native-app'

const method = () => undefined
const pushMethods = ['checkPermissions', 'requestPermissions', 'register', 'unregister', 'addListener']
const shellMethods = ['setBadge', 'takeLaunchPush', 'pushEnvironment']
const having = (names: string[], without?: string) => Object.fromEntries(names.filter(name => name !== without).map(name => [name, method]))
const stubPlugins = (plugins: Record<string, unknown>) => vi.stubGlobal('Capacitor', { Plugins: plugins, isNativePlatform: () => true })

afterEach(() => vi.unstubAllGlobals())

describe('nativeHas("push")', () => {
  it('is true when the plugin and the shell have every method', () => {
    stubPlugins({ PushNotifications: having(pushMethods), RavenciaShell: having(shellMethods) })
    expect(nativeHas('push')).toBe(true)
  })
  it.each([...pushMethods, ...shellMethods])('is false in an app build without %s', missing => {
    stubPlugins({ PushNotifications: having(pushMethods, missing), RavenciaShell: having(shellMethods, missing) })
    expect(nativeHas('push')).toBe(false)
  })
})

describe('nativeListen', () => {
  // The injected bridge answers addListener with the handle itself, @capacitor/core with a promise of it.
  it.each([['at once', <T,>(handle: T) => handle], ['with a promise', <T,>(handle: T) => Promise.resolve(handle)]])('hands events on until it is removed (handle given %s)', async (_when, give) => {
    const listeners = new Set<(event: unknown) => void>()
    const addListener = vi.fn((_event: string, listener: (event: unknown) => void) => {
      listeners.add(listener)
      return give({ remove: async () => { listeners.delete(listener) } })
    })
    stubPlugins({ PushNotifications: { addListener } })
    const heard = vi.fn()
    const remove = await nativeListen<{ value: string }>('PushNotifications', 'registration', heard)
    expect(addListener.mock.calls[0][0]).toBe('registration')
    listeners.forEach(listener => listener({ value: 'ab' }))
    expect(heard).toHaveBeenCalledExactlyOnceWith({ value: 'ab' })
    remove()
    expect(listeners.size).toBe(0)
  })
  it('rejects in a browser and without the plugin', async () => {
    await expect(nativeListen('PushNotifications', 'registration', method)).rejects.toBeInstanceOf(Error)
    stubPlugins({ PushNotifications: {} })
    await expect(nativeListen('PushNotifications', 'registration', method)).rejects.toBeInstanceOf(Error)
    await expect(nativeListen('Nope', 'registration', method)).rejects.toBeInstanceOf(Error)
  })
})
