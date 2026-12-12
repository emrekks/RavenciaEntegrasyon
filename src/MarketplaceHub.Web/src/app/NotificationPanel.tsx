import { useEffect, useRef, useState, type RefObject } from 'react'
import { ToneIcon, UiIcon } from '../shared/components'
import './notification-panel.css'
import { describeNotification, notificationItemList, presentNotification } from '../shared/notification-describe'
import { lockPageScroll } from '../shared/hooks/useScrollLock'
import { clearNotificationHistory, markAllNotificationsRead, markNotificationRead, notificationSubjectLabels, type AppNotification } from '../shared/notifications'
import { platformLogoClass, platformLogoSource } from '../shared/platform-logos'
import { formatDateTime, formatIstanbul } from '../shared/format-date'
import { notificationCenterHref } from '../shared/notification-center'
import { NotificationStockReturns } from '../shared/notification-stock-returns'
import { ToastReportView } from '../shared/components/ToastReportView'

type Filter = 'ALL' | 'UNREAD' | 'ERROR'

function relativeTime(iso: string) {
  const created = new Date(iso)
  const minutes = Math.floor((Date.now() - created.getTime()) / 60000)
  if (minutes < 1) return 'Az önce'
  if (minutes < 60) return `${minutes} dk önce`
  return formatIstanbul(created, { hour: '2-digit', minute: '2-digit' })
}

function dayDate(iso: string) {
  return formatIstanbul(iso, { day: 'numeric', month: 'long', weekday: 'long' })
}

// The day of a moment in Istanbul (the card's clock is Istanbul's too), as "2026-11-24": Bugün and Dün never follow the device's time zone.
const istanbulDay = (value: Date) => new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Istanbul', year: 'numeric', month: '2-digit', day: '2-digit' }).format(value)

export function dayLabel(iso: string, now = new Date()) {
  const created = new Date(iso)
  if (istanbulDay(created) === istanbulDay(now)) return 'Bugün'
  if (istanbulDay(created) === istanbulDay(new Date(now.getTime() - 86_400_000))) return 'Dün'
  return formatIstanbul(created, { day: 'numeric', month: 'long' })
}

type ItemProps = { notification: AppNotification; expanded: boolean; onToggle: () => void; onOpen: (href: string) => void }

