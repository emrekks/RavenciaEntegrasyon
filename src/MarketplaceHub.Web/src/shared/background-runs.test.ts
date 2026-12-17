import { beforeEach, describe, expect, it } from 'vitest'
import { backgroundRunPrefix, backgroundRunProgress, rememberStartedRun, takeStartedRun } from './background-runs'
import { isServerNoticeKey, readNotificationHistory, syncNewOrderNotices } from './notifications'

// The end of a bulk return decision (owner, 17 Dec 2026): the server's one notice reaches the bell like the other server
// notices, told by its severity, and as a toast only in the browser that started the run.
describe('background runs', () => {
  beforeEach(() => localStorage.clear())

  it('brings the end notice into the bell with its severity, title, link and the returns not decided', () => {
    expect(isServerNoticeKey(`${backgroundRunPrefix}abc`)).toBe(true)
    const payload = JSON.stringify({ operation: 'Toplu iade kabulü', items: [{ kind: 'return', id: 'r2', label: '#200', href: '/returns/r2', result: 'error', reason: 'Pazaryeri kararı kabul etmedi.' }] })
    syncNewOrderNotices([{ clientKey: `${backgroundRunPrefix}run1`, severity: 'ERROR', title: 'Toplu İade Kabulü Kısmen Tamamlandı', message: '1 iade onaylandı, 1 iade onaylanamadı: #200 (Pazaryeri kararı kabul etmedi).',
      href: '/returns?status=ACTION_REQUIRED', actionLabel: 'İadelere Git', payload, createdAt: new Date().toISOString(), updatedAt: new Date().toISOString() }])
    const notice = readNotificationHistory().find(item => item.id === `${backgroundRunPrefix}run1`)!
    expect({ kind: notice.kind, title: notice.title, href: notice.href, actionLabel: notice.actionLabel, operation: notice.operation }).toEqual({
      kind: 'error', title: 'Toplu İade Kabulü Kısmen Tamamlandı', href: '/returns?status=ACTION_REQUIRED', actionLabel: 'İadelere Git', operation: 'Toplu iade kabulü'
    })
    expect(notice.items?.map(item => [item.label, item.result])).toEqual([['#200', 'error']])
  })

  it('shows the end as a toast only once and only for a run this browser started', () => {
    rememberStartedRun('0193F1B2-0000-7000-8000-000000000001')
    expect(takeStartedRun(`${backgroundRunPrefix}someoneelse`)).toBe(false)
    expect(takeStartedRun(`${backgroundRunPrefix}0193f1b2000070008000000000000001`)).toBe(true)
    expect(takeStartedRun(`${backgroundRunPrefix}0193f1b2000070008000000000000001`)).toBe(false)
  })

  it('counts every item that has its result as done', () => {
    expect(backgroundRunProgress({ total: 12, succeeded: 4, failed: 1, unknown: 2 })).toEqual({ done: 7, total: 12, percent: 58 })
  })
})
