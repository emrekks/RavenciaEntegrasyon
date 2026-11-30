import { describe, expect, it } from 'vitest'
import {
  differenceText, directionTone, emptyStockDifferenceFilters, lastReadText, queryString, stockDifferenceFilterCount, stockDifferenceQuery,
  stockDifferenceTotals, unmatchedReasonLabel, type StockDifferenceCard
} from './stock-differences'
import { jobsMainTab, withJobsMainTab } from './jobs-url-state'

const card = (patch: Partial<StockDifferenceCard>): StockDifferenceCard => ({
  connectionId: 'c1', connectionName: 'Mağaza', platformCode: 'TRENDYOL', supported: true, compared: 10, matching: 7, different: 2, marketplaceHigher: 1,
  marketplaceLower: 1, passive: 0, pending: 1, held: 1, notComparable: 2, unmatched: 3, lastReadAt: '2026-11-30T11:05:00Z', running: false, ...patch
})

describe('stock differences', () => {
  it('asks the differences view for confirmed and pending rows with its direction and search', () => {
    const query = stockDifferenceQuery({ ...emptyStockDifferenceFilters, connectionId: 'c1', direction: 'MARKETPLACE_HIGHER', search: ' MZ040 ' }, 2, 25)
    expect(queryString(query)).toBe('?page=2&pageSize=25&states=DIFFERENT%2CPENDING&connectionId=c1&directions=MARKETPLACE_HIGHER&search=MZ040')
  })

  it('leaves the direction out of the held and not comparable views and only pages the unmatched listings', () => {
    expect(stockDifferenceQuery({ ...emptyStockDifferenceFilters, view: 'held', direction: 'MARKETPLACE_LOWER' })).toMatchObject({ states: 'HELD', directions: '' })
    expect(stockDifferenceQuery({ ...emptyStockDifferenceFilters, view: 'not-comparable' }).states).toBe('NOT_COMPARABLE')
    expect(queryString(stockDifferenceQuery({ ...emptyStockDifferenceFilters, view: 'unmatched', search: 'x' }, 1))).toBe('?page=1&pageSize=25')
  })

  it('writes the difference with its sign and the tone by its danger', () => {
    expect([differenceText(2), differenceText(-7), differenceText(0), differenceText(null)]).toEqual(['+2', '−7', '0', '—'])
    expect([directionTone('MARKETPLACE_HIGHER'), directionTone('MARKETPLACE_LOWER'), directionTone('PASSIVE'), directionTone(null)]).toEqual(['danger', 'warning', 'muted', 'muted'])
  })

  it('adds the cards up, counting held rows as not comparable', () => {
    expect(stockDifferenceTotals([card({}), card({ connectionId: 'c2', compared: 5, marketplaceHigher: 4 })]))
      .toEqual({ compared: 15, different: 4, higher: 5, lower: 2, pending: 2, notComparable: 6, unmatched: 6 })
  })

  it('says when a marketplace was last read, or that it is being read', () => {
    expect(lastReadText(card({}))).toBe('Son okuma 30.11.2026 14:05')
    expect(lastReadText(card({ running: true }))).toBe('Okunuyor…')
    expect(lastReadText(card({ lastReadAt: null }))).toBe('Henüz okunmadı')
  })

  it('counts the filters and names why a listing is unmatched', () => {
    expect(stockDifferenceFilterCount({ ...emptyStockDifferenceFilters, search: '  ', connectionId: 'c1' })).toBe(1)
    expect(unmatchedReasonLabel('AMBIGUOUS')).toBe('Birden çok panel varyantına uyuyor')
    expect(unmatchedReasonLabel('NO_LINK')).toBe('Panelde eşleşen varyant yok')
  })

  it('opens from İşlem Takibi ?sekme=stok-farklari', () => {
    const params = withJobsMainTab(new URLSearchParams(), 'stock')
    expect(params.get('sekme')).toBe('stok-farklari')
    expect(jobsMainTab(params)).toBe('stock')
  })
})
