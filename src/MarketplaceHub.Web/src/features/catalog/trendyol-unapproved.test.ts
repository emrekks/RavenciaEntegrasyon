import { describe, expect, it } from 'vitest'
import { isTrendyolHeld, trendyolCardAwaitsApproval } from './trendyol-unapproved'

// The server sends a Trendyol card's update to unapproved-bulk-update (the whole card, pictures included) until Trendyol approved it
// (ProductUpdateComposer). Owner, 19 Dec 2026: MZ048 waited for approval while its pictures were not assigned.
describe('a Trendyol card awaiting approval', () => {
  const at = (statuses: Array<{ status?: string; isMatched?: boolean; listingStatus?: string | null; connectionId?: string }>) =>
    [{ platformStatuses: statuses.map(status => ({ connectionId: 't1', status: 'LIVE', isMatched: false, listingStatus: null, ...status })) }]

  it('is approved once a variant is matched there with a listing Trendyol does not hold', () => {
    expect(trendyolCardAwaitsApproval(at([{ isMatched: true, listingStatus: 'LIVE' }, { isMatched: false }]), 't1')).toBe(false)
    expect(trendyolCardAwaitsApproval(at([{ isMatched: true, listingStatus: 'UNKNOWN' }]), 't1')).toBe(false)
  })

  it('waits while the card or every matched variant is held, and when its state there is not known', () => {
    expect(trendyolCardAwaitsApproval(at([{ status: 'APPROVAL_PENDING', isMatched: true, listingStatus: 'LIVE' }]), 't1')).toBe(true)
    expect(trendyolCardAwaitsApproval(at([{ isMatched: true, listingStatus: 'APPROVAL_PENDING' }, { isMatched: true, listingStatus: 'REJECTED' }]), 't1')).toBe(true)
    expect(trendyolCardAwaitsApproval(at([{ status: 'CREATE_ACCEPTED' }]), 't1')).toBe(true)
    expect(trendyolCardAwaitsApproval(at([{ isMatched: true, listingStatus: 'LIVE', connectionId: 'other' }]), 't1')).toBe(true)
    expect(trendyolCardAwaitsApproval([{ platformStatuses: null }], 't1')).toBe(true)
  })

  it('holds only Trendyol listings', () => {
    expect(isTrendyolHeld('trendyol', 'approval_pending')).toBe(true)
    expect(isTrendyolHeld('HEPSIBURADA', 'APPROVAL_PENDING')).toBe(false)
  })
})
