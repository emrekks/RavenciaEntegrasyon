import { useEffect, useRef, useState, type KeyboardEvent, type ReactNode } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Link, useNavigate } from 'react-router'
import { ApiRequestError, hubApi } from '../shared/api'
import { UiIcon, type UiIconName } from '../shared/components/UiIcon'
import { LoadingState } from '../shared/components'
import { formatDateTime } from '../shared/format-date'
import { lockPageScroll } from '../shared/hooks/useScrollLock'
import { phoneShellQuery } from '../shared/phone-shell'
import { adminNoticesPath, adminNoticesQuery, type AdminNotice } from './admin-panel'
import { BellKindIcon } from './BellKindIcon'
import { useUndoOffer } from './hooks/useUndoOffer'
import { DoubleCheck, UndoStrip } from './NotificationPanel'
import { Line } from './NotificationRow'
import { dayLabel } from './notification-stream'
import { PushKindSwitches } from '../features/settings/sections/PushKindSwitches'
import { adminPushKind, pushFromIphone, pushNotConfigured, pushSettingsQuery } from '../features/settings/sections/push-settings'
import { useIsHostWorkspace } from '../features/host-workspace'
import { HostWorkspaceOnly, SettingsError } from '../features/settings/settings-ui'
import '../features/settings/settings-sade.css'
import './admin-notices.css'

// In this chunk, not one of their own: a chunk with only them would split the shared ones the first load is made of.
export { loadReleaseNotesWindow, ReleaseNotesButton, ReleaseNotesHost } from './ReleaseNotesButton'

// The bell of the Admin Paneli (owner, 30 Dec 2026): the firms' problems, the server and its backup. The same window and rows as the shop's
// bell, with tabs of its own; its marks are the server's (PlatformNotificationEndpoints), so they are the same on every device.
type Tab = 'ALL' | 'FIRM' | 'SERVER'
const Glyph = ({ lines, stem }: { lines: string; stem?: string }) => <svg className="rv-bell-glyph" viewBox="0 0 16 16" aria-hidden="true"><path d={lines} />{stem && <path d={stem} />}</svg>
const tabs: Array<{ value: Tab; label: string; icon: ReactNode; empty: string; hint: string }> = [
  { value: 'ALL', label: 'Tümü', icon: <BellKindIcon kind="ALL" />, empty: 'Bildirim Yok', hint: 'Firmaların, sunucunun ve yedeğin bildirimleri burada görünür.' },
  { value: 'FIRM', label: 'Firmalar', icon: <Glyph lines="M2.5 4.5h11v9h-11zM2.5 4.5l1.5-2h8l1.5 2M5.5 7a2.5 2.5 0 0 0 5 0" />, empty: 'Firma Bildirimi Yok', hint: 'Siparişi okunmayan, sınırı dolan ve yeni açılan firmalar burada görünür.' },
  { value: 'SERVER', label: 'Sunucu', icon: <Glyph lines="M1.5 2.5h13v8h-13zM5.5 13.5h5" stem="M8 11v2" />, empty: 'Sunucu Bildirimi Yok', hint: 'Sunucunun doluluğu, yedek ve pazaryeri engelleri burada görünür.' }
]
const initials = (name: string) => name.trim().split(/\s+/u).slice(0, 2).map(word => word.charAt(0).toLocaleUpperCase('tr-TR')).join('')
const serverIcon = (key: string): UiIconName => key.includes('offsite') ? 'save' : 'monitor'
const isProblem = (notice: AdminNotice) => notice.severity === 'ERROR' || notice.severity === 'WARNING'
const keysOf = (notices: AdminNotice[]) => notices.map(({ key }) => key)

