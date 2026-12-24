import type { ApiAnswer } from './api/api-answer'
import { ApiRequestError, hubApi, hubPoll, isSignedOutProblem } from './api/client'
import type { PushDeviceRequest } from './api/generated/api-types'
import { nativeCall, nativeHas, nativeListen } from './native-app'
import { acceptedMark, confirmMark, dropOtherMark, forgetDeviceToken, forgetPushDevice, keepDeviceToken, pushDeviceToken, pushTurnedOn, registrationGuard } from './native-push-device'

// Phone notifications of the iOS app: @capacitor/push-notifications (permission, APNs token, taps) and the shell's own
// RavenciaShell (badge, the tap that launched the app, the APNs environment). In a browser nothing here has an effect.
// iOS is asked for permission only by enablePush, which only a tap in Ayarlar calls. Loaded in the app only (withPush in
// native-push-device.ts) and with the settings page, so a browser's first load does not carry it.

export type PushPermission = 'unavailable' | 'ask' | 'granted' | 'denied'

const registrationTimeoutMs = 15_000
/** The tap that launched the app may come twice, from the plugin's event and from takeLaunchPush. */
const sameTapMs = 5_000

/** iOS gave no token. Its own reason is English, so the panel says it in its own words. */
export class PushRegistrationError extends Error {
  constructor() { super('Bu telefon bildirimlere kaydedilemedi. Yeniden deneyin.') }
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
    // Refused: the phone is not registered. After any other failure it may be, so sign-out must still name it; an ended
    // session leaves the phone as it was (hubApi has already opened the sign-in window).
    if (reason instanceof ApiRequestError && reason.status >= 400 && reason.status < 500 && !isSignedOutProblem(reason.status, reason.code)) forgetDeviceToken()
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

/** Registers again a phone with a kept token: the token may have changed, another person may be signed in now, or the last answer was lost. */
export function refreshPush(): Promise<void> {
  return refreshing = refresh()
}
let refreshing: Promise<void> | undefined
async function refresh() {
  if (pushDeviceToken() && await pushPermission() === 'granted') await registerPhone()
}

/** Whether this phone is on, once a registration under way (after a changed password, or a return to the app) has ended. */
export async function settledPushTurnedOn(): Promise<boolean> {
  await refreshing?.catch(() => undefined)
  return pushTurnedOn()
}

async function registerPhone() {
  const stillWanted = registrationGuard()
  const token = await apnsToken()
  const environment = await pushEnvironment()
  if (!stillWanted()) return
  // Kept before the request: if its answer is lost, sign-out can still remove the phone.
  keepDeviceToken(token)
  const mark = acceptedMark(token)
  dropOtherMark(mark)
  await hubApi('/notifications/push/device', { method: 'PUT', body: JSON.stringify({ token, environment } satisfies PushDeviceRequest) })
  if (stillWanted()) confirmMark(mark)
}

async function pushEnvironment() {
  return (await nativeCall<{ value: string }>('RavenciaShell', 'pushEnvironment')).value
}

/** The token iOS gives this phone. register() itself answers at once; the token or the failure comes as an event. */
async function apnsToken(): Promise<string> {
  const failed = () => new PushRegistrationError()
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

/** The number a push would carry: the server counts it once for both. */
async function updateBadge() {
  if (!pushTurnedOn()) return
  const { count } = await hubPoll<ApiAnswer<'getNotificationsPushBadge'>>('/notifications/push/badge')
  // Turned off meanwhile: the badge was just cleared.
  if (pushTurnedOn()) await nativeCall('RavenciaShell', 'setBadge', { count })
}

/** While someone is signed in: registers this phone again and sets the badge now and on every return to the app. Returns the stop. */
export function keepPushCurrent(): () => void {
  if (!nativeHas('push')) return () => undefined
  const update = () => {
    if (document.visibilityState !== 'visible') return
    // Nobody asked for these: a failure is left to the next return.
    const ignore = () => undefined
    // In this order: only a phone the server has accepted for this person gets the person's number.
    refreshPush().catch(ignore).then(updateBadge).catch(ignore)
  }
  update()
  document.addEventListener('visibilitychange', update)
  return () => document.removeEventListener('visibilitychange', update)
}

/** The panel page a notification names, or null for anything else (another site, a server address, not a path). */
export function pushHref(value: unknown): string | null {
  if (typeof value !== 'string' || value.length > 500 || !/^\/(?!\/)/.test(value) || /[\p{Cc}\\]/u.test(value)) return null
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
