import { Suspense, useState } from 'react'
import { lazyPage } from '../shared/lazy-page'
import { UiIcon } from '../shared/components'
import { describeNotification, notificationItemGroups, type NotificationItemGroup } from '../shared/notification-describe'
import type { AppNotification } from '../shared/notifications'
import { NotificationStockReturns } from '../shared/notification-stock-returns'
import { noticeRunId } from '../shared/notice-run-id'
import { ToastReportView } from '../shared/components/ToastReportView'

// A saved quick edit's Ayrıntı (its table and its CSS) is fetched only when such an entry is opened.
const NotificationChanges = lazyPage(() => import('./NotificationChanges').then(module => ({ default: module.NotificationChanges })))
// So are the records of a bulk run (invoices, return decisions).
const RunResults = lazyPage(() => import('../shared/RunResults').then(module => ({ default: module.RunResults })))

// Where, who and when are small facts: two to a row under the rest, so the sentence and the result lead.
const smallFacts = new Set(['Platform', 'Mağaza', 'Bölüm', 'İşlem', 'Başlatan', 'Kullanıcı', 'Kaynak', 'Süre', 'Zaman'])

/** The note lines of a row's records that did not simply succeed: one line per distinct note. */
function groupNotes(group: NotificationItemGroup) {
  const notes = new Map<string, string>()
  for (const entry of group.entries) if (entry.note && entry.result !== 'success') notes.set(entry.note, entry.result ?? '')
  return [...notes]
}

function ItemRow({ group, onOpen }: { group: NotificationItemGroup; onOpen: (href: string) => void }) {
  const [first] = group.entries
  const many = group.entries.length > 1
  const label = group.code ? `${group.name} (${group.code})` : group.name
  return <li className="rv-notification-item">
    <div className="rv-notification-item-head">
      {!many && first.href
        ? <button type="button" className="rv-notification-link rv-notification-item-name" title={label} onClick={() => onOpen(first.href!)}>{group.name}</button>
        : <span className="rv-notification-item-name" title={label}>{group.name}</span>}
      {group.code && <span className="rv-notification-item-code">{group.code}</span>}
      {!many && first.note && <em className={`is-${first.result}`}>{first.note}</em>}
    </div>
    {many && <div className="rv-notification-item-chips">
      <span>{group.colours ? `${group.entries.length} renk` : `${group.entries.length} kayıt`}</span>
      {group.entries.map((entry, index) => {
        const text = entry.colour ?? String(index + 1)
        const title = [entry.colour ?? `Kayıt ${index + 1}`, entry.note].filter(Boolean).join(': ')
        return entry.href
          ? <button key={`${entry.id ?? text}:${index}`} type="button" className={entry.result === 'error' ? 'is-error' : undefined} title={title} aria-label={title} onClick={() => onOpen(entry.href!)}>{text}</button>
          : <span key={`${entry.id ?? text}:${index}`}>{text}</span>
      })}
    </div>}
    {many && groupNotes(group).map(([note, result]) => <p key={note} className={`rv-notification-item-note${result ? ` is-${result}` : ''}`}>{note}</p>)}
  </li>
}

// The records the notice itself keeps: the ones that did not succeed first, ten of them and the rest on a press.
function StoredRecords({ notification, heading, onOpen }: { notification: AppNotification; heading?: string; onOpen: (href: string) => void }) {
  const [all, setAll] = useState(false)
  const list = notificationItemGroups(notification, all ? Infinity : undefined)
  if (list.total <= 1) return null
  return <div className="rv-notification-items">
    <div className="rv-notification-items-head"><span>Etkilenen Kayıtlar</span>{heading && <b>{heading}</b>}</div>
    <ul>{list.groups.map(group => <ItemRow key={group.key} group={group} onOpen={onOpen} />)}</ul>
    {list.more > 0 && <button type="button" className="rv-notification-go rv-notification-more-items" onClick={() => setAll(true)}>{list.more} Kayıt Daha Göster</button>}
  </div>
}

/**
 * The open Ayrıntı of a notification: its report, the sentence, the result rows, the affected records (a model's colour
 * cards as one row with a link per colour), the small facts in two columns and the way to the job.
 */
export function NotificationDetail({ notification, onOpen }: { notification: AppNotification; onOpen: (href: string) => void }) {
  // A saved quick edit: the table and one muted sentence say it all (who, with what, when); the product's button is the card's own.
  if (notification.changes) return <div className="rv-notification-detail"><Suspense fallback={null}><NotificationChanges notification={notification} table={notification.changes} /></Suspense></div>
  const facts = describeNotification(notification)
  const runId = noticeRunId(notification.id)
  const records = (notification.items?.length ?? 0) > 1 ? facts.find(fact => fact.label === 'Etkilenen Kayıt') : undefined
  const lead = facts.find(fact => fact.label === 'Açıklama')
  const job = facts.find(fact => fact.label === 'İlgili İş')
  const small = facts.filter(fact => smallFacts.has(fact.label))
  const rows = facts.filter(fact => fact !== records && fact !== lead && fact !== job && !small.includes(fact))
  const details = notification.details ?? []
  // What the notice itself keeps; a bulk run's records are read as they stand now and take its place.
  const stored = <>
    {(rows.length > 0 || details.length > 0) && <dl>
      {rows.map(fact => <div key={fact.label} className={fact.stockReturns ? 'is-list' : undefined}>
        <dt>{fact.label}</dt>
        <dd className={fact.tone ? `is-${fact.tone}` : undefined}>
          {fact.stockReturns ? <NotificationStockReturns orders={fact.stockReturns} /> : fact.href ? <button type="button" className="rv-notification-link" onClick={() => onOpen(fact.href!)}>{fact.value}</button> : fact.value}
        </dd>
      </div>)}
      {details.map((detail, index) => <div key={`${detail.label}:${index}`}><dt>{detail.label}</dt><dd className={detail.tone ? `is-${detail.tone}` : undefined}>{detail.value}</dd></div>)}
    </dl>}
    <StoredRecords notification={notification} heading={records?.value} onOpen={onOpen} />
  </>
  return <div className="rv-notification-detail">
    {notification.report && <div className="rv-notification-report"><ToastReportView report={notification.report} /></div>}
    {lead && <p className="rv-notification-lead">{lead.value}</p>}
    {runId ? <Suspense fallback={null}><RunResults runId={runId} onOpen={onOpen} fallback={stored} /></Suspense> : stored}
    {small.length > 0 && <dl className="rv-notification-small-facts">
      {small.map(fact => <div key={fact.label} className={fact.label === 'Zaman' ? 'is-wide' : undefined}><dt>{fact.label}</dt><dd title={fact.value}>{fact.value}</dd></div>)}
    </dl>}
    {job?.href && <button type="button" className="rv-notification-go" onClick={() => onOpen(job.href!)}><span>{job.value}</span><UiIcon name="arrowRight" size={14} /></button>}
  </div>
}
