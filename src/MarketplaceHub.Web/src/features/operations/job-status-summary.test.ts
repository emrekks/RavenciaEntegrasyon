import { describe, expect, it } from 'vitest'
import { jobCategoryMatcher } from './job-categories'
import { jobCountTotal, jobStatusSummary } from './job-status-summary'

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

describe('jobCountTotal', () => {
  const rows = [
    { status: 'SUCCEEDED', jobType: 'TRENDYOL_ORDER_SYNC', count: 5 },
    { status: 'DEAD', jobType: 'TRENDYOL_ORDER_SYNC', count: 2, acknowledged: true },
    { status: 'LEASED', jobType: 'PRICE_INVENTORY_SYNC', count: 3 }
  ]
  it('counts the jobs of the open tab and the picked status chips', () => {
    expect(jobCountTotal(rows, () => true, [])).toBe(10)
    expect(jobCountTotal(rows, type => type === 'TRENDYOL_ORDER_SYNC', [])).toBe(7)
    expect(jobCountTotal(rows, () => true, ['error'])).toBe(2)
    expect(jobCountTotal(rows, () => true, ['success', 'running'])).toBe(8)
  })
})
