import { useEffect, useLayoutEffect, useRef, useState, type KeyboardEvent, type RefObject } from 'react'
import { UiIcon } from '../shared/components'
import type { UiIconName } from '../shared/components/UiIcon'
import './notification-panel.css'
import { lockPageScroll } from '../shared/hooks/useScrollLock'
import { notificationCenterHref } from '../shared/notification-center'
import { bellKind, type BellKind } from '../shared/notification-kind'
import { markNotificationsRead, markNotificationsUnread, removeNotifications, type AppNotification } from '../shared/notifications'
import { NewOrderGroup, NotificationRow } from './NotificationRow'
import { bellKindIcons } from './bell-kind-icons'
import { notificationStream, type StreamEntry } from './notification-stream'
import { useUndoOffer } from './hooks/useUndoOffer'

type Tab = 'ALL' | BellKind
const tabs: Array<{ value: Tab; label: string; icon: UiIconName; empty: string; hint: string }> = [
  { value: 'ALL', label: 'Tümü', icon: 'list', empty: 'Bildirim Yok', hint: 'Yeni sipariş, fatura ve hata bildirimleri burada görünür.' },
  { value: 'PROBLEM', label: 'Sorunlar', icon: bellKindIcons.PROBLEM, empty: 'Sorun Yok', hint: 'Hatalar ve sizi bekleyen işler burada görünür.' },
  { value: 'ORDER', label: 'Siparişler', icon: bellKindIcons.ORDER, empty: 'Sipariş Bildirimi Yok', hint: 'Yeni ve iptal edilen siparişler, iadeler ve müşteri soruları burada görünür.' },
  { value: 'INFO', label: 'Bilgiler', icon: bellKindIcons.INFO, empty: 'Bilgi Yok', hint: 'Tamamlanan işler ve kesilen faturalar burada görünür.' }
]

// The rows the first frame of an open draws; the rest follow once the panel has opened. Opening with all 20 cards
// (~570 elements) cost one 100+ ms task before the first frame on a 4x slowed phone CPU (style, layout and React work
// grow with every card), so the panel came late and its opening motion stuttered; the first rows already fill the
// panel's whole height on every screen, the rest sit below them.
export const notificationPanelFirstFrameCards = 10

// True once the panel is on screen and its opening motion (styles/notifications.css, 280 ms) has played: a frame
// callback runs before the first paint and a task queued from it after; the motion's own animations say when it ends.
function useOpened(anchor: RefObject<HTMLElement | null>) {
  const [opened, setOpened] = useState(false)
  useEffect(() => {
    let live = true
    let timer = 0
    const frame = window.requestAnimationFrame(() => {
      timer = window.setTimeout(() => {
        const animations = anchor.current?.parentElement?.getAnimations?.() ?? []
        void Promise.allSettled(animations.map(animation => animation.finished)).then(() => { if (live) setOpened(true) })
      }, 0)
    })
    return () => { live = false; window.cancelAnimationFrame(frame); window.clearTimeout(timer) }
  }, [anchor])
  return opened
}

// The double tick of "Hepsini Okundu Yap".
const DoubleCheck = () => <svg className="ui-icon"
  viewBox="0 0 24 24"
  fill="none"
  stroke="currentColor"
  strokeWidth="2"
  strokeLinecap="round"
  strokeLinejoin="round"
  aria-hidden="true">
  <path d="m2 12 5 5L18 6" />
  <path d="m13 16 1 1L22 8" />
</svg>

// The keyboard goes to Geri Al, whose press took the focused button away, and back to the list when the offer is over.
function UndoStrip({ text, onUndo, list }: { text: string; onUndo: () => void; list: RefObject<HTMLElement | null> }) {
  const button = useRef<HTMLButtonElement>(null)
  useLayoutEffect(() => {
    const [undo, rows] = [button.current, list.current]
    undo?.focus({ preventScroll: true })
    return () => { if (document.activeElement === undo) rows?.focus({ preventScroll: true }) }
  }, [text, list])
  return <div className="rv-notification-undo" role="status"><span>{text}</span><button ref={button} type="button" onClick={onUndo}>Geri Al</button></div>
}

