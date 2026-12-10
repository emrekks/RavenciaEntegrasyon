import { describe, expect, it } from 'vitest'
import { acknowledgedTitle, errorCounts, groupAcknowledgement, isUnseenFailure, readJobAlertsInBell } from './job-acknowledgement'
import { appendNotification, readNotificationHistory } from '../../shared/notifications'
import { jobPageQueryString } from './job-list-query'

describe('"Görüldü Olarak İşaretle" in İşlem Takibi', () => {
  it('marks only failed jobs, and a group marks its unseen failed cards', () => {
    const jobs = [
      { id: 'a', status: 'DEAD', acknowledgedAt: null },
      { id: 'b', status: 'BLOCKED', acknowledgedAt: '2026-12-01T07:00:00Z', acknowledgedBy: 'Emre' },
      { id: 'c', status: 'MANUAL_REVIEW' },
      { id: 'd', status: 'RETRY_SCHEDULED' },
      { id: 'e', status: 'SUCCEEDED' },
    ]
    expect(jobs.filter(isUnseenFailure).map(job => job.id)).toEqual(['a', 'c'])
    expect(groupAcknowledgement(jobs)).toEqual({ unseen: ['a', 'c'], seen: ['b'] })
    expect(acknowledgedTitle(jobs[1])).toBe('Görüldü · Emre, 01.12.2026 10:00')
  })

  it('counts the unseen failures for Hata and the seen ones apart', () => {
    expect(errorCounts([
      { status: 'DEAD', count: 3 }, { status: 'DEAD', count: 2, acknowledged: true },
      { status: 'BLOCKED', count: 1 }, { status: 'SUCCEEDED', count: 9 },
    ])).toEqual({ unseen: 4, seen: 2 })
  })

  // Owner, 1 Dec 2026: marked failures stay in the list like the rest, only the "Görüldü" chip tells them apart.
  it('never leaves the marked failures out of the list', () => {
    expect(new URLSearchParams(jobPageQueryString('BLOCKED,DEAD,MANUAL_REVIEW', 'all').slice(1)).has('unseen')).toBe(false)
  })

  it('reads the marked job’s alert in this browser’s bell, and nothing else', () => {
    localStorage.clear()
    appendNotification({ title: 'İş Durdu', message: 'Hepsiburada ürün güncelleme durdu.', kind: 'error', record: true, target: { href: '/jobs?ara=job-1', label: 'İşe Git' } })
    const [entry] = readNotificationHistory()
    // A server job alert carries its key as its id; a local entry stands in for it here.
    localStorage.setItem(
      Object.keys(localStorage).find(key => key.includes('notification'))!,
      JSON.stringify([{ ...entry, id: 'job-alert:20261201:abc' }, { ...entry, id: 'job-alert:20261201:def', href: '/jobs?ara=job-2', message: 'Trendyol fiyat gönderimi durdu.', groupKey: 'job-alert:20261201:def' }])
    )
    readJobAlertsInBell(['job-1'])
    expect(readNotificationHistory().map(item => [item.id, item.read])).toEqual([['job-alert:20261201:abc', true], ['job-alert:20261201:def', false]])
  })
})
