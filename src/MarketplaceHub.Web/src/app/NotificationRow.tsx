import { type MouseEvent, type ReactNode } from 'react'
import { UiIcon } from '../shared/components'
import type { UiIconName } from '../shared/components/UiIcon'
import { formatDateTime, formatIstanbul } from '../shared/format-date'
import { notificationCategory, type NotificationCategory } from '../shared/notification-center'
import { presentNotification } from '../shared/notification-describe'
import { bellKind, isNewOrderNotice, newOrderCount, type BellKind } from '../shared/notification-kind'
import { notificationSubjectLabels, type AppNotification } from '../shared/notifications'
import { platformLogoClass, platformLogoSource } from '../shared/platform-logos'
import { noticeRunId } from '../shared/notice-run-id'
import { NotificationDetail } from './NotificationDetail'
import { BellKindIcon } from './BellKindIcon'

function shortTime(iso: string) {
  const minutes = Math.floor((Date.now() - Date.parse(iso)) / 60000)
  if (minutes < 1) return 'Şimdi'
  if (minutes < 60) return `${minutes} dk`
  return formatIstanbul(iso, { hour: '2-digit', minute: '2-digit' })
}

const kindNames: Record<BellKind, string> = { PROBLEM: 'Sorun', ORDER: 'Sipariş', INFO: 'Bilgi' }
const categoryIcons: Partial<Record<NotificationCategory, UiIconName>> = {
  ORDER: 'orders', PACKAGE: 'truck', INVOICE: 'invoice', RETURN: 'returns', PRODUCT: 'products', CONNECTION: 'platforms', JOB: 'jobs', MAPPING: 'mappings', QUESTION: 'questions', ACCOUNT: 'settings'
}

// The logo files are 192 px: a browser that shrinks one to the 36 px tile in a hurry smears its thin letters. public/platforms/tile holds each
// at the tile's exact size on a 100, 125, 150 and 200% screen (the same picture, resampled well); a denser one takes the file itself, and so does
// E-Faturam's mark, which is drawn smaller than its tile.
const logoSizes = (source: string) => source.includes('efaturam') ? undefined : [...[36, 45, 54, 72].map(size => `${source.replace('/platforms/', '/platforms/tile/').replace('.webp', `-${size}.webp`)} ${size}w`), `${source} 192w`].join(', ')

// The marketplace's logo (or what the notice is about) with the kind as a small round badge on its corner: nothing else of a row tells it.
function Tile({ notification, platformCode }: { notification: AppNotification; platformCode: string | null }) {
  const logo = platformLogoSource(platformCode)
  const kind = bellKind(notification)
  return <span className="rv-notification-tile" aria-hidden="true">
    <span className="rv-notification-icon">{logo
      ? <img className={`rv-notification-logo ${platformLogoClass(platformCode)}`} src={logo} srcSet={logoSizes(logo)} sizes="36px" alt="" />
      : <UiIcon name={categoryIcons[notificationCategory(notification)] ?? 'bell'} size={20} />}</span>
    <i className={`rv-notification-kind is-${kind.toLowerCase()}`}><BellKindIcon kind={kind} /></i>
  </span>
}

type LineProps = {
  notification: AppNotification
  unread: boolean
  title: ReactNode
  /** The title as plain words, for the read button's name. */
  name: string
  text: ReactNode
  platformCode: string | null
  expanded: boolean
  onToggle: () => void
  onToggleRead: () => void
  children?: ReactNode
}

// The whole row answers a press, not only its words (owner, 27 Dec 2026). The row's button carries it for the keyboard and screen readers;
// a press on another button of the row is that button's own, and dragging over the Ayrıntı to copy it does not close the row.
function pressesRow(event: MouseEvent<HTMLElement>) {
  const control = (event.target as Element).closest('button, a')
  if (control) return control.classList.contains('rv-notification-open')
  // A press clears whatever was selected before it, so a selection here was made by this very drag.
  return window.getSelection()?.isCollapsed ?? true
}

