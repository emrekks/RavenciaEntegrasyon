import { describe, expect, it } from 'vitest'
import { acknowledgedTitle, errorCounts, groupAcknowledgement, isUnseenFailure } from './job-acknowledgement'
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

  it('asks the server for the unseen failures only when told', () => {
    expect(new URLSearchParams(jobPageQueryString('DEAD', 'all', { unseen: true }).slice(1)).get('unseen')).toBe('true')
    expect(new URLSearchParams(jobPageQueryString('DEAD', 'all').slice(1)).get('unseen')).toBeNull()
  })
})
