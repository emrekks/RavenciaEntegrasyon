import { api } from './api/client'
import { forgetPushDevice, pushDeviceToken, stopPushRegistration } from './native-push-device'
import { clearQuerySnapshot } from './query-snapshot'
import { clearPersonalStorage } from './storage-scope'

/**
 * The one way out of a session, from the menu and from every sign-in screen. A failed request (network, expired session)
 * still leaves. In the iOS app it also takes this phone off the notifications: the request names the phone's token, since
 * the server may find no live session to know it by.
 */
export async function signOut(): Promise<void> {
  const deviceToken = pushDeviceToken()
  stopPushRegistration()
  // Mirrors the server's optional LogoutRequest (PushContracts.cs); without a phone the request has no body.
  const phone = deviceToken ? { body: JSON.stringify({ deviceToken }) } : {}
  try { await api('/logout', { method: 'POST', ...phone }) } catch { /* the redirect below leaves anyway */ } finally {
    forgetPushDevice()
    clearPersonalStorage()
    clearQuerySnapshot()
    window.location.replace(`/?signedOut=${Date.now()}`)
  }
}
