import type { ApiAnswer } from './api/api-answer'
import { ApiRequestError, hubApi, hubPoll } from './api/client'
import { readStoredItem, removeStoredItem, writeStoredItem } from './local-storage'
import { nativeCall, nativeHas, nativeListen } from './native-app'

// Phone notifications of the iOS app: @capacitor/push-notifications (permission, APNs token, taps) and the shell's own
// RavenciaShell (badge, the tap that launched the app, the APNs environment). In a browser nothing here has an effect.
// iOS is asked for permission only by enablePush, which only a tap in Ayarlar calls.

export type PushPermission = 'unavailable' | 'ask' | 'granted' | 'denied'

/** Mirrors the server's PushDeviceRequest (PushContracts.cs), the body of PUT push/device and POST push/device/remove. */
type PushDeviceRequest = { token: string; environment: string }

/** This phone's APNs token, kept while its notifications are on. Personal: sign-out removes it (storage-scope.ts). */
const deviceTokenKey = 'rv-push-device'
const registrationTimeoutMs = 15_000
const registrationFailedMessage = 'Bu telefon bildirimlere kaydedilemedi. Yeniden deneyin.'
/** The tap that launched the app may come twice, from the plugin's event and from takeLaunchPush. */
const sameTapMs = 5_000

// Counts every turning off: a registration still waiting for iOS then must not bring the phone back.
let turnedOffCount = 0

/** This phone's token when its notifications are on; null in a browser. */
export function pushDeviceToken(): string | null {
  return nativeHas('push') ? readStoredItem(deviceTokenKey) : null
}

export function pushTurnedOn(): boolean {
  return pushDeviceToken() !== null
}

const permissionOf = ({ receive }: { receive: string }): PushPermission => receive === 'granted' || receive === 'denied' ? receive : 'ask'

/** What iOS allows now, without asking the person. */
export async function pushPermission(): Promise<PushPermission> {
  return nativeHas('push') ? permissionOf(await nativeCall('PushNotifications', 'checkPermissions')) : 'unavailable'
}

/** Asks iOS for permission (once: later calls repeat the first answer) and registers this phone. */
export async function enablePush(): Promise<PushPermission> {
  if (!nativeHas('push')) return 'unavailable'
  const permission = permissionOf(await nativeCall('PushNotifications', 'requestPermissions'))
  if (permission !== 'granted') return permission
  try { await registerPhone() } catch (reason) {
    // Refused: the phone is not registered. After any other failure it may be, so sign-out must still name it.
    if (reason instanceof ApiRequestError && reason.status >= 400 && reason.status < 500) removeStoredItem(deviceTokenKey)
    throw reason
  }
  return 'granted'
}

/** Takes this phone off the server's list, then off APNs. When the server does not answer, the phone stays on. */
export async function disablePush(): Promise<void> {
  if (!nativeHas('push')) return
  const token = pushDeviceToken()
  if (token) await hubApi('/notifications/push/device/remove', { method: 'POST', body: JSON.stringify({ token, environment: await pushEnvironment() } satisfies PushDeviceRequest) })
  forgetPushDevice()
}

/** Turns this phone off without the server (sign-out names the token in its own request). Nothing is waited for: the calls reach the shell at once. */
export function forgetPushDevice(): void {
  if (!nativeHas('push')) return
  turnedOffCount += 1
  removeStoredItem(deviceTokenKey)
  const ignore = () => undefined
  nativeCall('PushNotifications', 'unregister').catch(ignore)
  nativeCall('RavenciaShell', 'setBadge', { count: 0 }).catch(ignore)
}

/** Registers a phone that was turned on again: its token may have changed, and another person may be signed in now. */
export async function refreshPush(): Promise<void> {
  if (pushTurnedOn() && await pushPermission() === 'granted') await registerPhone()
}

async function registerPhone() {
  const turnedOffBefore = turnedOffCount
  const token = await apnsToken()
  const environment = await pushEnvironment()
  if (turnedOffCount !== turnedOffBefore) return
  // Kept before the request: if its answer is lost, sign-out can still remove the phone.
  writeStoredItem(deviceTokenKey, token)
  await hubApi('/notifications/push/device', { method: 'PUT', body: JSON.stringify({ token, environment } satisfies PushDeviceRequest) })
}

async function pushEnvironment() {
  return (await nativeCall<{ value: string }>('RavenciaShell', 'pushEnvironment')).value
}

/** The token iOS gives this phone. register() itself answers at once; the token or the failure comes as an event. */
async function apnsToken(): Promise<string> {
  const failed = () => new Error(registrationFailedMessage)
  let timer: number | undefined
  const listening: Array<Promise<() => void>> = []
  try {
    return await new Promise<string>((resolve, reject) => {
      timer = window.setTimeout(() => reject(failed()), registrationTimeoutMs)
      listening.push(
        nativeListen<{ value: string }>('PushNotifications', 'registration', event => resolve(event.value)),
        nativeListen('PushNotifications', 'registrationError', () => reject(failed()))
      )
      Promise.all(listening).then(() => nativeCall('PushNotifications', 'register')).catch(() => reject(failed()))
    })
  } finally {
    window.clearTimeout(timer)
    listening.forEach(added => added.then(remove => remove(), () => undefined))
  }
}

async function updateBadge() {
  if (!pushTurnedOn()) return
  const { unread } = await hubPoll<ApiAnswer<'getNotificationsSummary'>>('/notifications/summary')
  // Turned off meanwhile: the badge was just cleared.
  if (pushTurnedOn()) await nativeCall('RavenciaShell', 'setBadge', { count: unread })
}

/** While someone is signed in: registers this phone again and sets the badge now and on every return to the app. Returns the stop. */
export function keepPushCurrent(): () => void {
  if (!nativeHas('push')) return () => undefined
  const update = () => {
    if (document.visibilityState !== 'visible') return
    // Nobody asked for these: a failure is left to the next return.
    const ignore = () => undefined
    refreshPush().catch(ignore)
    updateBadge().catch(ignore)
  }
  update()
  document.addEventListener('visibilitychange', update)
  return () => document.removeEventListener('visibilitychange', update)
}

/** The panel page a notification names, or null for anything else (another site, a server address, not a path). */
export function pushHref(value: unknown): string | null {
  if (typeof value !== 'string' || value.length > 500 || !value.startsWith('/') || /[\p{Cc}\\]/u.test(value)) return null
  const { origin, pathname, search, hash } = new URL(value, window.location.origin)
  // Read after the address is resolved: "/x/../api" and "/.//host" are caught too.
  if (origin !== window.location.origin || pathname.startsWith('//') || /^\/api(?:\/|$)/i.test(pathname)) return null
  return pathname + search + hash
}

/** Opens the page of a tapped notification, also of the tap that launched the app. Returns the stop. */
export function installPushNavigation(navigate: (path: string) => void): () => void {
  if (!nativeHas('push')) return () => undefined
  let last = { href: '', at: 0 }
  const open = (value: unknown) => {
    const href = pushHref(value)
    if (!href || href === last.href && Date.now() - last.at < sameTapMs) return
    last = { href, at: Date.now() }
    navigate(href)
  }
  const ignore = () => undefined
  const listening = nativeListen<{ notification?: { data?: { href?: unknown } } }>('PushNotifications', 'pushNotificationActionPerformed', event => open(event.notification?.data?.href))
  listening.catch(ignore)
  nativeCall<{ href: string | null }>('RavenciaShell', 'takeLaunchPush').then(({ href }) => open(href)).catch(ignore)
  return () => { listening.then(remove => remove()).catch(ignore) }
}
