import { describe, expect, it } from 'vitest'
import type { AppNotification } from '../shared/notifications'
import { notificationStream } from './notification-stream'

const now = new Date('2026-12-27T09:00:00Z') // 12:00 in Istanbul
const entry = (id: string, createdAt: string): AppNotification => ({ id, message: id, kind: 'info', createdAt, read: false })
const shape = (rows: AppNotification[], groupOrders = true) => notificationStream(rows, groupOrders, now).map(day => [day.label, day.entries.map(item => item.rows.map(({ id }) => id).join('+'))])

describe('the bell as one stream', () => {
  it('runs newest first under its Istanbul days, whatever order the history holds', () => {
    expect(shape([entry('b', '2026-12-26T21:30:00Z'), entry('a', '2026-12-27T08:00:00Z'), entry('d', '2026-12-20T08:00:00Z'), entry('c', '2026-12-26T20:30:00Z')]))
      .toEqual([['Bugün', ['a', 'b']], ['Dün', ['c']], ['20 Aralık', ['d']]])
  })

  it('folds two or more new-order notices only when nothing came between them and they are of one day', () => {
    const rows = [entry('new-orders:1', '2026-12-27T08:00:00Z'), entry('x', '2026-12-27T07:00:00Z'), entry('new-orders:2', '2026-12-27T06:00:00Z'), entry('new-orders:3', '2026-12-27T05:00:00Z'),
      entry('new-orders:4', '2026-12-26T20:00:00Z'), entry('cancelled-orders:5', '2026-12-26T19:00:00Z'), entry('new-orders:6', '2026-12-26T18:00:00Z')]
    expect(shape(rows)).toEqual([['Bugün', ['new-orders:1', 'x', 'new-orders:2+new-orders:3']], ['Dün', ['new-orders:4', 'cancelled-orders:5', 'new-orders:6']]])
    expect(shape(rows, false).flatMap(([, entries]) => entries)).toHaveLength(7)
  })

  it('names a fold by its oldest order, so a newer one joins it as it is', () => {
    const [second, first] = [entry('new-orders:2', '2026-12-27T07:00:00Z'), entry('new-orders:1', '2026-12-27T06:00:00Z')]
    const key = (rows: AppNotification[]) => notificationStream(rows, true, now)[0].entries[0].key
    expect(key([second, first])).toBe('new-orders:1')
    expect(key([entry('new-orders:3', '2026-12-27T08:00:00Z'), second, first])).toBe('new-orders:1')
  })
})
