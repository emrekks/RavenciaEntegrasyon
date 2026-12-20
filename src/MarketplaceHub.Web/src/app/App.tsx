import { blurNumberInputOnWheel } from '../shared/number-wheel'
import { holdRootMark } from '../shared/root-mark'
import type { ApiAnswer } from '../shared/api/api-answer'
import { memo, Suspense, useCallback, useEffect, useEffectEvent, useLayoutEffect, useMemo, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { BrandSymbol } from '../shared/components/BrandSymbol'
import { BrandWordmark } from '../shared/components/BrandWordmark'
import { createPortal } from 'react-dom'
import { closeAllDismissables, useDismissable } from '../shared/hooks/useDismissable'
import { Link, Navigate, NavLink, Route, Routes, useLocation, useNavigate, useNavigationType } from 'react-router'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { lazyPage } from '../shared/lazy-page'
import { api, ApiRequestError, hubApi, hubPoll, setSessionHold, setUnauthorizedHandler, setWriteTimeoutHandler, trackUserActivity, type Me, type TenantOption } from '../shared/api'
import { Drawer, ErrorBoundary, ErrorBox, UiIcon, UserAvatar, type UiIconName } from '../shared/components'
import { userRoleLabels, type UserRole } from '../features/settings/user-management'
import { RrModal } from '../shared/ui/rr-components'
import { SessionExpiredDialog } from './SessionExpiredDialog'
import { MfaReminder } from './MfaReminder'
import { NewBuildNotice } from './NewBuildNotice'
import { Dashboard, GoogleDriveCallbackPage, SystemSettingsPage, ImportDetailPage, ImportsPage, NewProductPage, ProductDetailPage, ProductsPage, PromotionsPage, IntegrationDetailRedirect, IntegrationsPage, MappingPage, OrdersPage, UnreadableOrdersPage, UnreadableReturnsPage, QuestionsPage, ReturnDetailPage, ReturnsPage, ShipmentDetailPage, InvoiceDetailPage, InvoicesPage, JobsPage, ReportsPage } from './route-components'
import { useOperationsRealtime } from './hooks/useOperationsRealtime'
import { usePageEntryReveal } from './hooks/usePageEntryReveal'
import { releaseOrphanedScrollLock, useScrollLock } from '../shared/hooks/useScrollLock'
import { stuckChangeEvent } from '../shared/hooks/useStuckHead'
import { useMediaQuery } from '../shared/hooks/useMediaQuery'
import { appearanceColorCssVariable, appearanceColorTokenOptions, appearanceFontFamilyCss, appearanceFontScale, useAppearanceSettings } from '../features/settings/appearance-settings'
import { readNotificationHistory, registerNotificationActorResolver, registerNotificationConnectionResolver, subscribeNotificationHistory, syncAttentionNotices, syncNewOrderNotices, type AppNotification } from '../shared/notifications'
import { connectionIdentityFromCache } from '../shared/notification-connections'
import { startNotificationCenterSink } from '../shared/notification-center'
import { orderNavigationCount, pendingOrdersQuery } from '../shared/order-navigation-count'
import { clearPersonalStorage, scopedStorageKey, setStorageScope } from '../shared/storage-scope'
import { clearQuerySnapshot, confirmQuerySnapshotScope, forgetPreviousSession, leaveForAnotherAccount } from '../shared/query-snapshot'
import { questionWaitingSummaryPath } from './questionNavigationSummary'
import { ShellSkeleton, sidebarPinnedSetting } from './PageSkeleton'
import { readVisualThemePreference, switchVisualThemeSmoothly, visualThemeChangeEvent, type VisualTheme } from '../features/settings/visual-theme'
import { readSessionItem, readStoredItem, removeStoredItem, writeSessionItem, writeStoredItem } from '../shared/local-storage'
import { focusOnMount } from '../shared/focus'
import { PanelSelect } from '../shared/PanelSelect'
import { closeTouchTip, installTouchTips } from '../shared/touch-tips'
import { installOverlayScrollLock } from '../shared/overlay-scroll-lock'
import { ToastStackProvider } from '../shared/components/ToastStack'
import { BackgroundRunEndToast } from './BackgroundRunEndToast'
import { followNotificationBell } from './notification-history-placement'
import { RunningWorkButton } from './RunningWorkButton'
import { queryKeys } from '../shared/api/query-keys'
import './bottom-nav.css'
import './topbar-steady.css'
import { phoneShellQuery } from '../shared/phone-shell'
import { shouldResetScroll } from './page-scroll'
import { BackTargetContext, backLabel, type BackTarget } from '../shared/components'
import { BottomDock, DockContext, FullScreenMenu, menuPendingTotal, phoneMenuLayout, useBackNavigation, useDockHostState, useExitPresence, useMenuHistory, useNotificationHistory, type MenuEntry, type MenuGroup } from './BottomDock'
import { menuBadgeRefetchInterval, useMenuBadgeRefresh } from './menu-badge-refresh'
import { pollUnlessRealtime, realtimeBellBackupPollMs } from '../shared/realtime-connection'
import { problemCountsQuery } from '../features/operations/problem-counts'
import { dropBootLook, forgetSessionHint, hasSessionHint, recordReadsFor, rememberBootLook, rememberPageLayout, touchSessionHint } from '../shared/boot'

// Loaded ahead (when the page is idle, or when the pointer reaches the bell) so the first open does not wait for it.
// Once loaded it is rendered directly: through React.lazy even a loaded panel suspends on its first render,
// and React holds a revealed Suspense boundary back ~300 ms, so the first open showed an empty box.
let loadedNotificationPanel: typeof import('./NotificationPanel').NotificationPanel | null = null
const loadNotificationPanel = () => import('./NotificationPanel').then(module => { loadedNotificationPanel = module.NotificationPanel; return module })
const NotificationPanel = lazyPage(() => loadNotificationPanel().then(module => ({ default: module.NotificationPanel })))
// API-GUVENLIK-6: the invitations of other workspaces, loaded only when the signed-in account has one.
const WorkspaceInvitationsPrompt = lazyPage(() => import('./WorkspaceInvitationsPrompt').then(module => ({ default: module.WorkspaceInvitationsPrompt })))

// Callback ref for a PanelSelect wrapper: focuses its trigger once when it appears.
const focusFirstControl = (element: HTMLElement | null) => focusOnMount(element?.querySelector('button') ?? null)

// The open page, kept apart from the shell's own state: opening the bell, the mobile menu or Hızlı Arama, hovering the
// collapsed menu or the header hiding on scroll re-rendered the whole page under it (an İşlem Takibi or Genel Bakış page
// cost 100-220 ms per open on a 4x slowed CPU), so every open stuttered. Only `me` and the address re-render it.
const ShellPages = memo(function ShellPages({ me }: { me: Me }) {
  const location = useLocation()
  return <ToastStackProvider><NewBuildNotice /><BackgroundRunEndToast /><ErrorBoundary resetKey={location.pathname}><Suspense fallback={<DelayedStatus title="Ekran Hazırlanıyor" />}><Routes><Route path="/dashboard" element={<Dashboard />} /><Route path="/products" element={<ProductsPage />} /><Route path="/products/new" element={<NewProductPage />} /><Route path="/products/:id" element={<ProductDetailPage />} /><Route path="/catalog/categories" element={<Navigate to="/mappings/categories" replace />} /><Route path="/catalog/brands" element={<Navigate to="/mappings/categories?view=brands" replace />} /><Route path="/catalog/attributes" element={<Navigate to="/mappings/categories" replace />} /><Route path="/imports" element={<ImportsPage />} /><Route path="/imports/:id" element={<ImportDetailPage />} /><Route path="/integrations" element={<IntegrationsPage />} /><Route path="/integrations/:id" element={<IntegrationDetailRedirect />} /><Route path="/mappings/categories" element={<MappingPage />} /><Route path="/mappings/attributes" element={<Navigate to={{ pathname: '/mappings/categories', search: location.search }} replace />} /><Route path="/mappings/product-matches" element={<Navigate to="/mappings/categories" replace />} /><Route path="/questions" element={<QuestionsPage />} /><Route path="/orders" element={<OrdersPage />} /><Route path="/orders/unreadable" element={<UnreadableOrdersPage />} /><Route path="/orders/:id" element={<Navigate to="/orders" replace />} /><Route path="/returns" element={<ReturnsPage />} /><Route path="/returns/unreadable" element={<UnreadableReturnsPage />} /><Route path="/returns/:id" element={<ReturnDetailPage />} /><Route path="/shipments" element={<Navigate to="/orders?status=SHIPPED" replace />} /><Route path="/shipments/:id" element={<ShipmentDetailPage />} /><Route path="/invoices" element={<InvoicesPage />} /><Route path="/reports" element={<ReportsPage />} /><Route path="/promotions" element={<PromotionsPage />} /><Route path="/invoices/:id" element={<InvoiceDetailPage />} /><Route path="/jobs" element={<JobsPage me={me} />} /><Route path="/settings/security" element={<Navigate to="/settings?tab=auth" replace />} /><Route path="/settings/appearance" element={<Navigate to="/settings?tab=read" replace />} /><Route path="/settings" element={<SystemSettingsPage />} /><Route path="/settings/google-drive-callback" element={<GoogleDriveCallbackPage />} /><Route path="*" element={<Navigate to="/dashboard" replace />} /></Routes></Suspense></ErrorBoundary></ToastStackProvider>
})

function Shell({ me }: { me: Me }) {
  const appearanceSettings = useAppearanceSettings()
  const queryClient = useQueryClient()
  // A notification that names only its connection gets the store name from the connections already loaded.
  useEffect(() => {
    registerNotificationConnectionResolver(connectionId => connectionIdentityFromCache(queryClient, connectionId))
    return () => registerNotificationConnectionResolver(null)
  }, [queryClient])
  // The "Kullanıcı" row of a notification's detail names who did it.
  const actorName = me.displayName || me.email
  useEffect(() => {
    registerNotificationActorResolver(() => actorName || null)
    return () => registerNotificationActorResolver(null)
  }, [actorName])
  // Every notification the bell shows is kept a week in the notification center (İşlem Takibi › Bildirimler); a
  // read-only role only reads, so its bell stays in this browser.
  useEffect(() => me.role?.toUpperCase() === 'READONLY' ? undefined : startNotificationCenterSink(), [me.tenantId, me.id, me.role])
  // Invitations of other workspaces (API-GUVENLIK-6), read when the workspace opens. "Sonra Karar Ver" hides the window in
  // this tab until sign-out (sessionStorage, cleared by clearPersonalStorage); a new tab or a new sign-in asks again.
  const invitations = useQuery({ queryKey: queryKeys.myInvitations(), queryFn: ({ signal }) => hubApi<ApiAnswer<'getAuthInvitations'>>('/auth/invitations', { signal }), staleTime: Infinity, refetchOnWindowFocus: false, retry: false })
  const invitationsLaterKey = scopedStorageKey('rv-invitations-later')
  const [invitationsClosed, setInvitationsClosed] = useState(() => readSessionItem(invitationsLaterKey) === '1')
  const closeInvitations = () => { writeSessionItem(invitationsLaterKey, '1'); setInvitationsClosed(true) }
  const [topbarHidden, setTopbarHidden] = useState(false)
  // html[data-rv-topbar="hidden"] while the bar is slid away: the phone sheets leave a hole in their blur over a shown bar (styles/phone-sheets.css), read from a mark on <html>, not a :has().
  useLayoutEffect(() => topbarHidden ? holdRootMark('data-rv-topbar', 'hidden') : undefined, [topbarHidden])
  // Hide on a scroll down, show on a scroll up - decided once per frame, and only after 12 px in one direction have added up
  // (a direction change starts the count again), so a momentum scroll or the address bar's resize that reports a step back
  // does not flip the bar. At the very top and bottom of the page (rubber band: a scroll position outside the page, or
  // within the bar's height of the top) nothing is decided; the bar is shown within its own height of the top.
  useEffect(() => {
    let last = window.scrollY
    let run = 0
    let frame = 0
    const onScroll = () => {
      if (frame) return
      frame = requestAnimationFrame(() => {
        frame = 0
        // A layer that locks the page (the menu, the notification panel, a window) leaves the bar where it is.
        if (document.body.style.overflow === 'hidden') { last = window.scrollY; return }
        // A sticky head is stuck under the bar (a table's head): the bar stays shown, so nothing under the head changes position while it scrolls.
        if (document.querySelector('[data-stuck]')) { setTopbarHidden(false); last = window.scrollY; run = 0; return }
        const y = window.scrollY
        const max = document.documentElement.scrollHeight - window.innerHeight
        if (y <= 0 || y >= max - 1) { last = Math.min(Math.max(y, 0), Math.max(max, 0)); run = 0; if (y <= 0) setTopbarHidden(false); return }
        const delta = y - last
        last = y
        if (y < 64) { run = 0; setTopbarHidden(false); return }
        if (delta === 0) return
        run = Math.sign(delta) === Math.sign(run) ? run + delta : delta
        if (run >= 12) { setTopbarHidden(true); run = 0 } else if (run <= -12) { setTopbarHidden(false); run = 0 }
      })
    }
    window.addEventListener('scroll', onScroll, { passive: true })
    window.addEventListener(stuckChangeEvent, onScroll)
    return () => { cancelAnimationFrame(frame); window.removeEventListener('scroll', onScroll); window.removeEventListener(stuckChangeEvent, onScroll) }
  }, [])
  const location = useLocation()
  const navigate = useNavigate()
  // Every block of a page plays the page entry (styles/motion.css) once, when it is first on screen.
  const mainRef = useRef<HTMLElement>(null)
  usePageEntryReveal(mainRef, { quietFirstPage: true })
  // Every overlay holds the one counted page lock (shared/hooks/useScrollLock). After a page change, or when the browser
  // brings the tab back from its cache (iPhone browsers kept a stale lock until a reload), a lock style that no overlay
  // holds any more is cleared.
  useEffect(() => { releaseOrphanedScrollLock() }, [location.pathname, location.search])
  // The reads this address makes as it opens are asked for at once on its next load (shared/boot.ts); a layout effect, so it
  // starts before the page's queries send theirs.
  useLayoutEffect(() => recordReadsFor(location.pathname + location.search), [location.pathname, location.search])
  // The page on screen when the tab is reloaded, closed or hidden: its blocks are what the next load's skeleton draws (shared/boot.ts).
  useEffect(() => {
    const keep = () => rememberPageLayout(window.location.pathname + window.location.search, mainRef.current?.querySelector(':scope > .content:not([data-route-skeleton])'), sidebarPinnedSetting())
    const onHidden = () => { if (document.visibilityState === 'hidden') keep() }
    window.addEventListener('pagehide', keep)
    document.addEventListener('visibilitychange', onHidden)
    return () => { window.removeEventListener('pagehide', keep); document.removeEventListener('visibilitychange', onHidden) }
  }, [])
  useEffect(() => {
    const onReturn = () => { if (document.visibilityState === 'visible') releaseOrphanedScrollLock() }
    document.addEventListener('visibilitychange', onReturn)
    window.addEventListener('pageshow', onReturn)
    return () => { document.removeEventListener('visibilitychange', onReturn); window.removeEventListener('pageshow', onReturn) }
  }, [])
  const navigationSummary = useQuery({ queryKey: queryKeys.dashboardBootstrap(), queryFn: ({ signal }) => hubPoll<ApiAnswer<'getDashboardBootstrap'>>('/dashboard/bootstrap', { signal }), staleTime: 30_000, refetchInterval: menuBadgeRefetchInterval, refetchIntervalInBackground: false, refetchOnWindowFocus: true })
  const invoiceWorkspaceSummary = useQuery({ queryKey: queryKeys.invoiceWorkspaceSummary(), queryFn: ({ signal }) => hubPoll<ApiAnswer<'getInvoiceWorkspaceSummary'>>('/invoice-workspace/summary', { signal }), staleTime: 30_000, refetchInterval: menuBadgeRefetchInterval, refetchIntervalInBackground: false, refetchOnWindowFocus: true })
  // The badges also read again when their page just read, and after every mutation (menu-badge-refresh.ts).
  useMenuBadgeRefresh()
  // The menu counts poll only while the tab is on screen, and say they are automatic (hubPoll) so the server does not count
  // them as the person using the panel (otherwise an open tab would never reach the idle sign-out).
  // The same query as the overview's Bekleyen Siparişler card: the badge and the card always say the same number.
  const orderSummary = useQuery(pendingOrdersQuery)
  const problemCounts = useQuery(problemCountsQuery)
  const questionWaitingSummary = useQuery({ queryKey: queryKeys.questions('navigation-waiting'), queryFn: ({ signal }) => hubPoll<{ totalCount: number }>(questionWaitingSummaryPath, { signal }), staleTime: 30_000, refetchInterval: pollUnlessRealtime(60_000), refetchOnWindowFocus: true })
  // Background states for the notification center (reads failing again and again, approvals that ran out of time).
  const attentionNotices = useQuery({ queryKey: queryKeys.jobs('attention'), queryFn: ({ signal }) => hubPoll<ApiAnswer<'getJobsAttention'>>('/jobs/attention', { signal }), staleTime: 60_000, refetchInterval: 300_000, refetchOnWindowFocus: true })
  useEffect(() => { if (Array.isArray(attentionNotices.data)) syncAttentionNotices(attentionNotices.data) }, [attentionNotices.data])
  // New orders the server recorded for the bell (one per store and read); an order change announced in real time looks again.
  // The answer carries a version stamp: an unchanged list comes back 304 without its body (PRF-001). The problem counts and
  // the attention notices keep their own polls: no realtime announcement refreshes them.
  const newOrderNotices = useQuery({ queryKey: queryKeys.newOrderNotices(), queryFn: ({ signal }) => hubPoll<ApiAnswer<'getNotificationsNewOrders'>>('/notifications/new-orders', { signal }), staleTime: 30_000, refetchInterval: pollUnlessRealtime(60_000, realtimeBellBackupPollMs), refetchOnWindowFocus: true })
  useEffect(() => { if (Array.isArray(newOrderNotices.data)) syncNewOrderNotices(newOrderNotices.data) }, [newOrderNotices.data])
  const [sidebarPinned, setSidebarPinned] = useState(() => readStoredItem('ravencia.sidebarPinned') !== 'false')
  const [sidebarHoverExpanded, setSidebarHoverExpanded] = useState(false)
  const [mobileMenuOpen, setMobileMenuOpen] = useState(false)
  const [quickSearchOpen, setQuickSearchOpen] = useState(false)
  // Phones (up to phoneShellMaxWidth, 760 px; 761-768 px is a tablet with the drawer): the dock and the full-screen menu replace the hamburger, the top bar's search and the left drawer.
  const phone = useMediaQuery(phoneShellQuery)
  const dock = useDockHostState(phone)
  const fullMenu = useMenuHistory()
  const fullMenuShown = useExitPresence(fullMenu.open)
  // The list the open page was reached from (shared/components/back-target.tsx): offered as Geri in the task bar and the top bar.
  const [backTarget, setBackTarget] = useState<BackTarget | null>(null)
  const backHost = useMemo(() => ({ target: backTarget, set: setBackTarget }), [backTarget])
  const menuSlotRef = useRef<HTMLButtonElement>(null)
  // Notifications: a dropdown under the bell on wide screens; on a phone a sheet above the dock (an entry of the history).
  const notificationSheet = useNotificationHistory()
  const goBack = useBackNavigation(backTarget)
  // A new page opens at its top (page-scroll.ts): the window is what scrolls on every screen size.
  const navigationType = useNavigationType()
  const scrolledFor = useRef<string | null>(null)
  const pageLocked = (phone && fullMenu.open) || notificationSheet.open
  useEffect(() => {
    if (navigator.userAgent.includes('jsdom')) return
    if (!shouldResetScroll({ pathname: location.pathname, lastPathname: scrolledFor.current, locked: pageLocked, navigationType })) { if (!pageLocked && navigationType === 'POP') scrolledFor.current = location.pathname; return }
    scrolledFor.current = location.pathname
    // Once at once, and again on the next frames: the page lock that just went (the menu) gives the old offset back when it lets go.
    const toTop = () => { window.scrollTo({ top: 0, left: 0, behavior: 'instant' }); mainRef.current?.scrollTo?.({ top: 0, left: 0, behavior: 'instant' }) }
    toTop()
    let frame = requestAnimationFrame(() => { toTop(); frame = requestAnimationFrame(toTop) })
    return () => cancelAnimationFrame(frame)
  }, [location.pathname, pageLocked, navigationType])
  const notificationOpener = useRef<HTMLElement | null>(null)
  const menuWasOpen = useRef(false)
  // Closing the menu (Esc, back button, Kapat) hands the focus back to the Menü slot that opened it.
  useEffect(() => {
    if (menuWasOpen.current && !fullMenu.open && phone) menuSlotRef.current?.focus({ preventScroll: true, focusVisible: false } as FocusOptions)
    menuWasOpen.current = fullMenu.open
  }, [fullMenu.open, phone])
  const [visualTheme, setVisualTheme] = useState<VisualTheme>(readVisualThemePreference)
  const [notifications, setNotifications] = useState<AppNotification[]>(readNotificationHistory)
  const [notificationsOpen, setNotificationsOpen] = useState(false)
  const notificationRef = useRef<HTMLDivElement>(null)
  const notificationHistoryRef = useRef<HTMLDivElement>(null)
  const notificationsShown = phone ? notificationSheet.open : notificationsOpen
  const openNotifications = () => { notificationOpener.current = document.activeElement instanceof HTMLElement ? document.activeElement : null; if (phone) notificationSheet.openSheet(); else setNotificationsOpen(true) }
  const closeNotifications = () => { if (phone) notificationSheet.closeSheet(); else setNotificationsOpen(false) }
  // The sheet: Esc closes it, Tab stays inside it, the focus comes back to what opened it.
  const sheetOpen = phone && notificationSheet.open
  useEffect(() => {
    if (!sheetOpen) return undefined
    notificationHistoryRef.current?.focus({ preventScroll: true })
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') { event.preventDefault(); notificationSheet.closeSheet(); return }
      if (event.key !== 'Tab' || !notificationHistoryRef.current) return
      const items = [...notificationHistoryRef.current.querySelectorAll<HTMLElement>('a[href], button:not([disabled]), input:not([disabled]), [tabindex]:not([tabindex="-1"])')]
      if (!items.length) { event.preventDefault(); return }
      const first = items[0]; const last = items[items.length - 1]
      if (event.shiftKey && (document.activeElement === first || document.activeElement === notificationHistoryRef.current)) { event.preventDefault(); last.focus() }
      else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first.focus() }
    }
    document.addEventListener('keydown', onKey)
    return () => { document.removeEventListener('keydown', onKey); const opener = notificationOpener.current; if (opener?.isConnected) opener.focus({ preventScroll: true }) }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [sheetOpen])
  useEffect(() => { setMobileMenuOpen(false); setQuickSearchOpen(false) }, [location.pathname])
  useEffect(() => {
    const syncVisualTheme = (event: Event) => {
      const nextTheme = (event as CustomEvent<VisualTheme>).detail
      if (nextTheme === 'light' || nextTheme === 'dark') setVisualTheme(nextTheme)
    }
    window.addEventListener(visualThemeChangeEvent, syncVisualTheme)
    return () => window.removeEventListener(visualThemeChangeEvent, syncVisualTheme)
  }, [])
  useEffect(() => {
    const unsubscribe = subscribeNotificationHistory(() => setNotifications(readNotificationHistory()))
    return unsubscribe
  }, [])
  useDismissable(notificationsOpen, [notificationRef, notificationHistoryRef], () => setNotificationsOpen(false))
  // Every dropdown, menu and picker closes when the page changes (shared/hooks/useDismissable).
  useEffect(() => { closeAllDismissables('route'); closeTouchTip() }, [location.pathname])
  // On a touch screen every hover-only tip opens on a tap and stays inside the window (shared/touch-tips.ts).
  useEffect(() => installTouchTips(), [])
  useEffect(() => installOverlayScrollLock(), [])
  useEffect(() => {
    const load = () => void loadNotificationPanel()
    if (typeof window.requestIdleCallback === 'function') { const id = window.requestIdleCallback(load, { timeout: 4000 }); return () => window.cancelIdleCallback(id) }
    const timer = window.setTimeout(load, 2000)
    return () => window.clearTimeout(timer)
  }, [])
  // Placed before the browser paints: positioned after painting, the panel first showed at its default spot and jumped.
  // Written on the panel's style, not in state: a re-render per scroll event re-rendered the open page under it.
  useLayoutEffect(() => notificationsOpen ? followNotificationBell(() => notificationRef.current, () => notificationHistoryRef.current) : undefined, [notificationsOpen])
  useEffect(() => {
    const openQuickSearch = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') { event.preventDefault(); setQuickSearchOpen(true) }
    }
    window.addEventListener('keydown', openQuickSearch)
    return () => window.removeEventListener('keydown', openQuickSearch)
  }, [])
  const appearanceColorsKey = JSON.stringify(appearanceSettings.settings.colors)
  // A failed sign-out request (network, expired session) still leaves the workspace.
  async function logout() { try { await api('/logout', { method: 'POST' }) } catch { /* the redirect below leaves anyway */ } finally { clearPersonalStorage(); clearQuerySnapshot(); window.location.replace(`/?signedOut=${Date.now()}`) } }
  // Hover expansion is an overlay state: the layout column stays collapsed so
  // opening and closing the menu does not move the page underneath it.
  const menuCollapsed = !sidebarPinned
  const sidebarHovering = !sidebarPinned && sidebarHoverExpanded
  const applyAppearance = useEffectEvent(() => {
    document.documentElement.style.setProperty('--rv-font-ui', appearanceFontFamilyCss[appearanceSettings.settings.fontFamily])
    document.documentElement.style.setProperty('--rv-font-scale', String(appearanceFontScale[appearanceSettings.settings.fontSize]))
    const applyTheme = () => {
      document.documentElement.dataset.theme = visualTheme
      document.documentElement.dataset.themeMode = visualTheme
      const palette = appearanceSettings.settings.colors[visualTheme]
      appearanceColorTokenOptions.forEach(({ key }) => document.documentElement.style.setProperty(appearanceColorCssVariable(key), palette[key]))
    }
    applyTheme()
    // The next load paints with these from its first frame (index.html's boot script).
    const variables: Record<string, string> = { '--rv-font-ui': appearanceFontFamilyCss[appearanceSettings.settings.fontFamily], '--rv-font-scale': String(appearanceFontScale[appearanceSettings.settings.fontSize]) }
    appearanceColorTokenOptions.forEach(({ key }) => { variables[appearanceColorCssVariable(key)] = appearanceSettings.settings.colors[visualTheme][key] })
    rememberBootLook(visualTheme, variables)
  })
  useLayoutEffect(() => applyAppearance(), [appearanceSettings.settings.fontFamily, appearanceSettings.settings.fontSize, appearanceSettings.settings.themeMode, appearanceColorsKey, visualTheme])
  const pageNames: Record<string, string> = { '/dashboard': 'Genel Bakış', '/products': 'Ürünler', '/products/new': 'Yeni Ürün', '/imports': 'İçe Aktarımlar', '/orders': 'Siparişler', '/orders/unreadable': 'Okunamayan Siparişler', '/returns': 'İadeler', '/returns/unreadable': 'Okunamayan İadeler', '/invoices': 'Faturalar', '/reports': 'Raporlar', '/promotions': 'Promosyon', '/questions': 'Ürün Soruları', '/jobs': 'İşlem Takibi', '/integrations': 'Entegrasyonlar', '/mappings/categories': 'Eşleştirmeler', '/settings': 'Sistem Ayarları', '/settings/appearance': 'Görünüm Ayarları' }
  const pageName = pageNames[location.pathname] ?? (location.pathname.startsWith('/products/') ? 'Ürün Düzenle' : location.pathname.startsWith('/returns/') ? 'İade Detayları' : location.pathname.startsWith('/imports/') ? 'İçe Aktarma Ayrıntıları' : location.pathname.startsWith('/integrations/') ? 'Platform Ayrıntıları' : location.pathname.startsWith('/shipments/') ? 'Gönderi Ayrıntıları' : 'Ravencia')
  const displayName = me.displayName || me.email
  const unreadNotificationCount = notifications.filter(notification => !notification.read).length
  function toggleSidebarPinned() {
    const nextPinned = !sidebarPinned
    setSidebarPinned(nextPinned)
    setSidebarHoverExpanded(false)
    writeStoredItem('ravencia.sidebarPinned', String(nextPinned))
  }
  function handleSidebarMouseEnter() { if (!sidebarPinned) setSidebarHoverExpanded(true) }
  function handleSidebarMouseLeave() { if (!sidebarPinned) setSidebarHoverExpanded(false) }
  const icon = (name: UiIconName) => <span className="nav-icon-slot" aria-hidden="true"><UiIcon className="nav-icon" name={name} size={22} /></span>
  const navigationCounts = navigationSummary.data?.metrics
  const item = (to: string, iconName: UiIconName, label: string, end = false, count?: number, showZeroCount = false, countNoun = 'bildirim', warnWhenPositive = false) => {
    const hasCount = typeof count === 'number' && (count > 0 || showZeroCount)
    const accessibleCount = typeof count === 'number' && count > 999 ? '999 üzeri' : count?.toLocaleString('tr-TR')
    const visibleCount = typeof count === 'number' && count > 999 ? '999' : count?.toLocaleString('tr-TR')
    const accessibleLabel = hasCount ? `${label}, ${accessibleCount} ${countNoun}` : label
    return <NavLink key={to} to={to} end={end} aria-label={accessibleLabel}>{icon(iconName)}<span className="nav-label">{label}</span>{hasCount && <span className={`nav-count${warnWhenPositive && count! > 0 ? ' is-warn' : ''}`} aria-hidden="true" title={`${accessibleCount} ${countNoun}`}>{visibleCount}</span>}</NavLink>
  }
  // The one menu definition: the sidebar, the tablet drawer and the phone's full-screen menu all draw these entries.
  const menuGroups: MenuGroup[] = [
    { label: 'Ana Menü', entries: [
      { to: '/dashboard', icon: 'dashboard', label: 'Genel Bakış', end: true },
      { to: '/products', icon: 'products', label: 'Ürünler' },
      { to: '/orders', icon: 'orders', label: 'Siparişler', count: orderNavigationCount(orderSummary.data), showZero: true, noun: 'bekleyen sipariş' },
      { to: '/returns', icon: 'returns', label: 'İadeler', count: navigationCounts?.pendingReturns, showZero: true, noun: 'bekleyen iade' },
      { to: '/invoices', icon: 'invoice', label: 'Faturalar', count: invoiceWorkspaceSummary.data?.dueSoonCount, showZero: true, noun: 'faturanın süresi yaklaşıyor', warn: true },
      { to: '/questions', icon: 'questions', label: 'Ürün Soruları', count: questionWaitingSummary.data?.totalCount, showZero: true, noun: 'bekleyen soru' },
      { to: '/reports', icon: 'chart', label: 'Raporlar' },
      { to: '/promotions', icon: 'promotion', label: 'Promosyon' },
      { to: '/integrations', icon: 'connect', label: 'Entegrasyonlar' },
      { to: '/mappings/categories', icon: 'layers', label: 'Eşleştirmeler' },
      // The one problem count (unseen open problems): the same number as the Sorun cells, the pill and İşlem Takibi › Sorunlar.
      { to: '/jobs', icon: 'jobs', label: 'İşlem Takibi', count: problemCounts.data?.open, noun: 'görülmemiş sorun', warn: true },
    ] },
  ]
  const settingsEntry: MenuEntry = { to: '/settings', icon: 'settings', label: 'Sistem Ayarları', end: true }
  const entryItem = (entry: MenuEntry) => item(entry.to, entry.icon, entry.label, entry.end, entry.count, entry.showZero, entry.noun, entry.warn)
  const navigation = <>{menuGroups.map(group => <div className="nav-group" key={group.label}>{group.entries.map(entryItem)}</div>)}</>
  // The phone's full-screen menu: the same groups, and the settings page as its own group.
  const phoneMenuGroups: MenuGroup[] = phoneMenuLayout([...menuGroups, { label: 'Sistem', entries: [settingsEntry] }])
  // Hızlı Arama lists every page of the menu, in the menu's order.
  const quickSearchItems: Array<{ to: string; label: string; description: string; icon: UiIconName }> = [
    { to: '/dashboard', label: 'Genel Bakış', description: 'Operasyon merkezini aç', icon: 'dashboard' },
    { to: '/products', label: 'Ürünler', description: 'Kataloğu ve stokları yönet', icon: 'products' },
    { to: '/orders', label: 'Siparişler', description: 'Sipariş akışını incele', icon: 'orders' },
    { to: '/returns', label: 'İadeler', description: 'İade taleplerini incele ve karar ver', icon: 'returns' },
    { to: '/invoices', label: 'Faturalar', description: 'Fatura kesimi, iletimi ve süreleri', icon: 'invoice' },
    { to: '/questions', label: 'Ürün Soruları', description: 'Müşteri sorularını yanıtla', icon: 'questions' },
    { to: '/reports', label: 'Raporlar', description: 'Satış, iade, kargo ve kâr raporları', icon: 'chart' },
    { to: '/promotions', label: 'Promosyon', description: 'Komisyon tarifesi, Plus, Avantajlı Ürün ve Flash kârlılığı', icon: 'promotion' },
    { to: '/integrations', label: 'Entegrasyonlar', description: 'Platform bağlantılarını yönet', icon: 'connect' },
    { to: '/mappings/categories', label: 'Eşleştirmeler', description: 'Kategori ve özellik eşlemeleri', icon: 'layers' },
    { to: '/jobs', label: 'İşlem Takibi', description: 'Arka plan işleri, loglar ve API sağlığı', icon: 'jobs' },
    { to: '/settings', label: 'Sistem Ayarları', description: 'Güvenlik ve görünüm ayarları', icon: 'settings' },
  ]
  return <BackTargetContext.Provider value={backHost}><DockContext.Provider value={dock.host}><div className={`app-shell stitch-shell ${menuCollapsed ? 'sidebar-collapsed' : ''} ${sidebarHovering ? 'sidebar-hover-expanded' : ''} ${sidebarPinned ? 'sidebar-pinned' : ''}`}>
    <aside aria-label="Ravencia ana menüsü" onMouseEnter={handleSidebarMouseEnter} onMouseLeave={handleSidebarMouseLeave}>
      <div className="sidebar-brand-row"><Link className="sidebar-brand-home" to="/dashboard" aria-label="Genel bakışa git"><span className="stitch-brand-mark" aria-hidden="true"><BrandSymbol /></span><span className="brand wordmark"><strong>Ravencia</strong></span></Link><button type="button" className={`sidebar-pin-toggle ${sidebarPinned ? 'is-pinned' : ''}`} aria-label={sidebarPinned ? 'Menüyü daralt' : 'Menüyü sabitle'} aria-pressed={sidebarPinned} title={sidebarPinned ? 'Menüyü daralt' : 'Menüyü sabitle'} onClick={toggleSidebarPinned}><UiIcon name="pin" size={18} /></button></div>
      <nav aria-label="Ana menü">{navigation}</nav>
      <div className="sidebar-side-bottom"><div className="settings-nav">{entryItem(settingsEntry)}<button type="button" className="logout-link" aria-label="Oturumu Kapat" title="Oturumu Kapat" onClick={() => void logout()}>{icon('logout')}<span className="logout-label">Oturumu Kapat</span></button></div><div className="sidebar-profile"><UserAvatar className="sidebar-avatar" name={displayName} fallback="RA" /><span className="sidebar-profile-copy"><strong>{displayName}</strong></span></div></div>
    </aside>
    <main ref={mainRef}>
      <header className={`rv-topbar${topbarHidden ? ' is-hidden' : ''}`}><div className="rv-topbar-leading"><button className="rv-mobile-menu-toggle rv-icon-button" type="button" aria-label="Ana menüyü aç" aria-expanded={mobileMenuOpen} onClick={() => setMobileMenuOpen(true)}><UiIcon name="menu" size={22} /></button>{phone && backTarget ? <div className="rv-topbar-backbar"><button type="button" className="rv-topbar-back" aria-label={backLabel(backTarget.label)} onClick={goBack}><UiIcon name="arrowLeft" size={18} /><span>{backTarget.label}</span></button><strong className="rv-topbar-back-title">{pageName}</strong></div> : <div className="rv-breadcrumb"><UiIcon name="layers" size={16} /><span>Operasyon Merkezi</span><UiIcon name="chevronRight" size={14} /><strong>{pageName}</strong></div>}</div><div className="rv-topbar-actions"><div ref={notificationRef} className="rv-topbar-notifications"><button type="button" className="rv-topbar-notification-trigger" aria-label="Bildirim geçmişini aç" aria-expanded={notificationsShown} aria-controls="rv-notification-history" onPointerEnter={() => void loadNotificationPanel()} onFocus={() => void loadNotificationPanel()} onClick={() => { if (notificationsShown) closeNotifications(); else openNotifications() }}><UiIcon name="bell" size={18} />{unreadNotificationCount > 0 && <span className="rv-topbar-notification-count" aria-label={`${unreadNotificationCount} okunmamış bildirim`}>{unreadNotificationCount > 99 ? '99+' : unreadNotificationCount}</span>}</button></div><RunningWorkButton onNavigate={href => navigate(href)} /><button type="button" className="rv-topbar-theme" aria-label={visualTheme === 'light' ? 'Koyu temaya geç' : 'Açık temaya geç'} title={visualTheme === 'light' ? 'Koyu temaya geç' : 'Açık temaya geç'} aria-pressed={visualTheme === 'dark'} onClick={() => switchVisualThemeSmoothly(visualTheme === 'light' ? 'dark' : 'light')}><UiIcon name={visualTheme === 'light' ? 'moon' : 'sun'} size={18} /><span>{visualTheme === 'light' ? 'Koyu Tema' : 'Açık Tema'}</span></button><button className="rv-topbar-search rv-topbar-search-icon" type="button" aria-label="Hızlı aramayı aç" aria-keyshortcuts="Control+k Meta+k" onClick={() => setQuickSearchOpen(true)}><UiIcon name="search" size={20} /></button></div></header>
      {notificationsShown && createPortal(<><div className="rv-notification-dim" aria-hidden="true" onClick={phone ? closeNotifications : undefined} /><div ref={notificationHistoryRef} id="rv-notification-history" className="rv-notification-history" role="dialog" aria-modal={phone || undefined} aria-label="Bildirim geçmişi" tabIndex={-1}>{(() => { const Panel = loadedNotificationPanel ?? NotificationPanel; return <Suspense fallback={null}><Panel notifications={notifications} onNavigate={href => { if (phone) notificationSheet.leaveTo(href); else { setNotificationsOpen(false); navigate(href) } }} onCleared={() => setNotifications([])} /></Suspense> })()}</div></>, document.body)}
      {invitations.data?.length && !invitationsClosed ? <Suspense fallback={null}><WorkspaceInvitationsPrompt invitations={invitations.data} onClose={closeInvitations} onSignOut={() => void logout()} /></Suspense> : null}
      {quickSearchOpen && <RrModal title="Hızlı Arama" size="lg" onClose={() => setQuickSearchOpen(false)}><nav className="rv-command-list" aria-label="Hızlı arama sonuçları">{quickSearchItems.map(itemOption => <Link key={itemOption.to} className="rv-command-item" to={itemOption.to} onClick={() => setQuickSearchOpen(false)}><UiIcon name={itemOption.icon} size={20} /><span><strong>{itemOption.label}</strong><small>{itemOption.description}</small></span><UiIcon name="chevronRight" size={16} /></Link>)}</nav></RrModal>}
      <Drawer open={mobileMenuOpen && !phone} className="rv-mobile-drawer" title={<BrandWordmark className="rv-drawer-logo" />} description={null} onClose={() => setMobileMenuOpen(false)}><nav className="rv-mobile-navigation" aria-label="Mobil ana menü">{navigation}<div className="rv-mobile-nav-foot">{entryItem(settingsEntry)}<button type="button" className="rv-mobile-logout" onClick={() => void logout()}>{icon('logout')}<span className="nav-label">Oturumu Kapat</span></button></div></nav></Drawer>
      <MfaReminder me={me} />
      <ShellPages me={me} />
    </main>
    {/* Phone: the dock, its task bar and the full-screen menu (BottomDock.tsx, bottom-nav.css); the sidebar belongs to wider screens. */}
    {phone && fullMenuShown.present && <FullScreenMenu closing={fullMenuShown.closing} groups={phoneMenuGroups} profile={{ name: displayName, role: userRoleLabels[(me.role ?? '').toUpperCase() as UserRole] ?? me.role ?? undefined, email: me.displayName ? me.email : undefined }} onLogout={() => void logout()} onClose={fullMenu.closeMenu} onNavigate={fullMenu.leaveTo} pathname={location.pathname} />}
    <BottomDock menuOpen={phone && fullMenu.open} menuCount={menuPendingTotal(phoneMenuGroups, ['/orders', '/questions'])} slotCounts={{ '/orders': Math.max(0, orderNavigationCount(orderSummary.data) ?? 0), '/questions': Math.max(0, questionWaitingSummary.data?.totalCount ?? 0) }} taskActive={dock.taskActive} hasInfo={dock.hasInfo} setActionsEl={dock.setActionsEl} setStripEl={dock.setStripEl} menuSlotRef={menuSlotRef} onToggleMenu={fullMenu.open ? fullMenu.closeMenu : fullMenu.openMenu} onNavigate={fullMenu.leaveTo} />
    </div></DockContext.Provider></BackTargetContext.Provider>
}