type PanelProps = { notifications: AppNotification[]; onNavigate: (href: string) => void }
const idsOf = (rows: AppNotification[]) => rows.map(({ id }) => id)

/**
 * The bell's window (owner, 27 Dec 2026): four tabs on top, one stream in time order, every row alike; the kind is the small badge
 * on its logo. Nothing unread is lost: a row read under "Yalnız Okunmamış" stays until the tab or the switch changes, and only read
 * rows can be cleared, never a problem.
 */
export function NotificationPanel({ notifications, onNavigate }: PanelProps) {
  const [tab, setTab] = useState<Tab>('ALL')
  const [unreadOnly, setUnreadOnly] = useState(false)
  const [kept, setKept] = useState<ReadonlySet<string>>(new Set())
  const [expandedId, setExpandedId] = useState<string | null>(null)
  const [openGroups, setOpenGroups] = useState<ReadonlySet<string>>(new Set())
  const undo = useUndoOffer()
  const headingRef = useRef<HTMLDivElement>(null)
  const listRef = useRef<HTMLDivElement>(null)
  const opened = useOpened(headingRef)
  // On a phone the panel is a sheet over a dimmed page: the page behind does not scroll.
  useEffect(() => (typeof window.matchMedia === 'function' && window.matchMedia('(max-width: 760px)').matches ? lockPageScroll(true) : undefined), [])

  const inTab = (value: Tab) => value === 'ALL' ? notifications : notifications.filter(notification => bellKind(notification) === value)
  const rows = inTab(tab)
  const unread = rows.filter(row => !row.read)
  // Every row seen unread under the switch keeps its place, whoever reads it (a press here, another tab or device).
  if (unreadOnly && unread.some(row => !kept.has(row.id))) setKept(new Set([...kept, ...idsOf(unread)]))
  const clearable = rows.filter(row => row.read && bellKind(row) !== 'PROBLEM')
  const days = notificationStream(unreadOnly ? rows.filter(row => !row.read || kept.has(row.id)) : rows, tab === 'ALL')
  const current = tabs.find(({ value }) => value === tab)!

  const show = (next: Tab, onlyUnread: boolean) => {
    setTab(next); setUnreadOnly(onlyUnread); setKept(new Set()); setExpandedId(null)
    listRef.current?.scrollTo?.({ top: 0 })
  }
  const moveTab = (event: KeyboardEvent<HTMLDivElement>) => {
    const index = tabs.indexOf(current)
    const next = { ArrowRight: index + 1, ArrowLeft: index - 1, Home: 0, End: tabs.length - 1 }[event.key]
    if (next === undefined) return
    event.preventDefault()
    const { value } = tabs.at(next % tabs.length)!
    show(value, unreadOnly)
    event.currentTarget.querySelector<HTMLElement>(`[data-tab="${value}"]`)?.focus()
  }
  const toggleRead = (entry: AppNotification[]) => {
    const ids = idsOf(entry.filter(row => !row.read))
    if (ids.length > 0) markNotificationsRead(ids)
    else markNotificationsUnread(idsOf(entry))
  }
  const readAll = () => {
    const ids = idsOf(unread)
    markNotificationsRead(ids)
    undo.offer(`${ids.length} bildirim okundu yapıldı.`, () => markNotificationsUnread(ids))
  }
  const remove = (ids: string[], message: (count: number) => string) => {
    const removal = removeNotifications(ids)
    if (removal) undo.offer(message(removal.count), removal.undo, removal.commit)
  }
  const row = (notification: AppNotification) => <NotificationRow key={notification.id}
    notification={notification}
    expanded={expandedId === notification.id}
    onToggle={() => {
      if (expandedId !== notification.id) markNotificationsRead([notification.id])
      setExpandedId(expandedId === notification.id ? null : notification.id)
    }}
    onToggleRead={() => toggleRead([notification])}
    onOpen={href => { markNotificationsRead([notification.id]); onNavigate(href) }}
    onRemove={() => remove([notification.id], () => 'Bildirim kaldırıldı.')} />
  // A group holding the open row is open: an order that comes in beside one being read never closes it.
  const group = ({ key, rows: orders }: StreamEntry) => {
    const holdsOpenRow = orders.some(({ id }) => id === expandedId)
    const expanded = holdsOpenRow || openGroups.has(key)
    const toggle = () => {
      if (holdsOpenRow) setExpandedId(null)
      setOpenGroups(new Set(expanded ? [...openGroups].filter(open => open !== key) : [...openGroups, key]))
    }
    return <NewOrderGroup key={key} rows={orders} expanded={expanded} onToggle={toggle} onToggleRead={() => toggleRead(orders)}>{orders.map(row)}</NewOrderGroup>
  }

  let budget = opened ? Infinity : notificationPanelFirstFrameCards
  return <div className="rv-notification-panel">
    <div ref={headingRef} className="rv-notification-history-heading">
      <strong className="rv-notification-history-title">Bildirimler</strong>
      <button type="button" role="switch" className="rv-notification-switch" aria-checked={unreadOnly} onClick={() => show(tab, !unreadOnly)}><span>Yalnız Okunmamış</span><i aria-hidden="true" /></button>
      <button type="button" className="rv-notification-mark-all" onClick={readAll} disabled={unread.length === 0} title="Hepsini Okundu Yap" aria-label="Hepsini Okundu Yap"><DoubleCheck /></button>
      <button type="button"
        className="rv-notification-clear"
        title="Okunmuşları Temizle"
        aria-label="Okunmuşları Temizle"
        disabled={clearable.length === 0}
        onClick={() => remove(idsOf(clearable), count => `${count} okunmuş bildirim kaldırıldı.`)}><UiIcon name="trash" size={18} /></button>
    </div>
    <div className="rv-notification-filters" role="tablist" aria-label="Bildirim türü" tabIndex={-1} onKeyDown={moveTab}>
      {tabs.map(({ value, label, icon }) => {
        const count = inTab(value).filter(notification => !notification.read).length
        return <button key={value}
          type="button"
          role="tab"
          data-tab={value}
          aria-selected={tab === value}
          aria-controls="rv-notification-rows"
          tabIndex={tab === value ? 0 : -1}
          onClick={() => show(value, unreadOnly)}><UiIcon name={icon} size={16} /><span>{label}</span>{count > 0 && <b>{count}<span className="sr-only"> okunmamış</span></b>}</button>
      })}
    </div>
    <div ref={listRef} id="rv-notification-rows" className="rv-notification-timeline" role="tabpanel" aria-label={current.label} tabIndex={-1}>
      {days.length === 0
        ? <div className="rv-notification-history-empty"><UiIcon name="bell" size={28} />
          <strong>{unreadOnly ? 'Okunmamış Bildirim Yok' : current.empty}</strong><p>{unreadOnly ? 'Hepsini görmek için Yalnız Okunmamış anahtarını kapatın.' : current.hint}</p></div>
        : days.map(({ label, entries }) => {
          const shown = entries.slice(0, Math.max(0, budget))
          budget -= shown.length
          return shown.length > 0 && <section key={label} className="rv-notification-day" aria-label={label}>
            <h4 className="rv-notification-group">{label}</h4>
            {shown.map(entry => entry.rows.length === 1 ? row(entry.rows[0]) : group(entry))}
          </section>
        })}
    </div>
    {/* The notification center keeps every notification for a week, also the ones cleared here. */}
    <div className="rv-notification-center-link"><button type="button" className="rv-notification-go" onClick={() => onNavigate(notificationCenterHref)}><span>Tüm Bildirimler (Son 7 Gün)</span><UiIcon name="arrowRight" size={14} /></button></div>
    {undo.text && <UndoStrip text={undo.text} onUndo={undo.undo} list={listRef} />}
  </div>
}
