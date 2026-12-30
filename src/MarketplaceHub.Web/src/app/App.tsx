import { blurNumberInputOnWheel } from '../shared/number-wheel'
import { holdRootMark } from '../shared/root-mark'
import type { ApiAnswer } from '../shared/api/api-answer'
import { memo, Suspense, useCallback, useEffect, useEffectEvent, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { BrandSymbol } from '../shared/components/BrandSymbol'
import { BrandWordmark } from '../shared/components/BrandWordmark'
import { createPortal } from 'react-dom'
import { closeAllDismissables, useDismissable } from '../shared/hooks/useDismissable'
import { Link, Navigate, NavLink, Route, Routes, useLocation, useNavigate, useNavigationType } from 'react-router'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { lazyPage } from '../shared/lazy-page'
import { api, ApiRequestError, backgroundPollHeaders, hubApi, hubPoll, setSessionHold, setUnauthorizedHandler, setWriteTimeoutHandler, trackUserActivity, type Me } from '../shared/api'
// The shell imports each shared component from its own file, not from the shared/components barrel: through the barrel the
// first load carried every component it re-exports (the editors' confirm dialog, search input, sticky action bar, cargo
// icons...), whose top-level calls kept them in the bundle. Their stylesheets stay where the barrel put them in the main CSS,
// in the barrel's order, so the built CSS does not change.
import { ErrorBox } from '../shared/components/AsyncState'
import '../shared/components/card-background-icon.css'
import { ErrorBoundary } from '../shared/components/ErrorBoundary'
import '../shared/components/prompt-dialog.css'
import { UiIcon, type UiIconName } from '../shared/components/UiIcon'
import { Drawer } from '../shared/components/dialog-surface'
import '../shared/components/search-input.css'
import '../shared/components/sticky-action-bar.css'
import { UserAvatar } from '../shared/components/UserAvatar'
import { userRoleLabels, type UserRole } from '../features/settings/user-management'
import { RrModal } from '../shared/ui/rr-modal'
import { NewBuildNotice } from './NewBuildNotice'
import { Dashboard, GoogleDriveCallbackPage, SystemSettingsPage, NewProductPage, ProductDetailPage, ProductsPage, PromotionsPage, IntegrationDetailRedirect, IntegrationsPage, MappingPage, OrdersPage, UnreadableOrdersPage, UnreadableReturnsPage, QuestionsPage, ReturnDetailPage, ReturnsPage, ShipmentDetailPage, InvoiceDetailPage, InvoicesPage, JobsPage, ReportsPage } from './route-components'
import { AdminNoticesPage, PlatformPage } from './route-components'
import { useOperationsRealtime } from './hooks/useOperationsRealtime'
import { usePageEntryReveal } from './hooks/usePageEntryReveal'
import { releaseOrphanedScrollLock } from '../shared/hooks/useScrollLock'
import { stuckChangeEvent } from '../shared/hooks/useStuckHead'
import { useMediaQuery } from '../shared/hooks/useMediaQuery'
import { appearanceColorCssVariable, appearanceColorTokenOptions, appearanceFontFamilyCss, appearanceFontScale, useAppearanceSettings } from '../features/settings/appearance-settings'
import {
  readNotificationHistory, registerNotificationActorResolver, registerNotificationConnectionResolver, setInstallationAdministrator, subscribeNotificationHistory, syncAttentionNotices, syncNewOrderNotices, type AppNotification
} from '../shared/notifications'
import { connectionIdentityFromCache } from '../shared/notification-connections'
import { startNotificationCenterSink } from '../shared/notification-center'
import { orderNavigationCount, pendingOrdersQuery } from '../shared/order-navigation-count'
import { scopedStorageKey, setStorageScope } from '../shared/storage-scope'
import { setWorkspaceName } from '../shared/workspace'
import { signOut, takeSignOutFailure } from '../shared/sign-out'
import { withPush } from '../shared/native-push-device'
import { clearQuerySnapshot, confirmQuerySnapshotScope, leaveForAnotherAccount } from '../shared/query-snapshot'
import { questionWaitingSummaryPath } from './questionNavigationSummary'
import { ShellSkeleton, sidebarPinnedSetting } from './PageSkeleton'
import { readVisualThemePreference, switchVisualThemeSmoothly, visualThemeChangeEvent, type VisualTheme } from '../features/settings/visual-theme'
import { readSessionItem, readStoredItem, writeSessionItem, writeStoredItem } from '../shared/local-storage'
import { closeTouchTip, installTouchTips } from '../shared/touch-tips'
import { installOverlayScrollLock } from '../shared/overlay-scroll-lock'
import { ToastStackProvider } from '../shared/components/ToastStack'
import { BackgroundRunEndToast } from './BackgroundRunEndToast'
import { NativeFailureToast } from './NativeFailureToast'
import { followNotificationBell } from './notification-history-placement'
import { RunningWorkButton } from './RunningWorkButton'
import { queryKeys } from '../shared/api/query-keys'
import './bottom-nav.css'
import './topbar-steady.css'
import { phoneShellQuery } from '../shared/phone-shell'
import { shouldResetScroll } from './page-scroll'
import { BackTargetContext, backLabel, type BackTarget } from '../shared/components/back-target'
import { adminColors, adminDock, adminHome, adminMenu, adminNoticesPath, adminNoticesQuery, adminPageNames, adminReturn, isAdminPath, unreadAdminNotices, urgentAdminNotices } from './admin-panel'
import { platformTenantsQuery } from '../features/platform/platform-queries'
import { BottomDock, DockContext, FullScreenMenu, menuPendingTotal, phoneMenuLayout, useBackNavigation, useDockHostState, useExitPresence, useMenuHistory, useNotificationHistory, type MenuEntry, type MenuGroup } from './BottomDock'
import { menuBadgeRefetchInterval, useMenuBadgeRefresh } from './menu-badge-refresh'
import { pollUnlessRealtime, realtimeBellBackupPollMs } from '../shared/realtime-connection'
import { problemCountsQuery } from '../features/operations/problem-counts'
import { inSupportView, onSessionChange, setSupportView, supportEndedCode } from '../shared/support-view'
import './support-view.css'
// Of the two lazy parts below: their places among the shell's styles stay as they were.
import './session-expired.css'
import './mfa-reminder.css'
import { dropBootLook, dropReadsOfOthers, forgetSessionHint, hasSessionHint, landingPath, recordReadsFor, rememberBootLook, touchSessionHint, watchPageLayout } from '../shared/boot'

// Loaded ahead when the page is idle (NotificationPanel.preload() below), so the first open does not wait for it. Always drawn as this
// one element: lazyPage draws a loaded panel directly, and an open panel is never mounted anew by the shell's next render.
const NotificationPanel = lazyPage(() => import('./NotificationPanel').then(module => ({ default: module.NotificationPanel })))
// The same window in the Admin Paneli, with its own notices.
const loadAdminBell = () => import('./AdminNotices')
const AdminNoticePanel = lazyPage(() => loadAdminBell().then(module => ({ default: module.AdminNoticePanel })))
const ReleaseNotesButton = lazyPage(() => loadAdminBell().then(module => ({ default: module.ReleaseNotesButton })))
const ReleaseNotesHost = lazyPage(() => loadAdminBell().then(module => ({ default: module.ReleaseNotesHost })))
// Sürüm Notları stand beside that bell, their code comes with it: a part it can do without, so a failed download leaves the button out and nothing else.
const releaseNotesPart = (part: ReactNode) => <ErrorBoundary fallback={null}><Suspense fallback={null}>{part}</Suspense></ErrorBoundary>
// API-GUVENLIK-6: the invitations of other workspaces, loaded only when the signed-in account has one.
const WorkspaceInvitationsPrompt = lazyPage(() => import('./WorkspaceInvitationsPrompt').then(module => ({ default: module.WorkspaceInvitationsPrompt })))
// The Oturum Doldu window, loaded ahead when the page is idle (below): it opens at once when the session ends.
const SessionExpiredDialog = lazyPage(() => import('./SessionExpiredDialog').then(module => ({ default: module.SessionExpiredDialog })))
// Only an account without an authenticator is reminded of one.
const MfaReminder = lazyPage(() => import('./MfaReminder').then(module => ({ default: module.MfaReminder })))
// The way back from a firm's panel, and the other tabs' wait for it (support view).
const supportLeave = () => import('../shared/support-leave')
const SessionElsewhere = lazyPage(() => import('./SessionElsewhere').then(module => ({ default: module.SessionElsewhere })))
// The strip over a firm's panel (support view): loaded for the administrator who looks at one alone.
const SupportStrip = lazyPage(() => import('./SupportStrip').then(module => ({ default: module.SupportStrip })))
// The sign-in screens (AuthScreens.tsx) come in their own chunk: a browser with a session never shows them. With no session
// hint (shared/boot.ts) a sign-in is the likely answer, so their download starts with the page, alongside the session check.
const loadAuthScreens = () => import('./AuthScreens')
const authWaiting = <DelayedStatus title="Çalışma Alanı Hazırlanıyor" />
const AuthFlow = lazyPage(() => loadAuthScreens().then(module => ({ default: module.AuthFlow })), { waiting: authWaiting })
if (!hasSessionHint()) void AuthFlow.preload()
// Every sign-in step is this one tree, returned from App's root: the frame stays mounted from one step to the next.
const signIn = (step: 'login' | 'password' | 'mfa' | 'invitation', notice?: string) => <Suspense fallback={authWaiting}><AuthFlow step={step} notice={notice} /></Suspense>

const detailParents = [['/products/', 'Ürünler'], ['/returns/', 'İadeler'], ['/shipments/', 'Siparişler'], ['/invoices/', 'Faturalar']] as const

// Sürüm Notları stand in the Admin Paneli alone, where the server answers their list.
const hasReleaseNotes = (me: Me, pathname: string) => Boolean(me.platformAdministrator) && me.twoFactorEnabled !== false && me.hostWorkspace !== false && isAdminPath(pathname)

// The open page, kept apart from the shell's own state: opening the bell, the mobile menu or Hızlı Arama, hovering the
// collapsed menu or the header hiding on scroll re-rendered the whole page under it (an İşlem Takibi or Genel Bakış page
// cost 100-220 ms per open on a 4x slowed CPU), so every open stuttered. Only `me` and the address re-render it.
const ShellPages = memo(function ShellPages({ me }: { me: Me }) {
  const location = useLocation()
  return <ToastStackProvider>{!inSupportView() && <NewBuildNotice />}{hasReleaseNotes(me, location.pathname) && releaseNotesPart(<ReleaseNotesHost />)}<BackgroundRunEndToast /><NativeFailureToast /><ErrorBoundary resetKey={location.pathname}><Suspense fallback={<DelayedStatus title="Ekran Hazırlanıyor" />}><Routes><Route path="/dashboard" element={<Dashboard />} /><Route path="/products" element={<ProductsPage />} /><Route path="/products/new" element={<NewProductPage />} /><Route path="/products/:id" element={<ProductDetailPage />} /><Route path="/catalog/categories" element={<Navigate to="/mappings/categories" replace />} /><Route path="/catalog/brands" element={<Navigate to="/mappings/categories?view=brands" replace />} /><Route path="/catalog/attributes" element={<Navigate to="/mappings/categories" replace />} /><Route path="/integrations" element={<IntegrationsPage />} /><Route path="/integrations/:id" element={<IntegrationDetailRedirect />} /><Route path="/mappings/categories" element={<MappingPage />} /><Route path="/mappings/attributes" element={<Navigate to={{ pathname: '/mappings/categories', search: location.search }} replace />} /><Route path="/mappings/product-matches" element={<Navigate to="/mappings/categories" replace />} /><Route path="/questions" element={<QuestionsPage />} /><Route path="/orders" element={<OrdersPage />} /><Route path="/orders/unreadable" element={<UnreadableOrdersPage />} /><Route path="/orders/:id" element={<Navigate to="/orders" replace />} /><Route path="/returns" element={<ReturnsPage />} /><Route path="/returns/unreadable" element={<UnreadableReturnsPage />} /><Route path="/returns/:id" element={<ReturnDetailPage />} /><Route path="/shipments" element={<Navigate to="/orders?status=SHIPPED" replace />} /><Route path="/shipments/:id" element={<ShipmentDetailPage />} /><Route path="/invoices" element={<InvoicesPage />} /><Route path="/reports" element={<ReportsPage />} /><Route path="/promotions" element={<PromotionsPage />} /><Route path="/invoices/:id" element={<InvoiceDetailPage />} /><Route path="/jobs" element={<JobsPage me={me} />} /><Route path="/settings/security" element={<Navigate to="/settings?tab=auth" replace />} /><Route path="/settings/appearance" element={<Navigate to="/settings?tab=read" replace />} /><Route path="/settings" element={<SystemSettingsPage />} /><Route path="/settings/google-drive-callback" element={<GoogleDriveCallbackPage />} />{me.platformAdministrator && <>
    <Route path="/admin" element={<PlatformPage />} /><Route path="/admin/paketler" element={<PlatformPage />} /><Route path="/admin/sunucu" element={<PlatformPage />} />
    <Route path="/admin/bildirimler" element={<AdminNoticesPage />} /></>}<Route path="*" element={<Navigate to={landingPath} replace />} /></Routes></Suspense></ErrorBoundary></ToastStackProvider>
})

function Shell({ me, held }: { me: Me; held: boolean }) {
  const support = Boolean(me.support)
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
  // read-only role only reads, so its bell stays in this browser; so does the administrator's in a firm's panel (support view).
  useEffect(() => support || me.role?.toUpperCase() === 'READONLY' ? undefined : startNotificationCenterSink(), [me.tenantId, me.id, me.role, support])
  // The iOS app: this phone's notifications and the badge on its icon follow the signed-in person (shared/native-push.ts). Signing
  // in again behind the Oturum Doldu window (held) registers the phone anew: the server knows it by the session.
  // In a firm's panel (support view) the phone stays registered for his own.
  useEffect(() => held || support ? undefined : withPush(push => push.keepPushCurrent()), [me.tenantId, me.id, held, support])
  // Invitations of other workspaces (API-GUVENLIK-6), read when the workspace opens. "Sonra Karar Ver" hides the window in
  // this tab until sign-out (sessionStorage, cleared by clearPersonalStorage); a new tab or a new sign-in asks again.
  const invitations = useQuery({ queryKey: queryKeys.myInvitations(), queryFn: ({ signal }) => hubApi<ApiAnswer<'getAuthInvitations'>>('/auth/invitations', { signal }),
    enabled: !support, staleTime: Infinity, refetchOnWindowFocus: false, retry: false })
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
  // Which of the two panels is open: the account that manages the installation has the Admin Paneli beside its own (app/admin-panel.ts).
  const admin = Boolean(me.platformAdministrator) && isAdminPath(location.pathname)
  const releaseNotes = hasReleaseNotes(me, location.pathname)
  // Every block of a page plays the page entry (styles/motion.css) once, when it is first on screen.
  const mainRef = useRef<HTMLElement>(null)
  usePageEntryReveal(mainRef, { quietFirstPage: true })
  // Every overlay holds the one counted page lock (shared/hooks/useScrollLock). After a page change, or when the browser
  // brings the tab back from its cache (iPhone browsers kept a stale lock until a reload), a lock style that no overlay
  // holds any more is cleared.
  useEffect(() => { releaseOrphanedScrollLock() }, [location.pathname, location.search])
  useLayoutEffect(dropReadsOfOthers, [me.tenantId, me.id])
  // The reads this address makes as it opens are asked for at once on its next load (shared/boot.ts); a layout effect, so it
  // starts before the page's queries send theirs.
  useLayoutEffect(() => recordReadsFor(location.pathname + location.search), [location.pathname, location.search])
  // The blocks of the page on screen, kept a moment after they last changed size: what this address's next load draws as its skeleton (shared/boot.ts).
  useEffect(() => mainRef.current ? watchPageLayout(mainRef.current, sidebarPinnedSetting) : undefined, [])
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
  // The Admin Paneli's notices: its own bell and, in the own panel, the red shield. The server asks for the authenticator, so without it nothing is asked.
  const adminNotices = useQuery({ ...adminNoticesQuery, enabled: Boolean(me.platformAdministrator) && me.twoFactorEnabled !== false }).data
  const urgentNotices = urgentAdminNotices(adminNotices)
  const firms = useQuery({ ...platformTenantsQuery, enabled: admin }).data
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
  const preloadBell = () => void (admin ? AdminNoticePanel : NotificationPanel).preload()
  const openFromBell = (href: string) => { if (phone) notificationSheet.leaveTo(href); else { setNotificationsOpen(false); navigate(href) } }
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
  useEffect(() => { closeAllDismissables('route'); closeTouchTip(true) }, [location.pathname])
  // On a touch screen every hover-only tip opens on a tap and stays inside the window (shared/touch-tips.ts).
  useEffect(() => installTouchTips(), [])
  useEffect(() => installOverlayScrollLock(), [])
  useEffect(() => {
    // Sürüm Notları too: after a deploy the server no longer has this build's chunk, and the button must still open it then.
    // After the bell's panel, not beside it: a failure of that one may load the new build, one of this never does. Only where the button stands.
    const load = () => void SessionExpiredDialog.preload().then(() => NotificationPanel.preload()).then(() => releaseNotes ? loadAdminBell().then(module => module.loadReleaseNotesWindow()) : undefined).catch(() => undefined)
    if (typeof window.requestIdleCallback === 'function') { const id = window.requestIdleCallback(load, { timeout: 4000 }); return () => window.cancelIdleCallback(id) }
    const timer = window.setTimeout(load, 2000)
    return () => window.clearTimeout(timer)
  }, [releaseNotes])
  // Placed before the browser paints: positioned after painting, the panel first showed at its default spot and jumped.
  // Written on the panel's style, not in state: a re-render per scroll event re-rendered the open page under it.
  useLayoutEffect(() => notificationsOpen ? followNotificationBell(() => notificationRef.current, () => notificationHistoryRef.current, 500) : undefined, [notificationsOpen])
  useEffect(() => {
    const openQuickSearch = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault()
        // Over an open window (a form, Oturum Doldu) it stays shut: a page picked there would drop what the window holds.
        if (!document.querySelector('[aria-modal="true"]')) setQuickSearchOpen(true)
      }
    }
    window.addEventListener('keydown', openQuickSearch)
    return () => window.removeEventListener('keydown', openQuickSearch)
  }, [])
  const appearanceColorsKey = JSON.stringify(appearanceSettings.settings.colors)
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
      const palette = admin ? { ...appearanceSettings.settings.colors[visualTheme], ...adminColors[visualTheme] } : appearanceSettings.settings.colors[visualTheme]
      appearanceColorTokenOptions.forEach(({ key }) => document.documentElement.style.setProperty(appearanceColorCssVariable(key), palette[key]))
    }
    applyTheme()
    // The next load paints with these from its first frame (index.html's boot script).
    const variables: Record<string, string> = { '--rv-font-ui': appearanceFontFamilyCss[appearanceSettings.settings.fontFamily], '--rv-font-scale': String(appearanceFontScale[appearanceSettings.settings.fontSize]) }
    appearanceColorTokenOptions.forEach(({ key }) => { variables[appearanceColorCssVariable(key)] = appearanceSettings.settings.colors[visualTheme][key] })
    rememberBootLook(visualTheme, variables)
  })
  useLayoutEffect(() => applyAppearance(), [appearanceSettings.settings.fontFamily, appearanceSettings.settings.fontSize, appearanceSettings.settings.themeMode, appearanceColorsKey, visualTheme, admin])
  const pageNames: Record<string, string> = { '/dashboard': 'Genel Bakış', '/products': 'Ürünler', '/products/new': 'Yeni Ürün', '/orders': 'Siparişler', '/orders/unreadable': 'Okunamayan Siparişler', '/returns': 'İadeler', '/returns/unreadable': 'Okunamayan İadeler', '/invoices': 'Faturalar', '/reports': 'Raporlar', '/promotions': 'Promosyon', '/questions': 'Ürün Soruları', '/jobs': 'İşlem Takibi', '/integrations': 'Entegrasyonlar', '/mappings/categories': 'Eşleştirmeler', '/settings': 'Sistem Ayarları', '/settings/appearance': 'Görünüm Ayarları', ...adminPageNames }
  const pageName = pageNames[location.pathname] ?? (location.pathname.startsWith('/products/') ? 'Ürün Düzenle' : location.pathname.startsWith('/returns/') ? 'İade Detayları' : location.pathname.startsWith('/integrations/') ? 'Platform Ayrıntıları' : location.pathname.startsWith('/shipments/') ? 'Gönderi Ayrıntıları' : location.pathname.startsWith('/invoices/') ? 'Fatura Detayı' : 'Ravencia')
  // A detail page stands under its list in the top bar's path (Faturalar, Fatura Detayı).
  const parentPage = pageNames[location.pathname] ? undefined : detailParents.find(([prefix]) => location.pathname.startsWith(prefix))?.[1]
  const displayName = me.displayName || me.email
  const unreadNotificationCount = admin ? unreadAdminNotices(adminNotices).length : notifications.filter(notification => !notification.read).length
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
  // Only the account that manages the installation has the page (Me.platformAdministrator); no role gives it.
  const systemEntries: MenuEntry[] = admin ? [adminReturn] : me.platformAdministrator ? [{ to: adminHome, icon: 'shield', label: 'Admin Paneli', end: true, count: urgentNotices, noun: 'acil bildirim', warn: true }, settingsEntry] : [settingsEntry]
  const navigation = <>{(admin ? [{ label: 'Admin Paneli', entries: adminMenu(firms?.total) }] : menuGroups).map(group => <div className="nav-group" key={group.label}>{group.entries.map(entryItem)}</div>)}</>
  // The phone's full-screen menu: the same groups, and the settings page as its own group.
  const phoneMenuGroups: MenuGroup[] = phoneMenuLayout([...menuGroups, { label: 'Sistem', entries: systemEntries }])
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
    ...(me.platformAdministrator ? [{ to: adminHome, label: 'Admin Paneli', description: 'Firmalar, paketler ve sunucu', icon: 'shield' as const }] : []),
  ]
  return <BackTargetContext.Provider value={backHost}>
    <DockContext.Provider value={dock.host}><div className={`app-shell stitch-shell ${admin ? 'is-admin ' : ''}${menuCollapsed ? 'sidebar-collapsed' : ''} ${sidebarHovering ? 'sidebar-hover-expanded' : ''} ${sidebarPinned ? 'sidebar-pinned' : ''}`}>
    <aside aria-label={admin ? 'Admin Paneli menüsü' : 'Ravencia ana menüsü'} onMouseEnter={handleSidebarMouseEnter} onMouseLeave={handleSidebarMouseLeave}>
      <div className="sidebar-brand-row"><Link className="sidebar-brand-home" to={admin ? adminHome : '/dashboard'} aria-label={admin ? 'Firmalara git' : 'Genel bakışa git'}><span className="stitch-brand-mark" aria-hidden="true"><BrandSymbol /></span><span className="brand wordmark"><strong>{admin ? 'Admin Paneli' : 'Ravencia'}</strong></span></Link><button type="button" className={`sidebar-pin-toggle ${sidebarPinned ? 'is-pinned' : ''}`} aria-label={sidebarPinned ? 'Menüyü daralt' : 'Menüyü sabitle'} aria-pressed={sidebarPinned} title={sidebarPinned ? 'Menüyü daralt' : 'Menüyü sabitle'} onClick={toggleSidebarPinned}><UiIcon name="pin" size={18} /></button></div>
      <nav aria-label="Ana menü">{navigation}</nav>
      <div className="sidebar-side-bottom"><div className="settings-nav">{systemEntries.map(entryItem)}{!admin && !support && <button type="button" className="logout-link" aria-label="Oturumu Kapat" title="Oturumu Kapat" onClick={() => void signOut()}>{icon('logout')}<span className="logout-label">Oturumu Kapat</span></button>}</div><div className="sidebar-profile"><UserAvatar className="sidebar-avatar" name={displayName} fallback="RA" /><span className="sidebar-profile-copy"><strong>{displayName}</strong></span></div></div>
    </aside>
    <main ref={mainRef}>
      <header className={`rv-topbar${topbarHidden ? ' is-hidden' : ''}`}><div className="rv-topbar-leading"><button className="rv-mobile-menu-toggle rv-icon-button" type="button" aria-label="Ana menüyü aç" aria-expanded={mobileMenuOpen} onClick={() => setMobileMenuOpen(true)}><UiIcon name="menu" size={22} /></button>{phone && backTarget ? <div className="rv-topbar-backbar"><button type="button" className="rv-topbar-back" aria-label={backLabel(backTarget.label)} onClick={goBack}><UiIcon name="arrowLeft" size={18} /><span>{backTarget.label}</span></button><strong className="rv-topbar-back-title">{pageName}</strong></div> : <div className="rv-breadcrumb"><UiIcon name={admin ? 'shield' : 'layers'} size={16} />{admin ? <span>Admin Paneli</span> : <WorkspaceName me={me} />}<UiIcon name="chevronRight" size={14} />{parentPage && <><span>{parentPage}</span><span aria-hidden="true"><UiIcon name="chevronRight" size={14} /></span></>}<strong>{pageName}</strong></div>}</div>
        <div className="rv-topbar-actions">
          {!admin && urgentNotices > 0 && <Link className="rv-topbar-notification-trigger rv-topbar-alarm" to={adminNoticesPath} aria-label={`Admin Paneli, ${urgentNotices} acil bildirim`}
            title="Admin Paneli’nde acil bildirim var"><UiIcon name="shield" size={18} /><span className="rv-topbar-notification-count" aria-hidden="true">{urgentNotices > 99 ? '99+' : urgentNotices}</span></Link>}
          <div ref={notificationRef} className="rv-topbar-notifications"><button type="button" className="rv-topbar-notification-trigger" aria-label="Bildirim geçmişini aç" aria-expanded={notificationsShown} aria-controls="rv-notification-history" onPointerEnter={preloadBell} onFocus={preloadBell} onClick={() => { if (notificationsShown) closeNotifications(); else openNotifications() }}><UiIcon name="bell" size={18} />{unreadNotificationCount > 0 && <span className="rv-topbar-notification-count" aria-label={`${unreadNotificationCount} okunmamış bildirim`}>{unreadNotificationCount > 99 ? '99+' : unreadNotificationCount}</span>}</button></div>
          {releaseNotes && releaseNotesPart(<ReleaseNotesButton />)}
          {!admin && <RunningWorkButton onNavigate={href => navigate(href)} />}
          <button type="button" className="rv-topbar-theme" aria-label={visualTheme === 'light' ? 'Koyu temaya geç' : 'Açık temaya geç'}
            title={visualTheme === 'light' ? 'Koyu temaya geç' : 'Açık temaya geç'} aria-pressed={visualTheme === 'dark'}
            onClick={() => switchVisualThemeSmoothly(visualTheme === 'light' ? 'dark' : 'light')}><UiIcon name={visualTheme === 'light' ? 'moon' : 'sun'} size={18} /><span>{visualTheme === 'light' ? 'Koyu Tema' : 'Açık Tema'}</span></button>
          {!admin && <button className="rv-topbar-search rv-topbar-search-icon" type="button" aria-label="Hızlı aramayı aç"
            aria-keyshortcuts="Control+k Meta+k" onClick={() => setQuickSearchOpen(true)}><UiIcon name="search" size={20} /></button>}</div></header>
      {notificationsShown && createPortal(<><div className="rv-notification-dim" aria-hidden="true" onClick={phone ? closeNotifications : undefined} /><div ref={notificationHistoryRef} id="rv-notification-history" className="rv-notification-history" role="dialog" aria-modal={phone || undefined} aria-label="Bildirim geçmişi" tabIndex={-1}><ErrorBoundary title="Bildirimler Açılamadı"><Suspense fallback={null}>{admin ? <AdminNoticePanel onNavigate={openFromBell} /> : <NotificationPanel notifications={notifications} onNavigate={openFromBell} />}</Suspense></ErrorBoundary></div></>, document.body)}
      {invitations.data?.length && !invitationsClosed ? <ErrorBoundary fallback={null}>
        <Suspense fallback={null}><WorkspaceInvitationsPrompt invitations={invitations.data} onClose={closeInvitations} onSignOut={() => void signOut()} /></Suspense>
      </ErrorBoundary> : null}
      {quickSearchOpen && <RrModal title="Hızlı Arama" size="lg" onClose={() => setQuickSearchOpen(false)}><nav className="rv-command-list" aria-label="Hızlı arama sonuçları">{quickSearchItems.map(itemOption => <Link key={itemOption.to} className="rv-command-item" to={itemOption.to} onClick={() => setQuickSearchOpen(false)}><UiIcon name={itemOption.icon} size={20} /><span><strong>{itemOption.label}</strong><small>{itemOption.description}</small></span><UiIcon name="chevronRight" size={16} /></Link>)}</nav></RrModal>}
      <Drawer open={mobileMenuOpen && !phone} className="rv-mobile-drawer" title={admin ? 'Admin Paneli' : <BrandWordmark className="rv-drawer-logo" />} description={null} onClose={() => setMobileMenuOpen(false)}><nav className="rv-mobile-navigation" aria-label="Mobil ana menü">{navigation}<div className="rv-mobile-nav-foot">{systemEntries.map(entryItem)}{!admin && !support && <button type="button" className="rv-mobile-logout" onClick={() => void signOut()}>{icon('logout')}<span className="nav-label">Oturumu Kapat</span></button>}</div></nav></Drawer>
      {!support && me.twoFactorEnabled === false && <Suspense fallback={null}><MfaReminder me={me} /></Suspense>}
      <ShellPages me={me} />
    </main>
    {/* Phone: the dock, its task bar and the full-screen menu (BottomDock.tsx, bottom-nav.css); the sidebar belongs to wider screens. */}
    {phone && fullMenuShown.present && <FullScreenMenu closing={fullMenuShown.closing} groups={phoneMenuGroups} profile={{ name: displayName, role: userRoleLabels[(me.role ?? '').toUpperCase() as UserRole] ?? me.role ?? undefined, email: me.displayName ? me.email : undefined,
      workspace: me.workspaceName ?? undefined }} onLogout={support ? undefined : () => void signOut()} onClose={fullMenu.closeMenu} onNavigate={fullMenu.leaveTo} pathname={location.pathname} />}
    <BottomDock {...(admin ? { pages: adminDock, menu: false } : {})} menuOpen={phone && fullMenu.open} menuCount={menuPendingTotal(phoneMenuGroups, ['/orders', '/questions'])} slotCounts={{ '/orders': Math.max(0, orderNavigationCount(orderSummary.data) ?? 0), '/questions': Math.max(0, questionWaitingSummary.data?.totalCount ?? 0) }} taskActive={dock.taskActive} hasInfo={dock.hasInfo} setActionsEl={dock.setActionsEl} setStripEl={dock.setStripEl} menuSlotRef={menuSlotRef} onToggleMenu={fullMenu.open ? fullMenu.closeMenu : fullMenu.openMenu} onNavigate={fullMenu.leaveTo} />
    </div></DockContext.Provider></BackTargetContext.Provider>
}

