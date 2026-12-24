import './styles/layer-order.css'
import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { createBrowserRouter, RouterProvider } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { App } from './app/App'
import { ErrorBoundary } from './shared/components/ErrorBoundary'
import './app.css'
import responsiveStylesheet from './styles/responsive.css?url'
import phoneSpacingStylesheet from './styles/phone-spacing.css?url'
import phoneSheetsStylesheet from './styles/phone-sheets.css?url'
import tabletOpsStylesheet from './styles/tablet-ops.css?url'
import tabletCatalogStylesheet from './styles/tablet-catalog.css?url'
import { installScrollbarVisibility } from './shared/scrollbar-visibility'
import { reloadIfBuildReplaced } from './shared/lazy-page'
import { ApiRequestError } from './shared/api'
import { installSheetSwipeClose } from './shared/sheet-swipe'
import { persistQuerySnapshot, restoreQuerySnapshot } from './shared/query-snapshot'
import { hasSessionHint } from './shared/boot'
import { preloadRoute } from './app/route-components'
import { installNativeLinkHandling } from './shared/native-windows'
import { withPush } from './shared/native-push-device'

// A load of an address while this browser holds a session: that screen's code is asked for at once, alongside the sign-in
// check and the page's reads that index.html's boot script already sent (shared/boot.ts), so the shell and the page come
// up together instead of the page ~300 ms after the bar (20 Dec 2026).
if (hasSessionHint()) preloadRoute(window.location.pathname)

// Phone and tablet rules for the main-bundle screens live in their own files, linked for small screens only, so desktop
// never applies them and the main CSS budget stays as it is. The build links them from index.html (vite.config.ts,
// link-screen-stylesheets) so a phone has them before the first paint; the dev server has no such links and gets them
// here. Media queries (the same in vite.config.ts): responsive, phones and tablets; the phone spacing scale (gutter,
// gaps, block padding), phones only; the shell and operations tablet layout and the catalog pages' tablet layout
// (Ürünler, product editor, Eşleştirmeler, Entegrasyonlar, Ayarlar), 761-1024 px only.
if (!document.querySelector('link[data-screen-stylesheet]')) {
  for (const [href, media] of [
    [responsiveStylesheet, '(max-width: 1024px)'],
    [phoneSpacingStylesheet, '(max-width: 760px)'],
    [phoneSheetsStylesheet, '(max-width: 760px)'],
    [tabletOpsStylesheet, '(min-width: 761px) and (max-width: 1024px)'],
    [tabletCatalogStylesheet, '(min-width: 761px) and (max-width: 1024px)'],
  ]) {
    const link = document.createElement('link')
    link.rel = 'stylesheet'
    link.href = href
    link.media = media
    document.head.appendChild(link)
  }
}

// The code of a screen or a window could not be downloaded: load the new build when a deploy replaced this one. The failure itself
// goes on to whoever asked (never event.preventDefault(): the import would then answer with no module), so a short network drop is
// tried again (shared/lazy-page.ts).
window.addEventListener('vite:preloadError', () => void reloadIfBuildReplaced())

installScrollbarVisibility()
installSheetSwipeClose()

// One quick repeat for server and network failures; a client error (4xx) would answer the same way again.
const retryOnce = (failureCount: number, error: unknown) => failureCount < 1 && !(error instanceof ApiRequestError && error.status < 500)
const queryClient = new QueryClient({ defaultOptions: { queries: { retry: retryOnce, staleTime: 60_000, refetchOnWindowFocus: false } } })
// After F5 the last view shows at once from this tab's snapshot while everything on it is asked for again.
restoreQuerySnapshot(queryClient)
persistQuerySnapshot(queryClient)
// A data router (one catch-all route; App keeps its own <Routes>) so screens can hold back in-app navigation while
// they have unsaved edits (useBlocker).
const router = createBrowserRouter([{ path: '*', element: <ErrorBoundary title="Panel Açılamadı"><App /></ErrorBoundary> }])
installNativeLinkHandling(path => void router.navigate(path))
// The shell keeps a tap until this listens for it, so the code may load after the first screen.
withPush(push => push.installPushNavigation(path => void router.navigate(path)))
createRoot(document.getElementById('root')!).render(<StrictMode><QueryClientProvider client={queryClient}><RouterProvider router={router} /></QueryClientProvider></StrictMode>)
