import { describe, expect, it } from 'vitest'
import { acknowledgedLine, acknowledgedTitle, bulkSeenCount, errorCounts, groupAcknowledgement, isSeenFailure, isUnseenFailure, readJobAlertsInBell, withCountsMoved, withJobMark } from './job-acknowledgement'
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
    expect(acknowledgedTitle(jobs[1])).toBe('Görüldü: Emre, 01.12.2026 10:00')
  })

  it('counts the unseen failures for Hata and the seen ones apart', () => {
    expect(errorCounts([
      { status: 'DEAD', count: 3 }, { status: 'DEAD', count: 2, acknowledged: true },
      { status: 'BLOCKED', count: 1 }, { status: 'SUCCEEDED', count: 9 },
    ])).toEqual({ unseen: 4, seen: 2 })
  })

  // Owner, 1 Dec 2026: marked failures stay in the list like the rest. The owner asked again on 21 Dec 2026 for a switch
  // that hides them ("Görülenleri Gizle"): it is off by default, so the list still asks for every job unless it is on.
  it('lists the marked failures unless Görülenleri Gizle is on', () => {
    const query = (hideSeen?: boolean) => new URLSearchParams(jobPageQueryString('BLOCKED,DEAD,MANUAL_REVIEW', 'all', { hideSeen }).slice(1))
    expect(query().has('hideSeen')).toBe(false)
    expect(query(false).has('hideSeen')).toBe(false)
    expect(query(true).get('hideSeen')).toBe('true')
  })

  it('marks the cached rows, a model row’s cards and a detail at once, and moves the Hata count between its parts', () => {
    const mark = { at: '2026-12-21T00:59:00Z', by: 'Ravencia Admin' }
    const page = { items: [
      { id: 'a', status: 'BLOCKED', acknowledgedAt: null },
      { id: 'b', status: 'SUCCEEDED', acknowledgedAt: null },
      { id: 'g', status: 'DEAD', acknowledgedAt: null, modelGroup: { cards: [{ job: { id: 'c', status: 'DEAD', acknowledgedAt: null } }, { job: { id: 'd', status: 'SUCCEEDED', acknowledgedAt: null } }] } },
    ] }
    const marked = withJobMark({ pages: [page] }, ['a', 'b', 'c'], mark)
    expect(marked.pages[0].items.map(row => row.acknowledgedAt)).toEqual([mark.at, null, null])
    expect(marked.pages[0].items[0]).toMatchObject({ acknowledgedBy: 'Ravencia Admin' })
    expect(marked.pages[0].items[2].modelGroup!.cards.map(card => card.job.acknowledgedAt)).toEqual([mark.at, null])
    expect(withJobMark(marked.pages[0], ['a'], null).items[0]).toMatchObject({ acknowledgedAt: null, acknowledgedBy: null })
    expect(withJobMark({ job: { id: 'a', status: 'DEAD', acknowledgedAt: null } }, ['a'], mark).job.acknowledgedAt).toBe(mark.at)
    expect(isSeenFailure(marked.pages[0].items[0])).toBe(true)
    expect(acknowledgedLine(marked.pages[0].items[0])).toBe('21.12 03:59, Ravencia Admin')

    const counts = [{ status: 'BLOCKED', jobType: 'PRICE_INVENTORY_SYNC', count: 2 }, { status: 'SUCCEEDED', jobType: 'PRICE_INVENTORY_SYNC', count: 5 }]
    const seen = withCountsMoved(counts, [{ status: 'BLOCKED', jobType: 'PRICE_INVENTORY_SYNC' }, { status: 'SUCCEEDED', jobType: 'PRICE_INVENTORY_SYNC' }], true)
    expect(errorCounts(seen)).toEqual({ unseen: 1, seen: 1 })
    expect(errorCounts(withCountsMoved(seen, [{ status: 'BLOCKED', jobType: 'PRICE_INVENTORY_SYNC' }], false))).toEqual({ unseen: 2, seen: 0 })
  })

  it('counts what Tümü Görüldü would mark from the status counts and the filters', () => {
    const rows = [
      { status: 'BLOCKED', jobType: 'PRICE_INVENTORY_SYNC', count: 3 }, { status: 'DEAD', jobType: 'TRENDYOL_ORDER_SYNC', count: 2 },
      { status: 'BLOCKED', jobType: 'PRICE_INVENTORY_SYNC', count: 4, acknowledged: true }, { status: 'SUCCEEDED', jobType: 'PRICE_INVENTORY_SYNC', count: 9 },
    ]
    const all = () => true
    expect(bulkSeenCount(rows, all, { search: '', status: '', chips: [] })).toBe(5)
    expect(bulkSeenCount(rows, type => type === 'PRICE_INVENTORY_SYNC', { search: '', status: '', chips: [] })).toBe(3)
    expect(bulkSeenCount(rows, all, { search: '', status: 'DEAD', chips: [] })).toBe(2)
    expect(bulkSeenCount(rows, all, { search: '', status: '', chips: ['success'] })).toBe(0)
    expect(bulkSeenCount(rows, all, { search: '', status: '', chips: ['error', 'success'] })).toBe(5)
    expect(bulkSeenCount(rows, all, { search: 'corr', status: '', chips: [] })).toBe(0)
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
