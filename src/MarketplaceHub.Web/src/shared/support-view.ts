// "Paneline Gir" (support view): the installation's administrator looks at a firm's panel in this browser. The server swaps the session
// cookie, so the whole browser is in the firm's workspace until he returns, and the page is loaded afresh on the way in and on the way
// back: what this module holds never changes under an open page. Of what can be written only the panel's settings pass meanwhile
// (supportSettings; client.ts refuses the rest before it is sent, the server by its own list). The strip and the buttons' lock are in
// app/SupportStrip.tsx, the way out in shared/support-leave.ts.
export type SupportView = { tenantName: string; endsAt: string }

export const supportViewOnlyCode = 'SUPPORT_VIEW_ONLY'
export const supportViewOnlyTitle = 'Mağazanın işini firma yapar; burada yalnız panel ayarlarını değiştirebilirsin.'
// The settings he may change, as the server's list has them (SupportSettings.cs); everything else is the shop's own work.
const supportSettings = new RegExp('^(?:PATCH /connections/[^/]+'
  + '|PUT /connections/[^/]+/(?:active|credential|external-write-group|cost-figures|order-costs|full-stock-reconcile/schedule|sync-policies/(?!ORDER_INVOICE_RECONCILIATION$)[A-Z_]+)'
  + '|POST /connections/[^/]+/test-jobs'
  + '|PUT /settings/(?:appearance|shipping-label|shipping-label-templates))$')
export const isSupportSetting = (method: string, path: string) => supportSettings.test(`${method.toUpperCase()} ${path}`)

/** The data-write of a control that changes a setting (left alone by the strip's lock), or of one that stays the shop's own (closed). */
export const settingWrite = (closed = false) => closed ? true : 'setting'

/** The support session is over (an hour, 15 idle minutes, or ended in another tab): his own session waits behind /auth/support/end. */
export const supportEndedCode = 'SUPPORT_SESSION_ENDED'

const rootMark = 'data-rv-support'
let current: SupportView | null = null
let ownTitle = ''

/** Me.support of the session this page shows: marks <html>, so the layout keeps the strip's room (app/support-view.css), and names the firm in the tab. */
export function setSupportView(view: SupportView | null | undefined) {
  const next = view ?? null
  if (next?.tenantName === current?.tenantName && next?.endsAt === current?.endsAt) return
  if (!current) ownTitle = document.title
  current = next
  document.documentElement.toggleAttribute(rootMark, next !== null)
  document.title = next ? `${next.tenantName} | Ravencia` : ownTitle
}

export const supportView = () => current
/** True while this page shows a firm's panel to the administrator; it stays as it is until the page is left. */
export const inSupportView = () => current !== null

const refusedEvent = 'ravencia:support-view-only'
/** A write was pressed: the strip says why nothing happened, over whatever window is open. */
export const tellViewOnly = () => { window.dispatchEvent(new Event(refusedEvent)) }
export function onViewOnlyTold(listener: () => void) {
  window.addEventListener(refusedEvent, listener)
  return () => window.removeEventListener(refusedEvent, listener)
}

// The browser's tabs share the cookie: the tab that entered or left a firm tells the others at once, which then ask who is signed in.
const channelName = 'rv-session'
export function announceSessionChange() {
  if (typeof BroadcastChannel !== 'function') return
  const channel = new BroadcastChannel(channelName)
  channel.postMessage('changed')
  channel.close()
}
export function onSessionChange(listener: () => void) {
  if (typeof BroadcastChannel !== 'function') return () => undefined
  const channel = new BroadcastChannel(channelName)
  channel.onmessage = listener
  return () => channel.close()
}
