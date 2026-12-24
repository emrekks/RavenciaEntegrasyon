import { ApiRequestError, hubFile } from './api/client'
import { isNativeApp, nativeCall, nativeHas } from './native-app'
import { saveCancelled, saveFailedMessage, saveFile } from './save-file'

// New windows, links to server files and printing. A browser does all three by itself. The iOS app's web view opens no
// second window: Capacitor hands every new window to the system browser (WebViewDelegationHandler.swift), which has no
// panel session, and window.print() does nothing there.

/** Another site: a new tab in a browser, the system browser in the app. The URL is never logged or stored: it may carry a secret. */
export function openExternal(url: string): void {
  window.open(url, '_blank', 'noopener')
}

/**
 * A panel document behind the session (/api/v1/…/content): a new tab in a browser; in the app it is read with the session
 * and handed to saveFile (the iOS sheet previews and saves it). `fileName` names it when the server gives no name.
 */
export async function openPanelDocument(path: string, fileName: string): Promise<void> {
  if (isNativeApp()) await savePanelDocument(path, fileName)
  else window.open(path, '_blank', 'noopener')
}

/** What hubFile puts before a path itself. */
const apiRoot = '/api/v1'
// The documents being fetched or shared now: a second tap on a slow export would start it, and its share sheet, twice.
const savingPaths = new Set<string>()

async function savePanelDocument(path: string, fallbackName: string, chosenName?: string | null) {
  if (savingPaths.has(path)) return
  savingPaths.add(path)
  try {
    const file = await hubFile(path.startsWith(`${apiRoot}/`) ? path.slice(apiRoot.length) : path)
    await saveFile(file.blob, chosenName || file.fileName || fallbackName)
  } finally { savingPaths.delete(path) }
}

/** Prints the current page: window.print() in a browser, the shell's print sheet in the app. Resolves true when printing was started. */
export async function printPage(): Promise<boolean> {
  if (nativeHas('print')) { await nativeCall('RavenciaShell', 'print'); return true }
  window.print()
  // An app build without the print plugin: the call above did nothing.
  return !isNativeApp()
}

/** Prints a self-contained HTML document (the return label): a popup that prints itself in a browser, the shell's print sheet in the app. Resolves true when printing was started. */
export async function printHtml(html: string): Promise<boolean> {
  if (nativeHas('print')) { await nativeCall('RavenciaShell', 'printHtml', { html }); return true }
  const popup = window.open('', '_blank', 'popup,width=760,height=650')
  if (!popup) return false
  popup.document.write(html)
  popup.document.close()
  popup.focus()
  popup.print()
  return true
}

/**
 * In the app only: one capturing click listener that sends links where they belong. A link to a server file (/api/v1, with or
 * without target or download) is saved; of the target="_blank" links, a panel page opens in place and another site in the
 * system browser. Left alone: a link whose own click handler opens it inside the page (data-opens-in-page), one inside text
 * being edited (RichTextEditor) and any other address under /api/. Returns its remover. In a browser it installs nothing.
 */
export function installNativeLinkHandling(navigate: (path: string) => void): () => void {
  if (!isNativeApp()) return () => undefined
  const follow = (event: MouseEvent) => {
    const link = event.target instanceof Element ? event.target.closest<HTMLAnchorElement>('a[href]') : null
    if (!link || !/^https?:$/.test(link.protocol) || link.hasAttribute('data-opens-in-page') || link.isContentEditable) return
    const path = link.pathname + link.search
    const ownSite = link.origin === window.location.origin
    const serverFile = ownSite && link.pathname.startsWith(`${apiRoot}/`)
    if (!serverFile && (link.target !== '_blank' || ownSite && link.pathname.startsWith('/api/'))) return
    event.preventDefault()
    if (serverFile) void savePanelDocument(path, link.pathname.split('/').pop()!, link.getAttribute('download')).catch(reportNativeFailure)
    else if (ownSite) navigate(path + link.hash)
    else openExternal(link.href)
  }
  // Capturing: some links stop their click from bubbling. On the root element, not the document: a tap that only closes an
  // open menu is swallowed on the document (useDismissable) and must not follow the link under it.
  document.documentElement.addEventListener('click', follow, true)
  return () => document.documentElement.removeEventListener('click', follow, true)
}

export const nativeFailureMessage = 'Belge açılamadı.'

type FailureListener = (message: string) => void
const failureListeners = new Set<FailureListener>()

/** The shell shows what reportNativeFailure tells (app/NativeFailureToast.tsx). Returns the stop. */
export function subscribeNativeFailures(listener: FailureListener): () => void {
  failureListeners.add(listener)
  return () => { failureListeners.delete(listener) }
}

/** Tells the person that a document did not open. Only the panel's own sentences pass: a foreign error's text is English and may hold the address. */
export function reportNativeFailure(reason: unknown): void {
  if (saveCancelled(reason)) return
  const own = reason instanceof ApiRequestError || reason instanceof Error && reason.message === saveFailedMessage
  const message = own ? reason.message : nativeFailureMessage
  failureListeners.forEach(listener => listener(message))
}
