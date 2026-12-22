import { nativeCall, nativeHas } from './native-app'

// The iOS app's lock: Face ID or the phone's passcode before the panel is seen. The shell draws the lock and keeps the setting,
// per phone; the web only reads and switches it. It is no sign-in: the panel session keeps its own rules.

export type AppLock = {
  /** The phone has Face ID or a passcode to ask for. */
  available: boolean
  enabled: boolean
}

const noLock: AppLock = { available: false, enabled: false }

/** The lock's state on this phone; in a browser or an app build without the lock: { available: false, enabled: false }. */
export async function readAppLock(): Promise<AppLock> {
  return nativeHas('biometric') ? nativeCall<AppLock>('RavenciaShell', 'lockStatus') : noLock
}

/** Switches the lock. Turning it on asks Face ID once; a cancelled prompt resolves with enabled false and no error. */
export async function setAppLock(enabled: boolean): Promise<AppLock> {
  return nativeHas('biometric') ? nativeCall<AppLock>('RavenciaShell', 'setLock', { enabled }) : noLock
}