// One row of the list: a tone tile (the marketplace's logo for a marketplace notification), the title, up to two lines of text,
// a meta line (where it happened · when), and one row of actions under it. Unread: a soft tint and a dot; error: a 3 px edge.
function NotificationItem({ notification, expanded, onToggle, onOpen }: ItemProps) {
  const presentation = presentNotification(notification)
  const unread = !notification.read
  const logo = platformLogoSource(presentation.platformCode)
  const source = [presentation.platformName, presentation.storeName].filter(Boolean).join(' · ') || presentation.area
  const subject = presentation.items.length <= 1 ? presentation.subject : null
  const facts = expanded ? describeNotification(notification) : []
  const itemList = notificationItemList(notification)
  return <article className={`rv-notification-history-item is-${notification.kind} ${unread ? 'is-unread' : 'is-read'}${expanded ? ' is-expanded' : ''}`}>
    <span className="rv-notification-icon" aria-hidden="true">{logo ? <img className={`rv-notification-logo ${platformLogoClass(presentation.platformCode)}`} src={logo} alt="" /> : <ToneIcon kind={notification.kind} size={18} />}</span>
    <div className="rv-notification-history-copy rv-notification-card">
      <div className="rv-notification-history-top">
        <strong className="rv-notification-title">{presentation.title}{presentation.count > 1 && <b className="rv-notification-count" aria-label={`${presentation.count} kez`}>{presentation.count}×</b>}</strong>
        {unread && <i className="rv-notification-unread-dot" aria-label="Okunmadı" />}
      </div>
      {presentation.summary && <p className="rv-notification-text">{presentation.summary}</p>}
      {subject && <p className="rv-notification-subject"><span>{notificationSubjectLabels[subject.kind]}</span><b>{subject.label}</b></p>}
      <div className="rv-notification-meta"><span className="rv-notification-source">{source}</span><time dateTime={notification.createdAt} title={formatDateTime(notification.createdAt)}>{relativeTime(notification.createdAt)}</time></div>
      {expanded && <div className="rv-notification-detail">
        {notification.report && <div className="rv-notification-report"><ToastReportView report={notification.report} /></div>}
        <dl>
          {
            facts.map(fact => <div key={
              fact.label
            }
              className={
              fact.stockReturns ? 'is-list' : undefined
            }>
              <dt>{fact.label}</dt>
              <dd className={
                fact.tone ? `is-${fact.tone}` : undefined
              }>
                {fact.stockReturns ? <NotificationStockReturns orders={fact.stockReturns} /> : fact.href ? <button type="button" className="rv-notification-link" onClick={() => onOpen(fact.href!)}>{fact.value}</button> : fact.value}
              </dd>
            </div>)
          }
          {notification.details?.map((detail, index) => <div key={`${detail.label}:${index}`}><dt>{detail.label}</dt><dd className={detail.tone ? `is-${detail.tone}` : undefined}>{detail.value}</dd></div>)}
        </dl>
        {itemList.total > 1 && <div className="rv-notification-items">
          <span>Etkilenen Kayıtlar · {itemList.total}</span>
          <ul>
            {
              itemList.shown.map((
                item,
                index
              ) => <li key={
                `${item.kind}:${item.id ?? item.label}:${index}`
              }>
                {item.href ? <button type="button" className="rv-notification-link" onClick={() => onOpen(item.href!)}>{item.label}</button> : item.label}
                {item.note && <em className={`is-${item.result}`}> · {item.note}</em>}
              </li>)
            }
            {itemList.more > 0 && <li className="rv-notification-more-items">+{itemList.more} daha</li>}
          </ul>
        </div>}
      </div>}
      <div className="rv-notification-foot">
        {notification.href && <button type="button" className="rv-notification-go" onClick={() => onOpen(notification.href!)}><span>{notification.actionLabel ?? 'Sayfaya Git'}</span><UiIcon name="arrowRight" size={14} /></button>}
        <button type="button" className="rv-notification-more" aria-expanded={expanded} onClick={onToggle}><span>{expanded ? 'Gizle' : 'Ayrıntı'}</span><UiIcon name="chevronDown" size={14} /></button>
        {unread && <button type="button" className="rv-notification-mark-read" onClick={() => markNotificationRead(notification.id)} title="Okundu Olarak İşaretle" aria-label="Okundu Olarak İşaretle"><UiIcon name="circleCheck" size={16} /></button>}
      </div>
    </div>
  </article>
}

// The cards the first frame of an open draws; the rest follow once the panel has opened. Opening with all 20 cards
// (~570 elements) cost one 100+ ms task before the first frame on a 4x slowed phone CPU (style, layout and React work
// grow with every card), so the panel came late and its opening motion stuttered; the first cards already fill the
// panel's whole height on every screen, the rest sit below them.
export const notificationPanelFirstFrameCards = 8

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

type PanelProps = { notifications: AppNotification[]; onNavigate: (href: string) => void; onCleared: () => void }

// The double tick of "Tümünü Okundu Yap".
const DoubleCheck = () => <svg className="ui-icon"
  width="18"
  height="18"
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