function useAdminNotices() {
  const client = useQueryClient()
  const { data, error, isPending } = useQuery(adminNoticesQuery)
  const { queryKey } = adminNoticesQuery
  // Shown at once, then sent; the list is read again after it, so a mark the server did not take is taken back on the screen too.
  const mark = (what: 'read' | 'unread' | 'dismiss', clientKeys: string[]) => {
    if (clientKeys.length === 0) return
    const chosen = new Set(clientKeys)
    const change = what === 'dismiss' ? { inBell: false } : { readAt: what === 'read' ? new Date().toISOString() : null }
    void client.cancelQueries({ queryKey })
    client.setQueryData<AdminNotice[]>(queryKey, rows => rows?.map(row => chosen.has(row.key) ? { ...row, ...change } : row))
    // keepalive: an answer to Kaldır is sent as the page closes.
    hubApi(`/platform/notifications/${what}`, { method: 'POST', keepalive: true, body: JSON.stringify({ clientKeys }) }).catch(() => undefined).finally(() => void client.invalidateQueries({ queryKey }))
  }
  return { notices: Array.isArray(data) ? data : undefined, refusal: error instanceof ApiRequestError ? error.code : undefined, isPending, mark }
}

/** Why there is no list: the Admin Paneli does not open without an authenticator. */
const NoList = ({ refusal }: { refusal?: string }) => refusal === 'MFA_ENROLLMENT_REQUIRED'
  ? <><strong>Authenticator Kurulu Değil</strong><p>Admin Paneli iki adımlı doğrulama ister. <Link to="/settings?tab=auth">Authenticator kurun</Link>, sonra buraya dönün.</p></>
  : <strong>Bildirimler Alınamadı</strong>

function byDay(notices: AdminNotice[]) {
  const days: Array<{ label: string; rows: AdminNotice[] }> = []
  for (const notice of [...notices].sort((left, right) => Date.parse(right.createdAt) - Date.parse(left.createdAt))) {
    const label = dayLabel(notice.createdAt)
    if (days.at(-1)?.label !== label) days.push({ label, rows: [] })
    days.at(-1)!.rows.push(notice)
  }
  return days
}

function Tabs({ tab, rowsOf, onChange }: { tab: Tab; rowsOf: (tab: Tab) => AdminNotice[]; onChange: (tab: Tab) => void }) {
  const move = (event: KeyboardEvent<HTMLDivElement>) => {
    const index = tabs.findIndex(({ value }) => value === tab)
    const next = { ArrowRight: index + 1, ArrowLeft: index - 1, Home: 0, End: tabs.length - 1 }[event.key]
    if (next === undefined) return
    event.preventDefault()
    const { value } = tabs.at(next % tabs.length)!
    onChange(value)
    event.currentTarget.querySelector<HTMLElement>(`[data-tab="${value}"]`)?.focus()
  }
  return <div className="rv-notification-filters is-three" role="tablist" aria-label="Bildirim türü" tabIndex={-1} onKeyDown={move}>
    {tabs.map(({ value, label, icon }) => {
      const count = rowsOf(value).filter(row => !row.readAt).length
      return <button key={value} type="button" role="tab" data-tab={value} aria-selected={tab === value} aria-controls="rv-admin-notice-rows" tabIndex={tab === value ? 0 : -1} onClick={() => onChange(value)}>
        {icon}<span>{label}</span>{count > 0 && <b>{count}<span className="sr-only"> okunmamış</span></b>}</button>
    })}
  </div>
}

