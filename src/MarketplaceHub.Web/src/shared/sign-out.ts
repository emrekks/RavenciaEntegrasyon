import { api, ApiRequestError } from './api/client'
import { forgetPushDevice, pushDeviceToken, stopPushRegistration } from './native-push-device'
import { clearQuerySnapshot } from './query-snapshot'
import { clearPersonalStorage } from './storage-scope'

const failedParam = 'signOutFailed'
let failedBefore = false
/** True once when this page was opened by a sign-out the server did not answer; the address is cleaned at the first look. */
export function takeSignOutFailure() {
  const failed = failedBefore
  failedBefore = false
  return failed
}
if (typeof window !== 'undefined' && new URLSearchParams(window.location.search).has(failedParam)) {
  failedBefore = true
  window.history.replaceState(window.history.state, '', window.location.pathname)
}

/**
 * The one way out of a session, from the menu and from every sign-in screen. A failed request (network, expired session)
 * still leaves; when the session may be open all the same, the page that comes says so (takeSignOutFailure). In the iOS app it also takes this phone off the notifications: the request names the phone's token, since
 * the server may find no live session to know it by.
 */
export async function signOut(): Promise<void> {
  const deviceToken = pushDeviceToken()
  stopPushRegistration()
  // The server's optional LogoutRequest; without a phone the request has no body.
  const phone = deviceToken ? { body: JSON.stringify({ deviceToken }) } : {}
  let failed = false
  try { await api('/logout', { method: 'POST', ...phone }) } catch (error) { failed = !(error instanceof ApiRequestError && error.status === 401) } finally {
    forgetPushDevice()
    clearPersonalStorage()
    clearQuerySnapshot()
    window.location.replace(`/?${failed ? failedParam : 'signedOut'}=${Date.now()}`)
  }
}
