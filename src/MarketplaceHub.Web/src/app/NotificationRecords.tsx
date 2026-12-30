import { useState } from 'react'
import { notificationItemGroups, type NotificationItemGroup } from '../shared/notification-items'
import type { AppNotification } from '../shared/notifications'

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
export function StoredRecords({ notification, heading, onOpen }: { notification: AppNotification; heading?: string; onOpen: (href: string) => void }) {
  const [all, setAll] = useState(false)
  const list = notificationItemGroups(notification, all ? Infinity : undefined)
  return <div className="rv-notification-items">
    <div className="rv-notification-items-head"><span>Etkilenen Kayıtlar</span>{heading && <b>{heading}</b>}</div>
    <ul>{list.groups.map(group => <ItemRow key={group.key} group={group} onOpen={onOpen} />)}</ul>
    {list.more > 0 && <button type="button" className="rv-notification-go rv-notification-more-items" onClick={() => setAll(true)}>{list.more} Kayıt Daha Göster</button>}
  </div>
}
