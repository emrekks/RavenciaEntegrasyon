import { vi } from 'vitest'

export const pushToken = 'AB'.repeat(32)

/** A fake iOS shell with the push methods of native-app.ts: the permission iOS holds, what the person answers, and the events. */
export function fakePushShell({ permission = 'prompt', answer = 'granted', launchHref = null as string | null, register = 'token' as 'token' | 'error' | 'silent' } = {}) {
  const listeners = new Map<string, Set<(event: unknown) => void>>()
  const shell = {
    permission,
    emit: (event: string, data: unknown) => [...listeners.get(event) ?? []].forEach(listener => listener(data)),
    listening: (event: string) => listeners.get(event)?.size ?? 0,
    checkPermissions: vi.fn(async () => ({ receive: shell.permission })),
    // iOS asks once: an answer already given comes back without a question.
    requestPermissions: vi.fn(async () => { if (shell.permission === 'prompt') shell.permission = answer; return { receive: shell.permission } }),
    register: vi.fn(async () => {
      if (register === 'token') shell.emit('registration', { value: pushToken })
      if (register === 'error') shell.emit('registrationError', { error: 'no valid aps-environment entitlement string found' })
    }),
    unregister: vi.fn(async () => undefined),
    setBadge: vi.fn(async (_options: { count: number }) => undefined),
    takeLaunchPush: vi.fn(async () => ({ href: launchHref })),
    pushEnvironment: vi.fn(async () => ({ value: 'PRODUCTION' }))
  }
  const addListener = (event: string, listener: (data: unknown) => void) => {
    const held = listeners.get(event) ?? new Set()
    listeners.set(event, held.add(listener))
    return { remove: async () => { held.delete(listener) } }
  }
  const { checkPermissions, requestPermissions, register: registerPhone, unregister, setBadge, takeLaunchPush, pushEnvironment } = shell
  vi.stubGlobal('Capacitor', {
    Plugins: { PushNotifications: { checkPermissions, requestPermissions, register: registerPhone, unregister, addListener }, RavenciaShell: { setBadge, takeLaunchPush, pushEnvironment } },
    isNativePlatform: () => true
  })
  return shell
}
