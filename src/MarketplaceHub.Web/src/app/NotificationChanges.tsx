import { formatIstanbul } from '../shared/format-date'
import type { AppNotification } from '../shared/notifications'
import type { NotificationChangeTable } from '../shared/notification-changes'
import './notification-changes.css'

// A save's before/after table (the quick edit window): a header row a colour, a row a size, the change as a small coloured pill.
function ChangeTable({ table }: { table: NotificationChangeTable }) {
  return <table className="rv-notification-changes">
    <thead><tr><th scope="col">Beden</th><th scope="col">Önce</th><th scope="col">Sonra</th><th scope="col">Değişim</th></tr></thead>
    {table.groups.map((group, index) => <tbody key={`${group.title}:${index}`}>
      {group.title && <tr className="rv-notification-changes-group"><th scope="rowgroup" colSpan={4}>{group.title}</th></tr>}
      {group.rows.map((row, rowIndex) => <tr key={`${row.label}:${rowIndex}`} title={row.hint}>
        <th scope="row">{row.label}</th><td>{row.before}</td>
        <td>{row.after}</td>
        <td>{row.change && <span className={`rv-notification-pill${row.tone ? ` is-${row.tone}` : ''}`}>{row.change}</span>}</td></tr>)}
    </tbody>)}
    {table.more ? <tbody><tr><td colSpan={4} className="rv-notification-changes-more">+{table.more} varyant daha</td></tr></tbody> : null}
  </table>
}

/** A saved quick edit's Ayrıntı: the table and one muted sentence (who, with what, when). */
export function NotificationChanges({ notification, table }: { notification: AppNotification; table: NotificationChangeTable }) {
  return <>
    <ChangeTable table={table} />
    <p className="rv-notification-who">{notification.actor ?? 'Panel'}, {notification.operation ?? 'Hızlı Düzenleme'} ile kaydetti, {formatIstanbul(new Date(notification.createdAt), { hour: '2-digit', minute: '2-digit' })}.</p>
  </>
}
