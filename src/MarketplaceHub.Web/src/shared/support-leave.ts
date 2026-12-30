import { api, ApiRequestError } from './api/client'
import { bootReadsKey } from './boot'
import { removeStoredItem } from './local-storage'
import { clearQuerySnapshot } from './query-snapshot'
import { clearScopeStorage } from './storage-scope'
import { announceSessionChange } from './support-view'

// The way into a firm's panel and back (shared/support-view.ts). Both load the page afresh: no answer, unsaved form, or realtime connection
// of one workspace is there when the other one opens.
const ownPanelPath = '/admin'
const firmStartPath = '/dashboard'
const endTimeoutMs = 20_000

/** The server opened the support session: what this tab kept to open faster is his own panel's, and goes. */
export function openFirmPanel() {
  clearQuerySnapshot()
  removeStoredItem(bootReadsKey)
  announceSessionChange()
  window.location.assign(firmStartPath)
}

/** Ends the support session. True: his own session is back (or no support session was open); false: that one is over too. No clear answer is thrown. */
export async function endSupport(): Promise<boolean> {
  try {
    await api('/support/end', { method: 'POST', signal: AbortSignal.timeout(endTimeoutMs) })
    return true
  } catch (error) {
    if (error instanceof ApiRequestError && error.status === 401) return false
    if (error instanceof ApiRequestError && [403, 404, 409].includes(error.status)) return true
    throw error
  }
}

/** Loads the Admin Paneli in place of the firm's page (the sign-in screen when nobody is signed in), with nothing of the firm left in the browser. */
export function loadOwnPanel() {
  clearQuerySnapshot()
  clearScopeStorage()
  removeStoredItem(bootReadsKey)
  announceSessionChange()
  window.location.replace(ownPanelPath)
}