const sessionExpiredNotice = 'Oturumunuzun süresi doldu. Devam etmek için yeniden giriş yapın.'
const isSignedOut = (error: unknown) => error instanceof ApiRequestError && error.status === 401

export function App() {
  const client = useQueryClient()
  // The session is never restored from the reload snapshot (another tab may have signed into another tenant since), so
  // the workspace waits for this answer; restored answers of another tenant or user are dropped before it lands.
  // The person whose workspace is held behind the Oturum Doldu window (D-7); null while the session is fine.
  const heldMe = useRef<Me | null>(null)
  const me = useQuery({ queryKey: queryKeys.me(), queryFn: async ({ signal }) => {
    const current = await api<Me>('/me', { signal })
    // Another tab signed this browser into another account or workspace: nothing is drawn, the page loads afresh.
    const held = heldMe.current
    if (held && (current.id !== held.id || current.tenantId !== held.tenantId)) { leaveForAnotherAccount(client); return new Promise<Me>(() => undefined) }
    confirmQuerySnapshotScope(client, current.tenantId, current.id)
    if (current.state === 'ACTIVE') touchSessionHint(); else forgetSessionHint()
    return current
  }, retry: false })
  // A request heard 401: the session ended while the panel was open. The workspace stays, behind a 'Oturum Doldu' window
  // (scan 25 Nov 2026, D-7): open forms keep what they hold in memory and signing in again there continues the work;
  // it used to give way to the sign-in screen, and every unsaved edit was lost.
  const [expiredMe, setExpiredMe] = useState<Me | null>(null)
  // Held: no request leaves for the API (setSessionHold) until the same person has signed in again.
  const holdWorkspace = useCallback((current: Me) => { heldMe.current ??= current; setSessionHold(true); setExpiredMe(previous => previous ?? current) }, [])
  const resumeWorkspace = useCallback(() => { heldMe.current = null; setSessionHold(false); setExpiredMe(null) }, [])
  // The session read itself heard 401 (a refetch on focus): the same window, held until the person signs in again.
  const sessionReadSignedOut = me.isError && isSignedOut(me.error) && me.data?.state === 'ACTIVE'
  useEffect(() => { if (sessionReadSignedOut && me.data) holdWorkspace(me.data) }, [sessionReadSignedOut, me.data, holdWorkspace])
  useEffect(() => setUnauthorizedHandler(() => {
    const current = client.getQueryData<Me>(queryKeys.me())
    if (!current || current.state !== 'ACTIVE') return
    // Nothing of the ended session stays in, or is written again to, this tab's reload snapshot until the next sign-in, and
    // the next load does not ask for its answers before the sign-in check.
    clearQuerySnapshot()
    forgetSessionHint()
    void client.cancelQueries({ predicate: query => query.queryKey[0] !== 'me' })
    holdWorkspace(current)
  }), [client, holdWorkspace])
  // A write that got no answer in 90 s may still have gone through (WEB-ALTYAPI-11): the screens read what the server
  // holds again; the write itself is never sent again by the panel.
  useEffect(() => setWriteTimeoutHandler(() => { void client.invalidateQueries({ refetchType: 'active' }) }), [client])
  useOperationsRealtime(me.data?.state === 'ACTIVE' && !expiredMe)
  // Key presses, clicks and scrolling mark the person as present; polls made while nobody is (see hubPoll) leave the
  // session's idle clock alone.
  useEffect(() => trackUserActivity(), [])
  useEffect(() => {
    document.addEventListener('wheel', blurNumberInputOnWheel, { capture: true })
    return () => document.removeEventListener('wheel', blurNumberInputOnWheel, { capture: true })
  }, [])
  const authPreview = import.meta.env.DEV ? new URLSearchParams(window.location.search).get('authPreview') : null
  if (authPreview === 'password') return <ChangePassword />
  if (authPreview === 'mfa') return <MfaChallenge />
  // A browser that holds a session asked for this check before its scripts loaded (shared/boot.ts): the shell's frame and the
  // page's blocks stand where they will be while it answers (a splash that gave way to the shell a moment later was a jump).
  if (me.isLoading) return hasSessionHint() ? <ShellSkeleton pathname={window.location.pathname} /> : <DelayedStatus title="Çalışma Alanı Hazırlanıyor" />
  // The session ended under an open workspace (a request, or the session read itself, heard 401): it stays, with the window.
  const resumeMe = expiredMe ?? (sessionReadSignedOut ? me.data ?? null : null)
  // One tree shape with and without the window, so the workspace (and every form in it) is never mounted afresh.
  const workspace = (current: Me, expired: boolean) => <><Shell me={current} />{expired && <SessionExpiredDialog me={current} onResumed={resumeWorkspace} />}</>
  if (resumeMe) return workspace(resumeMe, true)
  // Only "not signed in" asks for the password; a server that is restarting or unreachable shows the error and tries again.
  // A session that is gone leaves nothing of itself for the next reload to show.
  if (me.isError && isSignedOut(me.error)) { clearQuerySnapshot(); forgetSessionHint(); dropBootLook() }
  if (me.isError) return isSignedOut(me.error) ? <Routes><Route path="*" element={<Login />} /></Routes> : <SessionLoadError error={me.error} onRetry={() => void me.refetch()} />
  if (!me.data) return <Status title="Oturum Bilgisi Alınamadı" />
  // Browser-stored notification history and remembered counts belong to this tenant and user only.
  setStorageScope(me.data.tenantId, me.data.id)
  if (me.data.state === 'REVOKED') return <Routes><Route path="*" element={<Login notice={sessionExpiredNotice} />} /></Routes>
  if (me.data.state === 'PASSWORD_CHANGE_REQUIRED') return <ChangePassword />
  if (me.data.state === 'MFA_CHALLENGE') return <MfaChallenge />
  if (me.data.state !== 'ACTIVE') return <LockedSession />
  return workspace(me.data, false)
}