type Marks = Pick<ReturnType<typeof useAdminNotices>, 'mark'>
function Stream({ notices, empty, mark, onOpen, onRemove }: { notices: AdminNotice[]; empty: ReactNode; onOpen: (href: string) => void; onRemove?: (notice: AdminNotice) => void } & Marks) {
  const [expandedKey, setExpandedKey] = useState<string | null>(null)
  if (notices.length === 0) return <div className="rv-notification-history-empty"><UiIcon name="bell" size={28} />{empty}</div>
  return byDay(notices).map(({ label, rows }) => <section key={label} className="rv-notification-day" aria-label={label}>
    <h4 className="rv-notification-group">{label}</h4>
    {rows.map(notice => {
      const { key, title, message, firmName, readAt } = notice
      const expanded = expandedKey === key
      const read = () => { if (!readAt) mark('read', [key]) }
      return <Line key={key} kind={isProblem(notice) ? 'PROBLEM' : 'INFO'} createdAt={notice.createdAt} unread={!readAt} name={title} title={<span>{title}</span>} text={message} platformCode={notice.platformCode ?? null}
        mark={notice.group === 'FIRM' && firmName ? <b className="ad-initials">{initials(firmName)}</b> : <UiIcon name={serverIcon(key)} size={20} />}
        expanded={expanded}
        onToggle={() => { read(); setExpandedKey(expanded ? null : key) }}
        onToggleRead={() => mark(readAt ? 'unread' : 'read', [key])}>
        {expanded && <div className="rv-notification-more">
          <div className="rv-notification-detail"><dl>
            {firmName && <div><dt>Firma</dt><dd>{firmName}</dd></div>}
            <div><dt>Zaman</dt><dd>{formatDateTime(notice.createdAt)}</dd></div>
            {notice.over && <div><dt>Durum</dt><dd className="is-success">Düzeldi</dd></div>}
          </dl></div>
          {(notice.href || onRemove) && <div className="rv-notification-foot">
            {notice.href && <button type="button" className="rv-notification-go" onClick={() => { read(); onOpen(notice.href!) }}><span>{notice.actionLabel ?? 'Sayfaya Git'}</span><UiIcon name="arrowRight" size={14} /></button>}
            {onRemove && <button type="button" className="rv-notification-remove" onClick={() => onRemove(notice)}><UiIcon name="trash" size={15} /><span>Kaldır</span></button>}
          </div>}
        </div>}
      </Line>
    })}
  </section>)
}

/** The bell's window in the Admin Paneli. */
export function AdminNoticePanel({ onNavigate }: { onNavigate: (href: string) => void }) {
  const { notices, refusal, mark } = useAdminNotices()
  const [tab, setTab] = useState<Tab>('ALL')
  const [unreadOnly, setUnreadOnly] = useState(false)
  // Read under "Yalnız Okunmamış" they stay until the tab or the switch changes, as in the shop's bell.
  const [kept, setKept] = useState<ReadonlySet<string>>(new Set())
  // Taken out of the window but not yet at the server, while Geri Al is offered.
  const [leaving, setLeaving] = useState<ReadonlySet<string>>(new Set())
  const undo = useUndoOffer()
  const listRef = useRef<HTMLDivElement>(null)
  useEffect(() => (typeof window.matchMedia === 'function' && window.matchMedia(phoneShellQuery).matches ? lockPageScroll(true) : undefined), [])

  const inBell = (notices ?? []).filter(row => row.inBell && !leaving.has(row.key))
  const rowsOf = (value: Tab) => value === 'ALL' ? inBell : inBell.filter(row => row.group === value)
  const rows = rowsOf(tab)
  const unread = rows.filter(row => !row.readAt)
  if (unreadOnly && unread.some(row => !kept.has(row.key))) setKept(new Set([...kept, ...keysOf(unread)]))
  const clearable = rows.filter(row => row.readAt && !isProblem(row))
  const current = tabs.find(({ value }) => value === tab)!
  const show = (next: Tab, onlyUnread: boolean) => { setTab(next); setUnreadOnly(onlyUnread); setKept(new Set()); listRef.current?.scrollTo?.({ top: 0 }) }
  const readAll = () => {
    const keys = keysOf(unread)
    mark('read', keys)
    undo.offer(`${keys.length} bildirim okundu yapıldı.`, () => mark('unread', keys))
  }
  const remove = (keys: string[], message: string) => {
    const back = () => setLeaving(now => new Set([...now].filter(key => !keys.includes(key))))
    // An offer before this one is settled first: what it held goes to the server.
    undo.offer(message, back, () => { mark('dismiss', keys); back() })
    setLeaving(now => new Set([...now, ...keys]))
  }
  return <div className="rv-notification-panel">
    <div className="rv-notification-history-heading">
      <strong className="rv-notification-history-title">Bildirimler</strong>
      <button type="button" role="switch" className="rv-notification-switch" aria-checked={unreadOnly} onClick={() => show(tab, !unreadOnly)}><span>Yalnız Okunmamış</span><i aria-hidden="true" /></button>
      <button type="button" className="rv-notification-mark-all" onClick={readAll} disabled={unread.length === 0} title="Hepsini Okundu Yap" aria-label="Hepsini Okundu Yap"><DoubleCheck /></button>
      <button type="button" className="rv-notification-clear" title="Okunmuşları Temizle" aria-label="Okunmuşları Temizle" disabled={clearable.length === 0}
        onClick={() => remove(keysOf(clearable), `${clearable.length} okunmuş bildirim kaldırıldı.`)}><UiIcon name="trash" size={20} /></button>
    </div>
    <Tabs tab={tab} rowsOf={rowsOf} onChange={value => show(value, unreadOnly)} />
    <div ref={listRef} id="rv-admin-notice-rows" className="rv-notification-timeline" role="tabpanel" aria-label={current.label} tabIndex={-1}>
      <Stream key={tab} notices={unreadOnly ? rows.filter(row => !row.readAt || kept.has(row.key)) : rows} mark={mark} onOpen={onNavigate} onRemove={notice => remove([notice.key], 'Bildirim kaldırıldı.')}
        empty={!notices ? <NoList refusal={refusal} />
          : <><strong>{unreadOnly ? 'Okunmamış Bildirim Yok' : current.empty}</strong><p>{unreadOnly ? 'Hepsini görmek için Yalnız Okunmamış anahtarını kapatın.' : current.hint}</p></>} />
    </div>
    <div className="rv-notification-center-link"><button type="button" className="rv-notification-go" onClick={() => onNavigate(adminNoticesPath)}><span>Tüm Bildirimler (Son 7 Gün)</span><UiIcon name="arrowRight" size={14} /></button></div>
    {undo.text && <UndoStrip text={undo.text} onUndo={undo.undo} list={listRef} />}
  </div>
}