function Line({ notification, unread, title, name, text, platformCode, expanded, onToggle, onToggleRead, children }: LineProps) {
  const action = unread ? 'Okundu Yap' : 'Okunmadı Yap'
  // eslint-disable-next-line jsx-a11y/click-events-have-key-events, jsx-a11y/no-noninteractive-element-interactions -- the whole row is a press target; its button is the keyboard control
  return <article className={`rv-notification-history-item ${unread ? 'is-unread' : 'is-read'}${expanded ? ' is-expanded' : ''}`} onClick={event => { if (pressesRow(event)) onToggle() }}>
    <Tile notification={notification} platformCode={platformCode} />
    <button type="button" className="rv-notification-open" aria-expanded={expanded}>
      <span className="sr-only">{kindNames[bellKind(notification)]}{unread ? ', Okunmamış' : ''}: </span>
      <strong className="rv-notification-title">{title}</strong>
      <span className="rv-notification-text">{text}</span>
    </button>
    <time dateTime={notification.createdAt} title={formatDateTime(notification.createdAt)}>{shortTime(notification.createdAt)}</time>
    <button type="button" className="rv-notification-mark" title={action} aria-label={`${name}: ${action}`} onClick={onToggleRead}><i aria-hidden="true" /></button>
    {children}
  </article>
}

export type RowProps = { notification: AppNotification; expanded: boolean; onToggle: () => void; onToggleRead: () => void; onOpen: (href: string) => void; onRemove: () => void }

/** One notification: two lines, the same for every kind; pressed, it opens its Ayrıntı in place with the way to its page and Kaldır. */
export function NotificationRow({ notification, expanded, onToggle, onToggleRead, onOpen, onRemove }: RowProps) {
  const { title, summary, platformCode, platformName, storeName, area, count, items, subject: about } = presentNotification(notification)
  const newOrder = isNewOrderNotice(notification)
  const subject = items.length <= 1 && !newOrder ? about : null
  // "Trendyol'dan 1 yeni sipariş geldi." says no more than the title and the logo do: the order's number does.
  const text = !newOrder ? summary : about ? `Sipariş No ${about.label}` : `${newOrderCount(notification)} sipariş`
  const place = platformName ?? storeName
  return <Line notification={notification}
    unread={!notification.read}
    name={title}
    title={<><span>{title}</span>{count > 1 && <b className="rv-notification-count" aria-label={`${count} kez`}>{count}×</b>}</>}
    // The logo names the marketplace: the line is one plain sentence, no "Trendyol: …" before it (owner, 27 Dec 2026).
    text={<>{place && text && !text.includes(place) && <span className="sr-only">{place} </span>}{text || place || area}</>}
    platformCode={platformCode}
    expanded={expanded}
    onToggle={onToggle}
    onToggleRead={onToggleRead}>
    {expanded && <div className={`rv-notification-more${noticeRunId(notification.id) ? ' is-wide' : ''}`}>
      {subject && <p className="rv-notification-subject"><span>{notificationSubjectLabels[subject.kind]}</span><b>{subject.label}</b></p>}
      <NotificationDetail notification={notification} onOpen={onOpen} />
      <div className="rv-notification-foot">
        {notification.href && <button type="button" className="rv-notification-go" onClick={() => onOpen(notification.href!)}><span>{notification.actionLabel ?? 'Sayfaya Git'}</span><UiIcon name="arrowRight" size={14} /></button>}
        <button type="button" className="rv-notification-remove" onClick={onRemove}><UiIcon name="trash" size={15} /><span>Kaldır</span></button>
      </div>
    </div>}
  </Line>
}

type GroupProps = { rows: AppNotification[]; expanded: boolean; onToggle: () => void; onToggleRead: () => void; children: ReactNode }

/** New orders that came one after another, as one row that opens: "5 Yeni Sipariş" and the marketplaces they came from. */
export function NewOrderGroup({ rows, expanded, onToggle, onToggleRead, children }: GroupProps) {
  const [latest] = rows
  const shown = rows.map(presentNotification)
  const name = `${rows.reduce((total, row) => total + newOrderCount(row), 0)} Yeni Sipariş`
  return <div className="rv-notification-orders">
    <Line notification={latest}
      unread={rows.some(row => !row.read)}
      name={name}
      title={<><span>{name}</span><UiIcon name="chevronDown" size={15} /></>}
      text={[...new Set(shown.map(row => row.platformName ?? row.storeName ?? 'Diğer'))].join(', ')}
      platformCode={shown[0].platformCode}
      expanded={expanded}
      onToggle={onToggle}
      onToggleRead={onToggleRead} />
    {expanded && <div className="rv-notification-orders-rows">{children}</div>}
  </div>
}