const authPlatforms = [
  { id: 'trendyol', name: 'Trendyol' },
  { id: 'hepsiburada', name: 'Hepsiburada' },
  { id: 'shopify', name: 'Shopify' },
  { id: 'n11', name: 'N11' },
] as const

const authActivity = [
  { id: 'order', platform: 'Trendyol', message: 'Yeni sipariş alındı', time: 'Az önce', tone: 'trendyol' },
  { id: 'stock', platform: 'Hepsiburada', message: 'Stok senkronize edildi', time: '1 dk', tone: 'hepsiburada' },
  { id: 'product', platform: 'Shopify', message: 'Ürün aktarımı tamamlandı', time: '2 dk', tone: 'shopify' },
  { id: 'invoice', platform: 'N11', message: 'Fatura durumu güncellendi', time: '3 dk', tone: 'n11' },
  { id: 'shipment', platform: 'Trendyol', message: 'Kargo etiketi oluşturuldu', time: '5 dk', tone: 'trendyol' },
  { id: 'price', platform: 'Hepsiburada', message: 'Fiyat listesi senkronize edildi', time: '8 dk', tone: 'hepsiburada' },
] as const

// The same query as the phone sign-in rules in styles/responsive.css.
const authFitsOneScreen = '(max-width: 640px) and (min-height: 560px)'

