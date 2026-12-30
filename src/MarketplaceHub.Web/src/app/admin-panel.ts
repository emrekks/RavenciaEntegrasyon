import { ApiRequestError, hubPoll } from '../shared/api'
import type { ApiAnswer } from '../shared/api/api-answer'
import { queryKeys } from '../shared/api/query-keys'
import type { AppearanceColorTheme, AppearancePalette } from '../features/settings/appearance-settings'
import type { DockTarget, MenuEntry } from './BottomDock'

// The Admin Paneli (owner, 30 Dec 2026) has a menu, a bell and a colour of its own: under /admin the shell draws these in place of the
// shop's. Everything the shell itself does (the top bar, the drawer, the dock, the bell's window) is the same code for both panels.
export const adminHome = '/admin'
export const adminNoticesPath = '/admin/bildirimler'
export const isAdminPath = (pathname: string) => pathname === adminHome || pathname.startsWith(`${adminHome}/`)

export const adminPageNames: Record<string, string> = { [adminHome]: 'Firmalar', '/admin/paketler': 'Paketler', '/admin/sunucu': 'Sunucu', [adminNoticesPath]: 'Bildirimler' }
export const adminMenu = (firms: number | undefined): MenuEntry[] => [
  { to: adminHome, icon: 'bag', label: 'Firmalar', end: true, count: firms, noun: 'firma' },
  { to: '/admin/paketler', icon: 'layers', label: 'Paketler' },
  { to: '/admin/sunucu', icon: 'monitor', label: 'Sunucu' }
]
export const adminReturn: MenuEntry = { to: '/dashboard', icon: 'arrowLeft', label: 'Kendi Panelime Dön', end: true }
/** The phone's bar in the Admin Paneli: its three pages and the way back, no menu. */
export const adminDock: DockTarget[] = [...adminMenu(undefined), { ...adminReturn, label: 'Panelime Dön', aria: adminReturn.label }]

// Blue in place of the person's own colour; the fills, texts and focus rings are derived from these three (styles/tokens.css).
export const adminColors: Record<AppearanceColorTheme, Pick<AppearancePalette, 'primary' | 'primaryHover' | 'primarySoft'>> = {
  dark: { primary: '#4f8ff0', primaryHover: '#2a66c8', primarySoft: '#18263d' },
  light: { primary: '#2360c4', primaryHover: '#1c4fa3', primarySoft: '#d5e1f5' }
}

export type AdminNotice = ApiAnswer<'getPlatformNotifications'>[number]
/** The Admin Paneli's notices of the last week. Read by the server's record alone: nothing of them is kept in the browser. */
export const adminNoticesQuery = {
  queryKey: queryKeys.platformNotifications(),
  queryFn: ({ signal }: { signal: AbortSignal }) => hubPoll<AdminNotice[]>('/platform/notifications', { signal }),
  staleTime: 30_000,
  retry: false,
  // A refusal (the authenticator is off, the right was taken) is not asked again until the window is looked at.
  refetchInterval: ({ state }: { state: { error: unknown } }) => state.error instanceof ApiRequestError && state.error.status === 403 ? false as const : 120_000,
  refetchOnWindowFocus: true
}
export const unreadAdminNotices = (notices: AdminNotice[] | undefined) => Array.isArray(notices) ? notices.filter(notice => notice.inBell && !notice.readAt) : []
/** What the red shield of the own panel counts: a problem nobody has looked at yet. */
export const urgentAdminNotices = (notices: AdminNotice[] | undefined) => unreadAdminNotices(notices).filter(notice => notice.severity === 'ERROR').length
