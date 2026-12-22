import { readStoredItem, removeStoredItem, writeStoredItem } from './local-storage'
import { nativeCall, nativeHas } from './native-app'
import { scopedStorageKey } from './storage-scope'

// The part of the phone notifications every start needs: what sign-out must know and do, and the door to the rest
// (native-push.ts), which only the iOS app loads. In a browser nothing here has an effect.

/** This phone's APNs token, kept from before the server is told until notifications are off. Personal (storage-scope.ts). */
const deviceTokenKey = 'rv-push-device'
/** The token the server confirmed for this person. Only this makes the phone "on": a kept token may be unknown there. */
const confirmedTokenKey = 'rv-push-device-confirmed'

// Counts every turning off: a registration still waiting for iOS then must not bring the phone back.
let turnedOffCount = 0
// While the sign-out request waits, a registration that starts meanwhile is held back too.
let signingOut = false

/** Call before waiting: the answer tells whether the phone may still be registered. */
export function registrationGuard(): () => boolean {
  const before = turnedOffCount
  return () => !signingOut && turnedOffCount === before
}

/** This phone's token, confirmed or not; null in a browser. */
export function pushDeviceToken(): string | null {
  return nativeHas('push') ? readStoredItem(deviceTokenKey) : null
}

/** Whether the server has this phone for the signed-in person: only its answer makes that true, a kept token does not. */
export function pushTurnedOn(): boolean {
  const token = pushDeviceToken()
  return token !== null && readStoredItem(scopedStorageKey(confirmedTokenKey)) === token
}

export function keepDeviceToken(token: string): void {
  writeStoredItem(deviceTokenKey, token)
}

export function confirmDeviceToken(token: string): void {
  writeStoredItem(scopedStorageKey(confirmedTokenKey), token)
}

/** Sign-out begins: from here no registration reaches the server. forgetPushDevice ends it. */
export function stopPushRegistration(): void {
  signingOut = true
}

export function forgetDeviceToken(): void {
  removeStoredItem(deviceTokenKey)
  removeStoredItem(scopedStorageKey(confirmedTokenKey))
}

/** Turns this phone off without the server (sign-out names the token in its own request). Nothing is waited for: the calls reach the shell at once. */
export function forgetPushDevice(): void {
  turnedOffCount += 1
  signingOut = false
  if (!nativeHas('push')) return
  forgetDeviceToken()
  const ignore = () => undefined
  nativeCall('PushNotifications', 'unregister').catch(ignore)
  nativeCall('RavenciaShell', 'setBadge', { count: 0 }).catch(ignore)
}

/** Loads native-push.ts and starts a part of it, in the iOS app only. Returns the stop, also for a load still under way. */
export function withPush(start: (push: typeof import('./native-push')) => () => void): () => void {
  if (!nativeHas('push')) return () => undefined
  let stopped = false
  let stop = () => undefined as void
  import('./native-push').then(push => { if (!stopped) stop = start(push) }).catch(() => undefined)
  return () => { stopped = true; stop() }
}