function AuthPageFrame({ ariaLabel, accessLabel, accessMeta, cardTitle, cardDescription, progressStep = 1, children, footerMeta = 'Ravencia Workspace', topAction }: { ariaLabel: string; accessLabel: string; accessMeta: string; cardTitle: string; cardDescription: string; progressStep?: 1 | 2 | 3; children: ReactNode; footerMeta?: string; topAction?: ReactNode }) {
  // Phones where the sign-in screen fits one screen: it holds the page still through the one counted page lock, which
  // is released for sure when the screen goes (iOS Safari kept an html:has(.rv-auth-page) lock after signing in).
  useScrollLock(useMediaQuery(authFitsOneScreen), false, { root: true })
  // The sign-in screens take the saved light or dark theme too, and switch it from their header.
  const [theme, setTheme] = useState<VisualTheme>(readVisualThemePreference)
  useEffect(() => {
    document.documentElement.dataset.theme = theme
    document.documentElement.dataset.themeMode = theme
  }, [theme])
  const switchTheme = () => { const next = theme === 'light' ? 'dark' : 'light'; switchVisualThemeSmoothly(next); setTheme(next) }
  return <main className="rv-auth-page rv-auth-single">
    <div className="rv-auth-atmosphere" aria-hidden="true">
      <span className="auth-aurora auth-aurora-primary" />
      <span className="auth-aurora auth-aurora-accent" />
      <div className="auth-signal-scene">
        <svg className="auth-signal-routes" viewBox="0 0 940 940" preserveAspectRatio="xMidYMid meet">
          <defs><filter id="auth-signal-packet-glow" x="-120%" y="-120%" width="340%" height="340%"><feGaussianBlur stdDeviation="2.5" result="blur" /><feMerge><feMergeNode in="blur" /><feMergeNode in="SourceGraphic" /></feMerge></filter></defs>
          <g className="auth-signal-orbits">
            <ellipse className="auth-signal-orbit auth-signal-orbit-primary" cx="470" cy="470" rx="356" ry="164" />
            <ellipse className="auth-signal-orbit auth-signal-orbit-accent" cx="470" cy="470" rx="356" ry="236" transform="rotate(60 470 470)" />
            <ellipse className="auth-signal-orbit auth-signal-orbit-primary" cx="470" cy="470" rx="356" ry="236" transform="rotate(-60 470 470)" />
          </g>
          <g className="auth-signal-route-lines">
            <path id="auth-route-line-core-left" className="auth-route-line" d="M470 470 C410 445 325 372 88 280" />
            <path id="auth-route-line-core-right" className="auth-route-line" d="M470 470 C540 435 650 375 850 316" />
            <path id="auth-route-line-core-bottom-left" className="auth-route-line" d="M470 470 C405 515 300 605 108 674" />
            <path id="auth-route-line-core-bottom-right" className="auth-route-line" d="M470 470 C545 520 655 618 844 710" />
            <path id="auth-route-line-platform-top" className="auth-route-line auth-route-line-platform" d="M88 280 C300 145 645 145 850 316" />
            <path id="auth-route-line-platform-bottom" className="auth-route-line auth-route-line-platform" d="M108 674 C300 820 645 820 844 710" />
          </g>
          <g filter="url(#auth-signal-packet-glow)">
            <circle className="auth-route-packet auth-route-packet-primary" r="3.25"><animateMotion dur="9.2s" begin="-1.4s" repeatCount="indefinite"><mpath href="#auth-route-line-core-left" /></animateMotion></circle>
            <circle className="auth-route-packet auth-route-packet-accent" r="3"><animateMotion dur="10.8s" begin="-5.2s" repeatCount="indefinite"><mpath href="#auth-route-line-core-right" /></animateMotion></circle>
            <circle className="auth-route-packet auth-route-packet-primary" r="2.75"><animateMotion dur="9.8s" begin="-7.6s" repeatCount="indefinite"><mpath href="#auth-route-line-core-bottom-left" /></animateMotion></circle>
            <circle className="auth-route-packet auth-route-packet-accent" r="3.25"><animateMotion dur="11.6s" begin="-3.1s" repeatCount="indefinite"><mpath href="#auth-route-line-core-bottom-right" /></animateMotion></circle>
            <circle className="auth-route-packet auth-route-packet-platform" r="2.5"><animateMotion dur="14s" begin="-4.8s" repeatCount="indefinite"><mpath href="#auth-route-line-platform-top" /></animateMotion></circle>
            <circle className="auth-route-packet auth-route-packet-platform" r="2.5"><animateMotion dur="15.4s" begin="-9.3s" repeatCount="indefinite"><mpath href="#auth-route-line-platform-bottom" /></animateMotion></circle>
          </g>
        </svg>
        <span className="auth-signal-core" />
        {authPlatforms.map(platform => <span className={`auth-orbit-tag auth-orbit-tag-${platform.id}`} key={platform.id}><i /><b>{platform.name}</b><small>bağlı</small></span>)}
      </div>
    </div>
    <header className="rv-auth-header">
      <div className="rv-auth-header-start"><span className="rv-auth-system-status"><i /> Sistem Hazır</span></div>
      <span className="rv-auth-context"><UiIcon name="layers" /> Operasyon Merkezi</span>
      <button type="button" className="rv-auth-theme" aria-pressed={theme === 'dark'} aria-label={theme === 'light' ? 'Koyu temaya geç' : 'Açık temaya geç'} onClick={switchTheme}><UiIcon name={theme === 'light' ? 'moon' : 'sun'} size={16} /><span>{theme === 'light' ? 'Koyu Tema' : 'Açık Tema'}</span></button>
    </header>
    <section className="rv-auth-stage" aria-label={ariaLabel}>
      <div className="auth-focus-column">
        <div className="rv-auth-hero-brand">
          <BrandSymbol size={256} className="rv-auth-hero-symbol" />
          <BrandWordmark className="rv-auth-hero-wordmark" />
        </div>
        <div className="rv-auth-login-shell">
          <div className="rv-auth-login-top"><span><i /> {accessLabel}</span><span>{accessMeta}</span></div>
          <div className="rv-auth-card">
            <div className="rv-auth-card-glow" aria-hidden="true" />
            {topAction && <div className="rv-auth-card-top-action">{topAction}</div>}
            <header className="rv-auth-login-header"><div><h2>{cardTitle}</h2><span>{cardDescription}</span></div></header>
            <div className={`rv-auth-progress rv-auth-progress-step-${progressStep}`} aria-hidden="true"><span /></div>
            {children}
            <footer className="rv-auth-footer"><span><i /> TLS Şifreli Bağlantı</span><small>{footerMeta}</small></footer>
          </div>
        </div>
      </div>
    </section>
    <div className="auth-notification-center" aria-label="Canlı entegrasyon bildirimleri">
      <div className="auth-notification-label"><UiIcon name="bell" size={17} /><span><strong>Bildirim Merkezi</strong><small><i /> Canlı Akış</small></span></div>
      <div className="auth-notification-viewport"><div className="auth-notification-marquee">{[0, 1].map(copy => <div className="auth-notification-events" key={copy} aria-hidden={copy === 1 ? true : undefined}>{authActivity.map(item => <span className={`auth-notification-event event-${item.tone}`} key={item.id}><i /><b>{item.platform}</b><span>{item.message}</span><time>{item.time}</time></span>)}</div>)}</div></div>
      <span className="auth-notification-count">3 yeni</span>
    </div>
  </main>
}