/** Whether the urgent ones reach the administrator's phones as well: the kind PLATFORM_ALERTS of their own phone notifications. */
function PhoneAlerts() {
  const { data, isError } = useQuery(pushSettingsQuery)
  const kind = data?.kinds.find(item => item.kind === adminPushKind)
  const hint = !data ? '' : !data.configured ? pushNotConfigured : data.deviceCount === 0 ? `Kayıtlı telefonunuz yok. ${pushFromIphone}` : ''
  if (!kind) return isError ? <div className="ad-phone"><SettingsError>Telefon bildirimi ayarı alınamadı.</SettingsError></div> : null
  return <div className="ad-phone">
    <PushKindSwitches kinds={[{ ...kind, label: 'Acil Olanlar Telefonuma da Gelsin' }]} />
    {hint && <p className="ss-help">{hint}</p>}
  </div>
}

/** Admin Paneli › Bildirimler: every notice of the last seven days, the ones taken out of the bell and the ones that are over too. */
export function AdminNoticesPage() {
  const { notices, refusal, isPending, mark } = useAdminNotices()
  // The notices, and the phone switch over them, are the installation's own workspace's: elsewhere an empty list would read as "all is well".
  const isHost = useIsHostWorkspace()
  const navigate = useNavigate()
  const [tab, setTab] = useState<Tab>('ALL')
  const rowsOf = (value: Tab) => (notices ?? []).filter(row => value === 'ALL' || row.group === value)
  const rows = rowsOf(tab)
  const unread = rows.filter(row => !row.readAt)
  return <section className="content ss-page">
    <div className="ad-page-head"><header className="ss-page-head"><span className="ss-crumb">Admin Paneli</span><h1>Bildirimler</h1></header>
      <button type="button" className="ss-btn" disabled={unread.length === 0} onClick={() => mark('read', keysOf(unread))}>Hepsini Okundu Yap</button></div>
    {!isHost ? <HostWorkspaceOnly /> : isPending ? <LoadingState>Bildirimler yükleniyor…</LoadingState> : <div className="ad-notices rv-notification-panel">
      <div className="ad-notices-head"><Tabs tab={tab} rowsOf={rowsOf} onChange={setTab} /></div>
      <div id="rv-admin-notice-rows" role="tabpanel" aria-label={tabs.find(({ value }) => value === tab)!.label}>
        <Stream key={tab} notices={rows} mark={mark} onOpen={href => navigate(href)}
          empty={notices ? <><strong>Son 7 Günde Bildirim Yok</strong><p>{tabs.find(({ value }) => value === tab)!.hint}</p></> : <NoList refusal={refusal} />} />
      </div>
    </div>}
    {isHost && notices && <PhoneAlerts />}
  </section>
}
