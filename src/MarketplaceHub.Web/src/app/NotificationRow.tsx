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

// The logo files are 192 px: a browser that shrinks one to the 40 px tile in a hurry smears its thin letters. public/platforms/tile holds each
// at the tile's exact size on a 100, 125, 150 and 200% screen (the same picture, resampled and sharpened); a denser one takes the file itself, and so does
// E-Faturam's mark, which is drawn smaller than its tile.
const logoSizes = (source: string) => source.includes('efaturam') ? undefined
  : [40, 50, 60, 80].map(size => `${source.replace(/(\w+)\.webp/u, `tile/$1-${size}.webp`)} ${size}w, `).join('') + `${source} 192w`

// The marketplace's logo (or what the notice is about) with the kind as a small round badge on its corner: nothing else of a row tells it.
function Tile({ kind, platformCode, children }: { kind: BellKind; platformCode: string | null; children: ReactNode }) {
  const logo = platformLogoSource(platformCode)
  return <span className="rv-notification-tile" aria-hidden="true">
    <span className="rv-notification-icon">{logo
      ? <img className={`rv-notification-logo ${platformLogoClass(platformCode)}`} src={logo} srcSet={logoSizes(logo)} sizes="40px" alt="" />
      : children}</span>
    <i className={`rv-notification-kind is-${kind.toLowerCase()}`}><BellKindIcon kind={kind} /></i>
  </span>
}

type LineProps = {
  kind: BellKind
  createdAt: string
  /** What stands on the tile where there is no marketplace. */
  mark: ReactNode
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

/** One row of a bell, the shop's or the Admin Paneli's. */
export function Line({ kind, createdAt, mark, unread, title, name, text, platformCode, expanded, onToggle, onToggleRead, children }: LineProps) {
  const action = unread ? 'Okundu Yap' : 'Okunmadı Yap'
  // eslint-disable-next-line jsx-a11y/click-events-have-key-events, jsx-a11y/no-noninteractive-element-interactions -- the whole row is a press target; its button is the keyboard control
  return <article className={`rv-notification-history-item ${unread ? 'is-unread' : 'is-read'}${expanded ? ' is-expanded' : ''}`} onClick={event => { if (pressesRow(event)) onToggle() }}>
    <Tile kind={kind} platformCode={platformCode}>{mark}</Tile>
    <button type="button" className="rv-notification-open" aria-expanded={expanded}>
      <span className="sr-only">{kindNames[kind]}{unread ? ', Okunmamış' : ''}: </span>
      <strong className="rv-notification-title">{title}</strong>
      <span className="rv-notification-text">{text}</span>
    </button>
    <time dateTime={createdAt} title={formatDateTime(createdAt)}>{shortTime(createdAt)}</time>
    <button type="button" className="rv-notification-mark" title={action} aria-label={`${name}: ${action}`} onClick={onToggleRead}><i aria-hidden="true" /></button>
    {children}
  </article>
}

const lineOf = (notification: AppNotification) => ({ kind: bellKind(notification), createdAt: notification.createdAt, mark: <UiIcon name={categoryIcons[notificationCategory(notification)] ?? 'bell'} size={20} /> })

export type RowProps = { notification: AppNotification; expanded: boolean; onToggle: () => void; onToggleRead: () => void; onOpen: (href: string) => void; onRemove: () => void }

/** One notification: two lines, the same for every kind; pressed, it opens its Ayrıntı in place with the way to its page and Kaldır. */
export function NotificationRow({ notification, expanded, onToggle, onToggleRead, onOpen, onRemove }: RowProps) {
  const { title, summary, platformCode, platformName, storeName, area, count, items, subject: about } = presentNotification(notification)
  const newOrder = isNewOrderNotice(notification)
  const subject = items.length <= 1 && !newOrder ? about : null
  // "Trendyol'dan 1 yeni sipariş geldi." says no more than the title and the logo do: the order's number does.
  const text = !newOrder ? summary : about ? `Sipariş No ${about.label}` : `${newOrderCount(notification)} sipariş`
  const place = platformName ?? storeName
  return <Line {...lineOf(notification)}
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
    <Line {...lineOf(latest)}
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
