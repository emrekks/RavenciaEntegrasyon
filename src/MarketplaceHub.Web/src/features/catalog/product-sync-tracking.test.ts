import { describe, expect, it } from 'vitest'
import { activeProductSyncJobs, isActiveProductSyncJob, productSyncJobsFinished, splitProductImportStarts } from './product-sync-tracking'

describe('product sync tracking', () => {
  it('tracks pending, leased, and retry-scheduled catalog imports', () => {
    for (const status of ['PENDING', 'LEASED', 'RETRY_SCHEDULED']) {
      expect(isActiveProductSyncJob({ jobType: 'PRODUCT_SYNC', status })).toBe(true)
    }
  })

  it('matches job type and status without depending on UI connection selection or letter case', () => {
    expect(isActiveProductSyncJob({ jobType: ' shopify_product_sync ', status: 'pending' })).toBe(true)
    expect(isActiveProductSyncJob({ jobType: ' hepsiburada_product_sync ', status: 'pending' })).toBe(true)
  })

  it('does not treat completed or unrelated jobs as active product imports', () => {
    const jobs = [
      { id: 'done', jobType: 'PRODUCT_SYNC', status: 'SUCCEEDED' },
      { id: 'blocked', jobType: 'SHOPIFY_PRODUCT_SYNC', status: 'BLOCKED' },
      { id: 'other', jobType: 'TRENDYOL_ORDER_SYNC', status: 'PENDING' },
      { id: 'active', jobType: 'PRODUCT_SYNC', status: 'LEASED' }
    ]

    expect(activeProductSyncJobs(jobs).map(job => job.id)).toEqual(['active'])
  })

  it('waits for every queued product import to become terminal before refreshing', () => {
    const jobs = [
      { id: 'one', jobType: 'HEPSIBURADA_PRODUCT_SYNC', status: 'SUCCEEDED' },
      { id: 'two', jobType: 'PRODUCT_SYNC', status: 'LEASED' }
    ]

    expect(productSyncJobsFinished(['one', 'two'], jobs)).toBe(false)
    expect(productSyncJobsFinished(['one'], jobs)).toBe(true)
    expect(productSyncJobsFinished(['missing'], jobs)).toBe(false)
  })

  it('keeps the started imports when another connection refuses, and names the refused ones', () => {
    const results: PromiseSettledResult<{ jobId: string }>[] = [
      { status: 'fulfilled', value: { jobId: 'job-a' } },
      { status: 'rejected', reason: new Error('Bağlantı kapalı.') },
      { status: 'fulfilled', value: { jobId: 'job-c' } }
    ]
    const split = splitProductImportStarts(['a', 'b', 'c'], results, id => ({ b: 'N11 Mağaza' })[id] ?? id)

    expect(split.jobIds).toEqual(['job-a', 'job-c'])
    expect(split.startedConnectionIds).toEqual(['a', 'c'])
    expect(split.failed).toEqual([{ connectionId: 'b', name: 'N11 Mağaza', message: 'Bağlantı kapalı.' }])
  })
})