// A sign-in sent with fetch is not a form post, so Chrome may not offer to save the password; the Credential
// Management API asks it outright. The form is read before it leaves the page; other browsers skip this.
function offerToSavePassword(form: HTMLFormElement) {
  const PasswordCredential = (window as { PasswordCredential?: new (form: HTMLFormElement) => Credential }).PasswordCredential
  if (!PasswordCredential || !navigator.credentials) return
  try { void navigator.credentials.store(new PasswordCredential(form)).catch(() => undefined) } catch { /* nothing to save */ }
}

function Login({ notice }: { notice?: string }) {
  const navigate = useNavigate()
  const location = useLocation()
  const client = useQueryClient()
  const rememberedEmail = readStoredItem('ravencia.rememberedEmail') ?? ''
  const [email, setEmail] = useState(rememberedEmail)
  // "Beni Hatırla" is on unless it was switched off on this device: without it a session ends after 30 idle minutes.
  const [rememberMe, setRememberMe] = useState(readStoredItem('ravencia.rememberMe') !== '0')
  const [showPw, setShowPw] = useState(false)
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(false)
  const [tenantOptions, setTenantOptions] = useState<TenantOption[]>([])
  const [tenantId, setTenantId] = useState('')

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setError('')
    setLoading(true)
    const form = event.currentTarget
    const data = new FormData(form)
    try {
      await api<{ state: string }>('/login', { method: 'POST', body: JSON.stringify({ email: email.trim(), password: data.get('password'), tenantId: tenantId || null, rememberMe }) })
      offerToSavePassword(form)
      const currentUser = await api<Me>('/me')
      if (rememberMe) { writeStoredItem('ravencia.rememberedEmail', email.trim()); removeStoredItem('ravencia.rememberMe') }
      else { removeStoredItem('ravencia.rememberedEmail'); writeStoredItem('ravencia.rememberMe', '0') }
      // Nothing read under the previous session (perhaps another account or workspace) is shown to this one.
      forgetPreviousSession(client)
      confirmQuerySnapshotScope(client, currentUser.tenantId, currentUser.id)
      client.setQueryData(queryKeys.me(), currentUser)
      if (currentUser.state === 'ACTIVE') touchSessionHint()
      if (location.pathname === '/' || location.pathname === '') navigate('/dashboard', { replace: true })
    } catch (reason) {
      if (reason instanceof ApiRequestError && reason.code === 'TENANT_SELECTION_REQUIRED') { setTenantOptions(reason.tenants ?? []); setError('Bir çalışma alanı seçip girişe devam edin.') }
      else if (reason instanceof ApiRequestError && reason.status === 401) setError('E-posta veya parola hatalı. Art arda başarısız denemelerde bu ağdan giriş bir süre engellenir.')
      else if (reason instanceof ApiRequestError && reason.status === 429) setError('Çok fazla giriş denemesi yapıldı. Bir dakika bekleyip yeniden deneyin.')
      else if (reason instanceof ApiRequestError && reason.status === 400) setError('Güvenlik doğrulaması tamamlanamadı. Sayfayı yenileyip tekrar deneyin.')
      else setError('Giriş servisine ulaşılamadı. Bağlantınızı kontrol edip yeniden deneyin.')
    } finally {
      setLoading(false)
    }
  }

  return <AuthPageFrame ariaLabel="Ravencia operasyon merkezi girişi" accessLabel="Güvenli Erişim" accessMeta="Oturum korumalı" cardTitle="Hesabınıza Giriş Yapın" cardDescription="Ravencia çalışma alanınıza güvenli erişim.">
          <form className="rv-auth-form" onSubmit={submit}>
            {notice && !error && <div className="rv-auth-error" role="status"><i /><span>{notice}</span></div>}
            <div className="rv-auth-field"><label htmlFor="login-email">E-posta Adresi</label><div className="rv-auth-control"><UiIcon name="mail" size={18} /><input id="login-email" name="email" type="email" value={email} onChange={event => setEmail(event.target.value)} required autoComplete="username" placeholder="ornek@ravencia.com" ref={focusOnMount} /></div></div>
            <div className="rv-auth-field"><div className="rv-auth-label-row"><label htmlFor="login-password">Parola</label><button type="button" onClick={() => setError('Parola sıfırlama için sistem yöneticinizle iletişime geçin.')}>Parolamı Unuttum</button></div><div className="rv-auth-control"><UiIcon name="lock" size={18} /><input id="login-password" name="password" type={showPw ? 'text' : 'password'} required autoComplete="current-password" placeholder="Parolanızı girin" /><button type="button" className="rv-auth-password-toggle" aria-label={showPw ? 'Parolayı gizle' : 'Parolayı göster'} onClick={() => setShowPw(value => !value)}><UiIcon name={showPw ? 'eye' : 'eyeOff'} size={18} /></button></div></div>
            {tenantOptions.length > 0 && <div className="rv-auth-field"><label id="login-tenant-label" htmlFor="login-tenant">Çalışma Alanı</label><PanelSelect id="login-tenant" ariaLabelledBy="login-tenant-label" value={tenantId} onChange={setTenantId} placeholder="Çalışma Alanı Seçin" options={tenantOptions.map(option => ({ value: option.id, label: option.displayName }))} /></div>}
            <label className="rv-auth-remember"><input type="checkbox" checked={rememberMe} onChange={event => setRememberMe(event.target.checked)} /><span>Beni Hatırla (30 gün)</span></label>
            {error && <div className="rv-auth-error" role="alert"><i /><span>{error}</span></div>}
            <button className="rv-auth-submit" type="submit" disabled={loading}>{loading ? <><i /> Oturum Doğrulanıyor…</> : <><span>Güvenli Giriş Yap</span><UiIcon name="arrowRight" /></>}</button>
          </form>
  </AuthPageFrame>
}