export function NotificationPanel({ notifications, onNavigate, onCleared }: PanelProps) {
  const [filter, setFilter] = useState<Filter>('ALL')
  const [expandedId, setExpandedId] = useState<string | null>(null)
  const [confirmClear, setConfirmClear] = useState(false)
  const headingRef = useRef<HTMLDivElement>(null)
  const opened = useOpened(headingRef)
  // On a phone the panel is a sheet over a dimmed page: the page behind does not scroll.
  useEffect(() => (typeof window.matchMedia === 'function' && window.matchMedia('(max-width: 760px)').matches ? lockPageScroll(true) : undefined), [])
  const unread = notifications.filter(notification => !notification.read)
  const errors = notifications.filter(notification => notification.kind === 'error')
  const visible = filter === 'UNREAD' ? unread : filter === 'ERROR' ? errors : notifications
  const groups = Array.from(visible.reduce((map, notification) => {
    const label = dayLabel(notification.createdAt)
    return map.set(label, [...(map.get(label) ?? []), notification])
  }, new Map<string, AppNotification[]>()))
  // Day headers keep their full counts; until the panel has opened only the first cards are drawn under them.
  let budget = opened ? Infinity : notificationPanelFirstFrameCards
  const drawn = groups.flatMap(([label, items]) => {
    if (budget <= 0) return []
    const shown = items.slice(0, budget)
    budget -= shown.length
    return [[label, items, shown] as const]
  })
  const dayKind = (label: string) => label === 'Bugün' ? 'is-today' : label === 'Dün' ? 'is-yesterday' : 'is-older'
  const filters: Array<[Filter, string, number]> = [['ALL', 'Tümü', notifications.length], ['UNREAD', 'Okunmamış', unread.length], ['ERROR', 'Hatalar', errors.length]]

  const open = (notification: AppNotification) => (href: string) => {
    markNotificationRead(notification.id)
    onNavigate(href)
  }
  const emptyText = notifications.length === 0 ? 'Yeni sipariş, fatura ve hata bildirimleri burada görünür.' : filter === 'UNREAD' ? 'Okunmamış bildirim yok.' : 'Hata bildirimi yok.'

  return <div className="rv-notification-panel">
    <div ref={headingRef} className="rv-notification-history-heading">
      <span className="rv-notification-history-title"><strong>Bildirimler</strong>{unread.length > 0 && <b aria-label={`${unread.length} okunmamış bildirim`}>{unread.length}</b>}</span>
      <div className="rv-notification-history-actions">
        <button type="button" className="rv-notification-mark-all" onClick={() => markAllNotificationsRead()} disabled={unread.length === 0} title="Tümünü Okundu Yap" aria-label="Tümünü Okundu Yap"><DoubleCheck /></button>
        <button type="button" className="rv-notification-clear" title="Temizle" aria-label="Temizle" aria-expanded={confirmClear} onClick={() => setConfirmClear(true)} disabled={notifications.length === 0}><UiIcon name="trash" size={18} /></button>
      </div>
    </div>
    {
      confirmClear && <div className="rv-notification-confirm"
        role="alert">
        <span>Bildirim geçmişi temizlensin mi?</span>
        <button type="button" onClick={() => setConfirmClear(false)}>Vazgeç</button>
        <button type="button" className="is-danger" onClick={() => { clearNotificationHistory(); setConfirmClear(false); onCleared() }}>Temizle</button>
      </div>
    }
    <div className="rv-notification-filters rv-nseg" role="tablist" aria-label="Bildirim filtresi">
      {
        filters.map(([
          value,
          label,
          count
        ]) => <button key={
          value
        }
          type="button"
          role="tab"
          aria-selected={
          filter === value
        }
          className={
          filter === value ? 'is-active' : undefined
        }
          onClick={
          () => setFilter(value)
        }>
          <span>{label}</span>
          <b>{count}</b>
        </button>)
      }
    </div>
    {visible.length === 0
      ? <div className="rv-notification-history-empty"><UiIcon name="bell" size={28} /><strong>{notifications.length === 0 ? 'Bildirim Yok' : filter === 'UNREAD' ? 'Okunmamış Bildirim Yok' : 'Hata Bildirimi Yok'}</strong><p>{emptyText}</p></div>
      : <div className="rv-notification-history-list rv-notification-timeline">
        {drawn.map(([label, items, shown]) => <section key={label} className={`rv-notification-day ${dayKind(label)}`} aria-label={label}>
          <h4 className="rv-notification-group"><span>{label}</span><small>{dayDate(items[0].createdAt)}</small><b>{items.length}</b></h4>
          <div className="rv-notification-day-body">
            {
              shown.map(notification => <NotificationItem key={
                notification.id
              }
                notification={
                notification
              }
                expanded={
                expandedId === notification.id
              }
                onToggle={
                () => setExpandedId(current => current === notification.id ? null : notification.id)
              }
                onOpen={
                open(notification)
              } />)
            }
          </div>
        </section>)}
      </div>}
    {/* The notification center keeps every notification for a week, also the ones cleared here. */}
    <div className="rv-notification-center-link"><button type="button" className="rv-notification-go" onClick={() => onNavigate(notificationCenterHref)}><span>Tüm Bildirimler (Son 7 Gün)</span><UiIcon name="arrowRight" size={14} /></button></div>
  </div>
}
