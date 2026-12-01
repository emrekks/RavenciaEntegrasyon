import { describe, expect, it } from 'vitest'
import { bulkApproveConfirmText, bulkApproveCounts, bulkApproveFailureText, bulkDecisionLimit, bulkDecisionLimitText, runBoundedByGroup } from './return-bulk-approve'

// Owner, 1 Dec 2026: "İadeleri çok yavaş onaylıyor". The decisions of one store go up to three at a time, stores side by
// side; every return is sent exactly once and one failure neither stops nor hides the others. No wall clock is read.
describe('bulk decisions with bounded parallelism', () => {
  it('runs at most three per store at once, every store side by side, each item once', async () => {
    const items = [...Array.from({ length: 7 }, (_, index) => ({ id: `ty-${index}`, store: 'ty' })), ...Array.from({ length: 2 }, (_, index) => ({ id: `hb-${index}`, store: 'hb' }))]
    const running = new Map<string, number>()
    const peak = new Map<string, number>()
    const sent: string[] = []
    const releases: Array<() => void> = []
    const done = runBoundedByGroup(items, item => item.store, 3, item => {
      sent.push(item.id)
      running.set(item.store, (running.get(item.store) ?? 0) + 1)
      peak.set(item.store, Math.max(peak.get(item.store) ?? 0, running.get(item.store)!))
      return new Promise<string>(resolve => releases.push(() => { running.set(item.store, running.get(item.store)! - 1); resolve(item.id === 'ty-2' ? 'failed' : 'ok') }))
    })
    // Both stores started at once: three Trendyol returns and both Hepsiburada returns are in flight.
    await Promise.resolve()
    expect(sent).toEqual(['ty-0', 'ty-1', 'ty-2', 'hb-0', 'hb-1'])
    while (releases.length) { releases.shift()!(); await new Promise(resolve => setTimeout(resolve, 0)) }
    const results = await done
    expect(peak.get('ty')).toBe(3)
    expect(peak.get('hb')).toBe(2)
    expect(new Set(sent).size).toBe(items.length)
    expect(sent).toHaveLength(items.length)
    expect(results.size).toBe(items.length)
    expect(results.get(items[2]!)).toBe('failed')
    expect([...results.values()].filter(value => value === 'ok')).toHaveLength(8)
  })
})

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

  it('names the failed orders and a reason they all share', () => {
    expect(bulkApproveFailureText([])).toBe('')
    expect(bulkApproveFailureText([{ orderNumber: '#100', message: 'Yazma kapalı.' }])).toBe('Onaylanamayan sipariş: #100. Neden: Yazma kapalı.')
    expect(bulkApproveFailureText([{ orderNumber: '#100', message: 'Sürüm eski' }, { orderNumber: '#200', message: 'Yazma kapalı' }]))
      .toBe('Onaylanamayan siparişler: #100, #200.')
  })
})

describe('bulk decision cap', () => {
  it('allows up to the cap and explains how many to drop above it', () => {
    expect(bulkDecisionLimitText(bulkDecisionLimit)).toBeNull()
    expect(bulkDecisionLimitText(1)).toBeNull()
    expect(bulkDecisionLimitText(bulkDecisionLimit + 3)).toBe(`Toplu kararda en çok ${bulkDecisionLimit} iade seçilebilir; 3 iadenin seçimini kaldırın.`)
  })
})
