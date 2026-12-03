import { describe, expect, it } from 'vitest'
import { jobCategoryMatcher } from './job-categories'
import { jobStatusSummary } from './job-status-summary'

describe('job status summary', () => {
  const rows = [
    { status: 'DEAD', jobType: 'ORDER_SYNC', count: 2, acknowledged: false },
    { status: 'DEAD', jobType: 'ORDER_SYNC', count: 1, acknowledged: true },
    { status: 'BLOCKED', jobType: 'PRODUCT_SYNC', count: 10, acknowledged: false },
    { status: 'SUCCEEDED', jobType: 'ORDER_SYNC', count: 5, acknowledged: false },
    { status: 'SUCCEEDED', jobType: 'PRODUCT_SYNC', count: 7, acknowledged: false }
  ]

  it('counts only the open category tab, as the list below it shows', () => {
    const summary = jobStatusSummary(rows, jobCategoryMatcher('ORDERS'))
    expect(summary.success).toBe(5)
    expect(summary.error).toBe(2)
  })

  it('leaves failures marked as seen out of Hata and counts them beside it', () => {
    const summary = jobStatusSummary(rows, jobCategoryMatcher('ALL'))
    expect(summary.error).toBe(12)
    expect(summary.seenErrors).toBe(1)
  })
})
