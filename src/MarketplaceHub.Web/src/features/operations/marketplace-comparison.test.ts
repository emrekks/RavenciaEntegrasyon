import { describe, expect, it } from 'vitest'
import {
  comparisonRowQuery, countParts, countText, differenceText, orderedSections, outcomeShortLabel, rowTone, directionTone, emptyComparisonFilters, outcomeChips, progressText, queryString, resendProductIds, startableConnections, valueText,
  type ComparisonOption
} from './marketplace-comparison'
import { jobsMainTab, withJobsMainTab } from './jobs-url-state'

describe('marketplace comparison', () => {
  it('asks for every outcome but the same ones by default, with the stock direction and the search', () => {
    expect(queryString(comparisonRowQuery({ ...emptyComparisonFilters, direction: 'MARKETPLACE_HIGHER', search: ' MZ040 ' }, 2)))
      .toBe('?page=2&pageSize=25&direction=MARKETPLACE_HIGHER&search=MZ040')
    expect(comparisonRowQuery({ ...emptyComparisonFilters, outcome: 'MISSING', direction: 'MARKETPLACE_LOWER' })).toMatchObject({ outcomes: 'MISSING', direction: '' })
    expect(comparisonRowQuery({ ...emptyComparisonFilters, outcome: 'UNMATCHED', direction: 'MARKETPLACE_ON_SALE' })).toMatchObject({ outcomes: 'UNMATCHED', direction: 'MARKETPLACE_ON_SALE' })
  })

  it('writes the difference with its sign, an unknown value as a dash, and the tone by its danger', () => {
    expect([differenceText(2), differenceText(-7), differenceText(0), differenceText(null)]).toEqual(['+2', '−7', '0', '—'])
    expect([valueText('1250'), valueText(null), valueText('')]).toEqual(['1.250', '—', '—'])
    expect([directionTone('MARKETPLACE_HIGHER'), directionTone('MARKETPLACE_LOWER'), directionTone(null)]).toEqual(['danger', 'warning', 'muted'])
  })

  it('lists the result groups with their counts and shows the read progress', () => {
    expect(outcomeChips({ same: 7, different: 2, skipped: 5, unmatched: 1, missing: 3, unreadable: 4, passiveOffer: 6, secondListing: 8 }).map(chip => `${chip.value}:${chip.count}`))
      .toEqual(['DIFFERENT:2', 'SKIPPED:5', 'UNMATCHED:1', 'MISSING:3', 'PASSIVE_OFFER:6', 'SECOND_LISTING:8', 'UNREADABLE:4', 'SAME:7'])
    // A run that did not read every page cannot say what the marketplace lacks.
    expect(outcomeChips({ same: 7, different: 2, skipped: 0, unmatched: 1, missing: null, unreadable: 4, passiveOffer: 0, secondListing: 0 }).find(chip => chip.value === 'MISSING')?.count).toBeNull()
    expect([countText(null), countText(1250)]).toEqual(['—', '1.250'])
    // The marketplace's own total (Trendyol: contents) is not shown beside the listings read.
    expect(progressText({ status: 'RUNNING', pagesRead: 3, listingsRead: 290, totalListings: 1013 })).toBe('3 sayfa · 290 ilan')
    expect(progressText({ status: 'PENDING', pagesRead: 0, listingsRead: 0, totalListings: null })).toBe('Sırada bekliyor')
  })

  it('resends only the models of the chosen stock differences', () => {
    expect(resendProductIds([
      { productId: 'p1', field: 'STOCK', outcome: 'DIFFERENT' }, { productId: 'p1', field: 'STOCK', outcome: 'DIFFERENT' },
      { productId: 'p2', field: 'STOCK', outcome: 'SAME' }, { productId: null, field: null, outcome: 'UNMATCHED' }
    ])).toEqual(['p1'])
  })

  it('offers only the marketplaces with a field to compare and no run under way', () => {
    const option = (id: string, available: boolean, running = false): ComparisonOption => ({ connectionId: id, connectionName: id, platformCode: 'TRENDYOL', running, fields: [{ field: 'STOCK', label: 'Stok', available, unavailableText: null }] })
    expect(startableConnections([option('a', true), option('b', false), option('c', true, true)]).map(x => x.connectionId)).toEqual(['a'])
  })

  it('opens from İşlem Takibi ?sekme=pazaryeri-karsilastirma', () => {
    const params = withJobsMainTab(new URLSearchParams(), 'comparison')
    expect(params.get('sekme')).toBe('pazaryeri-karsilastirma')
    expect(jobsMainTab(params)).toBe('comparison')
  })

  it('labels a listing the panel lacks that sells, and puts it first with its counts', () => {
    expect(outcomeShortLabel('UNMATCHED', 'MARKETPLACE_ON_SALE')).toBe('Pazaryerinde Satışta, Panelde Yok')
    expect(outcomeShortLabel('PASSIVE_OFFER', null)).toBe('Pasif Teklif')
    expect(outcomeShortLabel('SECOND_LISTING', null)).toBe('İkinci İlan')
    expect(rowTone({ outcome: 'UNMATCHED', direction: 'MARKETPLACE_ON_SALE' })).toBe('danger')
    const counts = { same: 3, different: 1, skipped: 0, unreadable: 0, passiveOffer: 0, secondListing: 2, unmatched: 0, missing: 0, onSale: 0 }
    expect(countParts(counts).map(part => part.label)).toEqual(['Farklı', 'İkinci İlan', 'Aynı'])
    const group = (key: string, hasDifference: boolean) => ({ key, modelCode: key, brand: null, counts, panelTotal: 0, marketplaceTotal: 0, hasDifference, colours: [] })
    expect(orderedSections({ models: [group('M1', true)], unmatched: [group('U-calm', false), group('U-sells', true)] }).map(section => section.group.key)).toEqual(['U-sells', 'M1', 'U-calm'])
  })
})