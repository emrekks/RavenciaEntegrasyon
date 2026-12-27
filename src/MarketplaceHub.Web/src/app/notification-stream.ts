import { formatIstanbul } from '../shared/format-date'
import { isNewOrderNotice } from '../shared/notification-kind'
import type { AppNotification } from '../shared/notifications'

// The day of a moment in Istanbul (the row's clock is Istanbul's too), as "2026-11-24": Bugün and Dün never follow the device's time zone.
const istanbulDay = (value: Date) => new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Istanbul', year: 'numeric', month: '2-digit', day: '2-digit' }).format(value)

export function dayLabel(iso: string, now = new Date()) {
  const created = new Date(iso)
  if (istanbulDay(created) === istanbulDay(now)) return 'Bugün'
  if (istanbulDay(created) === istanbulDay(new Date(now.getTime() - 86_400_000))) return 'Dün'
  return formatIstanbul(created, { day: 'numeric', month: 'long' })
}

/** One line of the bell: a notification, or the "Yeni Sipariş" notices that came one after another as one line that opens. */
export type StreamEntry = { key: string; rows: AppNotification[] }
export type StreamDay = { label: string; entries: StreamEntry[] }

/**
 * The bell's rows as one stream, newest first, under their days. With `groupOrders` two or more new-order notices of one day with
 * nothing between them become one entry, so the order of the stream never breaks. Its key is the oldest one's id: a newer order
 * joins the open entry instead of closing it.
 */
export function notificationStream(notifications: AppNotification[], groupOrders: boolean, now = new Date()): StreamDay[] {
  const days: StreamDay[] = []
  let orders: StreamEntry | null = null
  for (const notification of [...notifications].sort((left, right) => Date.parse(right.createdAt) - Date.parse(left.createdAt))) {
    const label = dayLabel(notification.createdAt, now)
    let day = days.at(-1)
    if (day?.label !== label) { day = { label, entries: [] }; days.push(day); orders = null }
    const order = groupOrders && isNewOrderNotice(notification)
    if (order && orders) { orders.rows.push(notification); orders.key = notification.id; continue }
    const entry = { key: notification.id, rows: [notification] }
    orders = order ? entry : null
    day.entries.push(entry)
  }
  return days
}