function ChangePassword() {
  const client = useQueryClient()
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(false)
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setError('')
    setLoading(true)
    const data = new FormData(event.currentTarget)
    if (data.get('next') !== data.get('confirm')) {
      setError('Yeni parola ile tekrarı aynı değil.')
      setLoading(false)
      return
    }
    try {
      await api('/change-password', { method: 'POST', body: JSON.stringify({ currentPassword: data.get('current'), newPassword: data.get('next') }) })
      await client.invalidateQueries({ queryKey: queryKeys.me() })
    } catch (reason) {
      setError(passwordChangeErrorMessage(reason))
    } finally {
      setLoading(false)
    }
  }
  return <AuthPageFrame ariaLabel="Ravencia parola yenileme" accessLabel="Güvenlik Adımı" accessMeta="2 / 3" cardTitle="Yeni Parolanızı Belirleyin" cardDescription="İlk giriş güvenlik adımını tamamlayın." progressStep={2} footerMeta="Parola politikası etkin">
    <form className="rv-auth-form" onSubmit={submit}>
      <div className="rv-auth-field"><label htmlFor="current-password">Geçerli Parola</label><div className="rv-auth-control"><UiIcon name="lock" /><input id="current-password" name="current" type="password" autoComplete="current-password" required ref={focusOnMount} placeholder="Geçerli parolanız" /></div></div>
      <div className="rv-auth-field"><label htmlFor="new-password">Yeni Parola</label><div className="rv-auth-control"><UiIcon name="lock" /><input id="new-password" name="next" type="password" autoComplete="new-password" minLength={15} maxLength={64} required placeholder="En az 15 karakter" /></div><small className="rv-auth-hint">15–64 karakter; büyük ve küçük harf, rakam ve simge içeren, yaygın kelimelerden, adınızdan ve e-postanızdan oluşmayan bir parola kullanın.</small></div>
      <div className="rv-auth-field"><label htmlFor="confirm-password">Yeni Parola (Tekrar)</label><div className="rv-auth-control"><UiIcon name="lock" /><input id="confirm-password" name="confirm" type="password" autoComplete="new-password" minLength={15} maxLength={64} required placeholder="Yeni parolayı tekrar girin" /></div></div>
      {error && <div className="rv-auth-error" role="alert"><i /><span>{error}</span></div>}
      <button className="rv-auth-submit" type="submit" disabled={loading}>{loading ? <><i /> Parola Güncelleniyor…</> : <><span>Parolayı Güncelle</span><UiIcon name="arrowRight" /></>}</button>
    </form>
  </AuthPageFrame>
}

