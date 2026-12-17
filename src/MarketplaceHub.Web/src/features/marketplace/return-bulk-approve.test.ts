import { describe, expect, it } from 'vitest'
import { bulkApproveConfirmText, bulkApproveCounts, bulkDecisionCommand, bulkDecisionLimit, bulkDecisionLimitText, bulkStartNotice } from './return-bulk-approve'

describe('bulk return approval texts', () => {
  it('counts each order once and adds up the product units', () => {
    expect(bulkApproveConfirmText([
      { platformCode: 'TRENDYOL', orderNumber: '#100', units: 1 },
      { platformCode: 'HEPSIBURADA', orderNumber: '#200', units: 1 }
    ])).toBe('2 sipariş ve 2 ürün onaylanacak. Onaylamak istiyor musunuz?')
    // Two returns of the same order count as one order; their units add up.
    expect(bulkApproveCounts([
      { platformCode: 'TRENDYOL', orderNumber: '#100', units: 2 },
      { platformCode: 'trendyol', orderNumber: '#100 ', units: 1 },
      { platformCode: 'N11', orderNumber: '#100', units: 3 }
    ])).toEqual({ orders: 2, units: 6 })
  })

  // Owner, 17 Dec 2026: "orda başlatıldı desin". The start names the returns refused before anything was queued.
  it('tells the start, and names the returns that could not be started with their reason', () => {
    expect(bulkStartNotice(true, 12, [])).toEqual({ kind: 'info', title: 'Toplu İade Onayı Başlatıldı', message: '12 iade arka planda pazaryerine gönderiliyor. Sonuç bildirimlere gelecek; Bildirimler içindeki Çalışanlar sekmesinden takip edebilirsiniz.' })
    expect(bulkStartNotice(true, 10, [{ label: '#100', message: 'İade artık karar beklemiyor.' }, { label: '#200', message: 'Bu iade için başka bir toplu karar sürüyor.' }]).message)
      .toBe('12 iadeden 10 tanesi arka planda gönderiliyor; 2 iade başlatılamadı: #100 (İade artık karar beklemiyor), #200 (Bu iade için başka bir toplu karar sürüyor). Sonuç bildirimlere gelecek; Bildirimler içindeki Çalışanlar sekmesinden takip edebilirsiniz.')
    expect(bulkStartNotice(false, 0, [{ label: '#100', message: 'Yazma kapalı' }])).toEqual({ kind: 'error', title: 'Toplu İade Reddi Başlatılamadı', message: 'Hiçbir iade başlatılamadı: #100 (Yazma kapalı).' })
    // Owner rule (17 Dec 2026): no middle dot between parts of a new text.
    expect(bulkStartNotice(true, 3, [{ label: '#1', message: 'x' }]).message).not.toContain('·')
  })
})

describe('bulk decision body', () => {
  it('is the instant decision body: the approval with its Hepsiburada choice and stock units, the rejection with its reason', () => {
    expect(bulkDecisionCommand(true, { finalizedWith: 'Refund', stockLines: [{ returnLineId: 'l1', quantity: 1 }], reasonCode: '', explanation: '' }))
      .toEqual({ action: 'APPROVE', reasonCode: null, explanation: null, evidenceAssetIds: [], finalizedWith: 'Refund', stockLines: [{ returnLineId: 'l1', quantity: 1 }] })
    expect(bulkDecisionCommand(false, { finalizedWith: 'Refund', stockLines: [], reasonCode: 'R1', explanation: '  Hasarlı geldi  ' }))
      .toEqual({ action: 'REJECT', reasonCode: 'R1', explanation: 'Hasarlı geldi', evidenceAssetIds: [], finalizedWith: null })
  })
})

describe('bulk decision cap', () => {
  it('allows up to the cap and explains how many to drop above it', () => {
    expect(bulkDecisionLimitText(bulkDecisionLimit)).toBeNull()
    expect(bulkDecisionLimitText(1)).toBeNull()
    expect(bulkDecisionLimitText(bulkDecisionLimit + 3)).toBe(`Toplu kararda en çok ${bulkDecisionLimit} iade seçilebilir; 3 iadenin seçimini kaldırın.`)
  })
})