// The page path in the top bar starts with the firm the person is in: someone with several sees which one this is.
function WorkspaceName({ me }: { me: Me }) {
  return <span className="rv-breadcrumb-workspace" title={me.workspaceName ?? undefined}>{me.workspaceName || 'Operasyon Merkezi'}</span>
}

const sessionExpiredNotice = 'Oturumunuzun süresi doldu. Devam etmek için yeniden giriş yapın.'
const isSignedOut = (error: unknown) => error instanceof ApiRequestError && error.status === 401

export function App() {
  const client = useQueryClient()
  const navigate = useNavigate()
  // The session is never restored from the reload snapshot (another tab may have signed into another tenant since), so
  // the workspace waits for this answer; restored answers of another tenant or user are dropped before it lands.
  // The person whose workspace is held behind the Oturum Doldu window (D-7); null while the session is fine.
  const heldMe = useRef<Me | null>(null)
  const me = useQuery({ queryKey: queryKeys.me(), queryFn: async ({ signal }) => {
    const current = await readSession(signal)
    // Another tab signed this browser into another account or workspace: the window says so and the page stays behind it, with what was
    // typed into it. Nothing of the other account is drawn, and only the window's own button leaves. A session of the same person at a
    // sign-in step names no workspace: the window goes on.
    const held = heldMe.current
    if (held && (current.id !== held.id || current.tenantId !== held.tenantId)) {
      if (current.id !== held.id || current.tenantId) setElsewhere(current.support?.tenantName ?? true)
      return held
    }
    // The same without the window: the open page is never handed to the other account, it waits behind the window. A session at a
    // sign-in step of the same person (a changed password asks for the code again) names no workspace and goes on as before.
    const shown = client.getQueryData<Me>(queryKeys.me())
    if (shown?.state === 'ACTIVE' && shown.tenantId && (current.id !== shown.id || current.tenantId && current.tenantId !== shown.tenantId)) {
      if (inSupportView()) void leaveSupport(true); else endSession(shown, current.support?.tenantName ?? true)
      return shown
    }
    confirmQuerySnapshotScope(client, current.tenantId, current.id)
    // A firm's answers are never written to the browser's storage.
    if (current.support) clearQuerySnapshot()
    if (current.state === 'ACTIVE' && current.tenantId) touchSessionHint(); else forgetSessionHint()
    return current
  }, retry: false })
  // A request heard 401: the session ended while the panel was open. The workspace stays, behind a 'Oturum Doldu' window
  // (scan 25 Nov 2026, D-7): open forms keep what they hold in memory and signing in again there continues the work;
  // it used to give way to the sign-in screen, and every unsaved edit was lost.
  const [expiredMe, setExpiredMe] = useState<Me | null>(null)
  // Not ended but someone else's: the browser is signed in as another account or in another workspace.
  // A name: the administrator opened that firm's panel in another tab (support view), and this one goes on once he returns.
  const [elsewhere, setElsewhere] = useState<boolean | string>(false)
  // Held: no request leaves for the API (setSessionHold) until the same person has signed in again.
  const holdWorkspace = useCallback((current: Me) => { heldMe.current ??= current; setSessionHold(true); setExpiredMe(previous => previous ?? current) }, [])
  const resumeWorkspace = useCallback(() => { heldMe.current = null; setSessionHold(false); setExpiredMe(null); setElsewhere(false) }, [])
  const endSession = useCallback((current: Me, otherAccount: boolean | string) => {
    // Nothing of the ended session stays in, or is written again to, this tab's reload snapshot until the next sign-in, and
    // the next load does not ask for its answers before the sign-in check.
    clearQuerySnapshot()
    forgetSessionHint()
    void client.cancelQueries({ predicate: query => query.queryKey[0] !== 'me' })
    if (otherAccount) setElsewhere(otherAccount)
    holdWorkspace(current)
  }, [client, holdWorkspace])
  // A firm's panel (support view) closes at once, before anything is asked: its page leaves the screen, his own session comes back and the
  // Admin Paneli loads afresh. ownOpen: the browser is out of the firm already (another tab returned), there is nothing to end.
  const [leaving, setLeaving] = useState<'going' | 'failed' | null>(null)
  const leavingNow = useRef(false)
  const leaveSupport = useCallback(async (ownOpen = false) => {
    if (leavingNow.current) return
    leavingNow.current = true
    setLeaving('going')
    try {
      const support = await supportLeave()
      if (!ownOpen) await support.endSupport()
      support.loadOwnPanel()
    } catch { leavingNow.current = false; setLeaving('failed') }
  }, [])
  // Who is signed in. A support session that is over is ended here once, and his own session read in its place.
  async function readSession(signal: AbortSignal) {
    const shown = client.getQueryData<Me>(queryKeys.me())
    // Asked again under an open page: a poll, which keeps nobody's session alive.
    try { return await api<Me>('/me', shown ? { signal, headers: backgroundPollHeaders } : { signal }) } catch (error) {
      // Asked again under an open page (another tab changed hands) and the server did not answer: the page stays as it is.
      if (shown?.tenantId && !signal.aborted && !(error instanceof ApiRequestError && error.status < 500)) return shown
      if (shown && isSignedOut(error) && inSupportView()) { void leaveSupport(); return shown }
      if (!(error instanceof ApiRequestError) || error.code !== supportEndedCode) throw error
      // An open page of his own: the window behind which it waits ends the support session (SessionElsewhere).
      if (shown?.state === 'ACTIVE' && shown.tenantId) { endSession(shown, true); return shown }
      if (await (await supportLeave()).endSupport()) navigate(adminHome, { replace: true })
      return api<Me>('/me', { signal })
    }
  }
  useEffect(() => {
    // Another tab entered or left a firm's panel, or the back button brought this page from the browser's memory: who is signed in now?
    const look = () => { if (client.getQueryData(queryKeys.me())) void client.refetchQueries({ queryKey: queryKeys.me() }) }
    const restored = (event: PageTransitionEvent) => { if (!event.persisted) return; if (leavingNow.current) void supportLeave().then(support => support.loadOwnPanel()); else look() }
    const stop = onSessionChange(look)
    window.addEventListener('pageshow', restored)
    return () => { stop(); window.removeEventListener('pageshow', restored) }
  }, [client])
  // The session read itself heard 401 (a refetch on focus): the same window, held until the person signs in again.
  const sessionReadSignedOut = me.isError && isSignedOut(me.error) && me.data?.state === 'ACTIVE' && Boolean(me.data.tenantId)
  useEffect(() => { if (sessionReadSignedOut && me.data) holdWorkspace(me.data) }, [sessionReadSignedOut, me.data, holdWorkspace])
  useEffect(() => setUnauthorizedHandler((otherAccount, supportEnded) => {
    if (inSupportView()) { void leaveSupport(otherAccount); return }
    const current = client.getQueryData<Me>(queryKeys.me())
    // A sign-in step or an invitation holds no work: the page of the account the browser is signed in as takes its place.
    if (otherAccount && !(current?.state === 'ACTIVE' && current.tenantId)) { leaveForAnotherAccount(); return }
    if (!current || current.state !== 'ACTIVE') return
    // Signed in without a workspace: there is no unfinished work to hold, so the session is read again and the sign-in form shows.
    if (!current.tenantId) { void client.invalidateQueries({ queryKey: queryKeys.me() }); return }
    endSession(current, otherAccount || supportEnded)
  }), [client, endSession, leaveSupport])
  // A write that got no answer in 90 s may still have gone through (WEB-ALTYAPI-11): the screens read what the server
  // holds again; the write itself is never sent again by the panel.
  useEffect(() => setWriteTimeoutHandler(() => { void client.invalidateQueries({ refetchType: 'active' }) }), [client])
  useOperationsRealtime(me.data?.state === 'ACTIVE' && Boolean(me.data.tenantId) && !expiredMe && !leaving)
  // Key presses, clicks and scrolling mark the person as present; polls made while nobody is (see hubPoll) leave the
  // session's idle clock alone.
  useEffect(() => trackUserActivity(), [])
  useEffect(() => {
    document.addEventListener('wheel', blurNumberInputOnWheel, { capture: true })
    return () => document.removeEventListener('wheel', blurNumberInputOnWheel, { capture: true })
  }, [])
  if (leaving) return <SupportLeaving failed={leaving === 'failed'} onRetry={() => void leaveSupport()} />
  const authPreview = import.meta.env.DEV ? new URLSearchParams(window.location.search).get('authPreview') : null
  if (authPreview === 'password') return signIn('password')
  if (authPreview === 'mfa') return signIn('mfa')
  if (authPreview === 'invitation') return signIn('invitation')
  // A browser that holds a session asked for this check before its scripts loaded (shared/boot.ts): the shell's frame and the
  // page's blocks stand where they will be while it answers (a splash that gave way to the shell a moment later was a jump).
  if (me.isLoading) return hasSessionHint() ? <ShellSkeleton pathname={window.location.pathname} /> : <DelayedStatus title="Çalışma Alanı Hazırlanıyor" />
  // The session ended under an open workspace (a request, or the session read itself, heard 401): it stays, with the window.
  const resumeMe = expiredMe ?? (sessionReadSignedOut ? me.data ?? null : null)
  // One tree shape with and without the window, so the workspace (and every form in it) is never mounted afresh.
  const workspace = (current: Me, expired: boolean) => <><Shell me={current} held={expired} />
    {current.support && <Suspense fallback={null}><SupportStrip view={current.support} onLeave={ownOpen => void leaveSupport(ownOpen)} /></Suspense>}
    {expired && typeof elsewhere !== 'string' && <Suspense fallback={null}><SessionExpiredDialog Window={RrModal} me={current} elsewhere={elsewhere} onResumed={resumeWorkspace} /></Suspense>}
    {expired && elsewhere && <Suspense fallback={null}><SessionElsewhere Window={RrModal} me={current} opened={elsewhere} onOpened={setElsewhere} onResumed={resumeWorkspace} /></Suspense>}</>
  if (resumeMe) return workspace(resumeMe, true)
  // Only "not signed in" asks for the password; a server that is restarting or unreachable shows the error and tries again.
  // A session that is gone leaves nothing of itself for the next reload to show.
  if (me.isError && isSignedOut(me.error)) { clearQuerySnapshot(); forgetSessionHint(); dropBootLook(); takeSignOutFailure() }
  if (me.isError) return isSignedOut(me.error) ? signIn('login') : <SessionLoadError error={me.error} onRetry={() => void me.refetch()} />
  if (!me.data) return <Status title="Oturum Bilgisi Alınamadı" />
  setSupportView(me.data.support)
  // Browser-stored notification history and remembered counts belong to this tenant and user only.
  setStorageScope(me.data.tenantId, me.data.id, me.data.hostWorkspace !== false)
  setWorkspaceName(me.data.workspaceName)
  setInstallationAdministrator(Boolean(me.data.platformAdministrator))
  if (me.data.state === 'REVOKED') return signIn('login', sessionExpiredNotice)
  if (me.data.state === 'PASSWORD_CHANGE_REQUIRED') return signIn('password')
  if (me.data.state === 'MFA_CHALLENGE') return signIn('mfa')
  if (me.data.state !== 'ACTIVE') return <LockedSession />
  // Signed in for an invitation only (AuthScreens' WorkspaceInvitation): there is no workspace to draw.
  if (!me.data.tenantId) return signIn('invitation')
  return workspace(me.data, false)
}


// In place of the firm's page while his own session comes back.
function SupportLeaving({ failed, onRetry }: { failed: boolean; onRetry: () => void }) {
  return <Status title={failed ? 'Kendi Paneline Dönülemedi' : 'Kendi Paneline Dönülüyor'} detail={failed ? 'Firmanın paneli kapatıldı ama sunucuya ulaşılamadı. Bağlantını kontrol edip yeniden dene.' : 'Firmanın paneli kapatıldı.'}
    action={failed ? <button type="button" className="rv-button rv-button-primary rv-button-md" onClick={onRetry}>Yeniden Dene</button> : undefined} />
}

// The session is neither active nor waiting for a sign-in step: the way out is a fresh sign-in.
function LockedSession() {
  const [leaving, setLeaving] = useState(false)
  async function backToLogin() {
    setLeaving(true)
    await signOut()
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