// The server's reason, said plainly (W30): a wrong current password, a new password the rules refuse, too many tries.
function passwordChangeErrorMessage(reason: unknown) {
  if (!(reason instanceof ApiRequestError)) return 'Parola değiştirilemedi. Bağlantınızı kontrol edip yeniden deneyin.'
  if (reason.code === 'CURRENT_PASSWORD_INVALID') return 'Mevcut parola doğrulanamadı. Art arda hatalı denemelerde bu ağdan giriş bir süre engellenir.'
  if (reason.status === 429) return 'Çok fazla deneme yapıldı. Bir dakika bekleyip yeniden deneyin.'
  if (reason.code === 'PASSWORD_POLICY_FAILED' || reason.code === 'PASSWORD_CHANGE_FAILED') return reason.message
  return reason.message || 'Parola değiştirilemedi.'
}

function mfaChallengeErrorMessage(reason: unknown, mode: 'code' | 'recovery') {
  if (reason instanceof ApiRequestError && reason.code === 'MFA_ATTEMPTS_EXCEEDED') return 'Çok fazla hatalı kod girildi; güvenliğiniz için oturum kapatıldı. Giriş ekranına dönüp yeniden giriş yapın.'
  if (reason instanceof ApiRequestError && reason.status === 429) return 'Çok fazla deneme yapıldı. Bir dakika bekleyip yeniden deneyin.'
  if (reason instanceof ApiRequestError && reason.code === 'TENANT_NOT_AVAILABLE') return 'Bu hesap için aktif bir çalışma alanı bulunamadı.'
  if (reason instanceof ApiRequestError && reason.status >= 500) return 'Doğrulama servisine ulaşılamadı. Kısa süre sonra yeniden deneyin.'
  if (!(reason instanceof ApiRequestError)) return 'Doğrulama servisine ulaşılamadı. Bağlantınızı kontrol edip yeniden deneyin.'
  return mode === 'code' ? 'Doğrulama kodu geçersiz veya süresi dolmuş.' : 'Kurtarma kodu geçersiz veya daha önce kullanılmış.'
}

function MfaChallenge() {
  const client = useQueryClient()
  const [mode, setMode] = useState<'code' | 'recovery'>('code')
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(false)
  const [leaving, setLeaving] = useState(false)
  // An account with several workspaces learns their names only after the second factor (G8): the server then answers
  // TENANT_SELECTION_REQUIRED and the next request names the workspace instead of sending a code again.
  const [tenantOptions, setTenantOptions] = useState<TenantOption[]>([])
  const [tenantId, setTenantId] = useState('')
  const choosingTenant = tenantOptions.length > 0
  async function backToLogin() {
    setLeaving(true)
    try { await api('/logout', { method: 'POST' }) } catch { /* the redirect below leaves anyway */ } finally { clearPersonalStorage(); clearQuerySnapshot(); window.location.replace(`/?signedOut=${Date.now()}`) }
  }
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setError('')
    setLoading(true)
    const data = new FormData(event.currentTarget)
    try {
      const body = choosingTenant
        ? { code: null, recoveryCode: null, tenantId: tenantId || null }
        : { code: mode === 'code' ? data.get('code') : null, recoveryCode: mode === 'recovery' ? data.get('recovery') : null }
      await api('/mfa/challenge', { method: 'POST', body: JSON.stringify(body) })
      await client.invalidateQueries({ queryKey: queryKeys.me() })
    } catch (reason) {
      if (reason instanceof ApiRequestError && reason.code === 'TENANT_SELECTION_REQUIRED') { setTenantOptions(reason.tenants ?? []); setError(choosingTenant ? 'Listeden bir çalışma alanı seçin.' : '') }
      else setError(mfaChallengeErrorMessage(reason, mode))
    } finally {
      setLoading(false)
    }
  }
  return <AuthPageFrame ariaLabel="Ravencia iki adımlı doğrulama" accessLabel="Kimlik Doğrulama" accessMeta="3 / 3" cardTitle="Erişiminizi Doğrulayın" cardDescription={mode === 'code' ? 'Authenticator uygulamanızdaki 6 haneli kodu girin.' : 'Tek kullanımlık kurtarma kodlarınızdan birini girin.'} progressStep={3} footerMeta="Doğrulama koruması etkin" topAction={<button type="button" className="rv-auth-back" onClick={() => void backToLogin()} disabled={leaving}><UiIcon name="arrowLeft" size={16} />{leaving ? 'Giriş Ekranına Dönülüyor…' : 'Giriş Ekranına Dön'}</button>}>
    {!choosingTenant && <div className="rv-auth-choice" role="tablist" aria-label="Doğrulama yöntemi"><button type="button" role="tab" aria-selected={mode === 'code'} className={mode === 'code' ? 'is-active' : ''} onClick={() => { setMode('code'); setError('') }}>Authenticator Kodu</button><button type="button" role="tab" aria-selected={mode === 'recovery'} className={mode === 'recovery' ? 'is-active' : ''} onClick={() => { setMode('recovery'); setError('') }}>Kurtarma Kodu</button></div>}
    <form className="rv-auth-form rv-auth-mfa-form" onSubmit={submit}>
      {choosingTenant ? <div className="rv-auth-field"><label id="mfa-tenant-label" htmlFor="mfa-tenant">Çalışma Alanı</label><div ref={focusFirstControl}><PanelSelect id="mfa-tenant" ariaLabelledBy="mfa-tenant-label" value={tenantId} onChange={setTenantId} placeholder="Çalışma Alanı Seçin" options={tenantOptions.map(option => ({ value: option.id, label: option.displayName }))} /></div></div> : mode === 'code' ? <div className="rv-auth-field"><label htmlFor="mfa-code">6 Haneli Doğrulama Kodu</label><div className="rv-auth-control"><UiIcon name="shield" /><input id="mfa-code" name="code" inputMode="numeric" autoComplete="one-time-code" pattern="[0-9]{6}" minLength={6} maxLength={6} required ref={focusOnMount} placeholder="000000" /></div></div> : <div className="rv-auth-field"><label htmlFor="mfa-recovery">Kurtarma Kodu</label><div className="rv-auth-control"><UiIcon name="lock" /><input id="mfa-recovery" name="recovery" autoComplete="off" required ref={focusOnMount} placeholder="Kurtarma kodunu girin" /></div></div>}
      {error && <div className="rv-auth-error" role="alert"><i /><span>{error}</span></div>}
      <button className="rv-auth-submit" type="submit" disabled={loading}>{loading ? <><i /> Doğrulanıyor…</> : <><span>{choosingTenant ? 'Çalışma Alanına Gir' : 'Erişimi Doğrula'}</span><UiIcon name="arrowRight" /></>}</button>
    </form>
  </AuthPageFrame>
}

// The session is neither active nor waiting for a sign-in step: the way out is a fresh sign-in.
function LockedSession() {
  const [leaving, setLeaving] = useState(false)
  async function backToLogin() {
    setLeaving(true)
    try { await api('/logout', { method: 'POST' }) } catch { /* the redirect below leaves anyway */ } finally { clearPersonalStorage(); clearQuerySnapshot(); window.location.replace(`/?signedOut=${Date.now()}`) }
  }
  return <Status title="Oturum Kilitli" detail="Bu oturumla devam edilemiyor. Giriş ekranına dönüp yeniden giriş yapın." action={<button type="button" className="rv-button rv-button-primary rv-button-md" onClick={() => void backToLogin()} disabled={leaving}>{leaving ? 'Giriş Ekranına Dönülüyor…' : 'Giriş Ekranına Dön'}</button>} />
}

// The session could not be read for another reason (server restarting during a deploy, network): no password prompt.
function SessionLoadError({ error, onRetry }: { error: unknown; onRetry: () => void }) {
  return <div className="rv-splash-screen">
    <div className="rv-splash-card">
      <div className="rv-splash-brand" aria-label="Ravencia"><BrandSymbol className="rv-splash-symbol" /><BrandWordmark className="rv-splash-wordmark" alt="Ravencia MarketplaceHub" /></div>
      <ErrorBox error={error} onRetry={onRetry} />
    </div>
  </div>
}

function Status({ title, detail, action }: { title: string; detail?: string; action?: ReactNode }) {
  return (
    <div className="rv-splash-screen" role="status" aria-live="polite">
      <div className="rv-splash-card">
        <div className="rv-splash-brand" aria-label="Ravencia"><BrandSymbol className="rv-splash-symbol" /><BrandWordmark className="rv-splash-wordmark" alt="Ravencia MarketplaceHub" /></div>
        <div className="rv-splash-copy"><span className="rv-splash-kicker">OPERASYON MERKEZİ</span><h1>{title}</h1><p>{detail ?? 'Çalışma alanınız hazırlanıyor.'}</p></div>
        <div className="rv-splash-loading-bar" aria-hidden="true"><span className="rv-splash-loading-progress" /></div>
        <div className="rv-splash-skeleton" aria-hidden="true">
          <div className="rv-splash-skeleton-heading"><span className="rv-splash-skeleton-line line-wide" /><span className="rv-splash-skeleton-line line-short" /></div>
          <div className="rv-splash-skeleton-grid">
            <div className="rv-splash-skeleton-card"><span className="rv-splash-skeleton-media" /><span className="rv-splash-skeleton-line line-wide" /><span className="rv-splash-skeleton-line line-short" /></div>
            <div className="rv-splash-skeleton-card"><span className="rv-splash-skeleton-media" /><span className="rv-splash-skeleton-line line-medium" /><span className="rv-splash-skeleton-line line-short" /></div>
            <div className="rv-splash-skeleton-card is-wide"><span className="rv-splash-skeleton-media" /><span className="rv-splash-skeleton-line line-wide" /><span className="rv-splash-skeleton-line line-medium" /></div>
          </div>
        </div>
        {action ? <div className="rv-splash-action">{action}</div> : <small className="rv-splash-detail">Güvenli bağlantı kuruluyor</small>}
      </div>
    </div>
  )
}

function DelayedStatus({ title, detail, delayMs = 450 }: { title: string; detail?: string; delayMs?: number }) {
  const [visible, setVisible] = useState(false)
  useEffect(() => {
    const timer = window.setTimeout(() => setVisible(true), delayMs)
    return () => window.clearTimeout(timer)
  }, [delayMs])
  return <div className={`rv-loading-deferred${visible ? ' is-visible' : ''}`} aria-hidden={!visible}><Status title={title} detail={detail} /></div>
}
