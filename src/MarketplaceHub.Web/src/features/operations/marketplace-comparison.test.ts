import { describe, expect, it } from 'vitest'
import {
  colourIsLevel,
  colourOpenKey,
  everythingOpen,
  netDifference,
  rowResultLabel,
  secondaryVariantCode,
  sharedProductTitle,
  cellText,
  deltaText,
  figureSlots,
  latestPerConnection,
  retentionText,
  shareBar,
  comparisonFieldLabels,
  comparisonRowQuery,
  countParts,
  countText,
  differenceText,
  differingCells,
  fieldsText,
  orderedSections,
  outcomeShortLabel,
  rowTone,
  directionTone,
  emptyComparisonFilters,
  outcomeChips,
  progressText,
  queryString,
  resendProductIds,
  startFields,
  startableConnections,
  valueText,
  type ComparisonColourGroup, type ComparisonOption, type ComparisonRun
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
    expect(outcomeChips({ same: 7, different: 2, skipped: 5, unmatched: 1, missing: 3, unreadable: 4, passiveOffer: 6, secondListing: 8, notApproved: 9 }).map(chip => `${chip.value}:${chip.count}`))
      .toEqual(['DIFFERENT:2', 'SKIPPED:5', 'UNMATCHED:1', 'MISSING:3', 'PASSIVE_OFFER:6', 'SECOND_LISTING:8', 'NOT_APPROVED:9', 'UNREADABLE:4', 'SAME:7'])
    // A listing awaiting approval or rejected is its own group (scan O-4).
    expect(outcomeShortLabel('NOT_APPROVED', null)).toBe('Onaylanmamış')
    // A run that did not read every page cannot say what the marketplace lacks.
    expect(outcomeChips({ same: 7, different: 2, skipped: 0, unmatched: 1, missing: null, unreadable: 4, passiveOffer: 0, secondListing: 0, notApproved: 0 }).find(chip => chip.value === 'MISSING')?.count).toBeNull()
    // An hourly check's read keeps no "same" rows (PRF-011): Aynı is counted but cannot be listed; every other chip stays on.
    const hourly = outcomeChips({ same: 3900, different: 2, skipped: 0, unmatched: 1, missing: 0, unreadable: 4, passiveOffer: 0, secondListing: 0, notApproved: 0, sameRowsDropped: true })
    expect(hourly.filter(chip => chip.disabled).map(chip => `${chip.value}:${chip.count}:${chip.title}`)).toEqual(['SAME:3900:Aynı: yalnız sayısı saklanır'])
    expect(outcomeChips({ same: 7, different: 2, skipped: 0, unmatched: 1, missing: 0, unreadable: 4, passiveOffer: 0, secondListing: 0, notApproved: 0, sameRowsDropped: false }).some(chip => chip.disabled)).toBe(false)
    expect([countText(null), countText(1250)]).toEqual(['—', '1.250'])
    // The marketplace's own total (Trendyol: contents) is not shown beside the listings read.
    expect(progressText({ status: 'RUNNING', pagesRead: 3, listingsRead: 290, totalListings: 1013 })).toBe('3 sayfa, 290 ilan')
    expect(progressText({ status: 'PENDING', pagesRead: 0, listingsRead: 0, totalListings: null })).toBe('Sırada bekliyor')
  })

  it('resends only the models of the chosen stock differences', () => {
    expect(resendProductIds([
      { productId: 'p1', field: 'STOCK', outcome: 'DIFFERENT', differingFields: null }, { productId: 'p1', field: 'STOCK', outcome: 'DIFFERENT', differingFields: ['STOCK', 'SALE_PRICE'] },
      { productId: 'p2', field: 'STOCK', outcome: 'SAME', differingFields: null }, { productId: null, field: null, outcome: 'UNMATCHED', differingFields: null },
      // A row that differs in its price only: the stock is the same, nothing to resend.
      { productId: 'p3', field: 'STOCK', outcome: 'DIFFERENT', differingFields: ['SALE_PRICE'] }
    ])).toEqual(['p1'])
  })

  it('offers a field when a chosen marketplace can compare it and names those that cannot', () => {
    const field = (name: string, available: boolean, reason: string | null = null) => ({ field: name, label: comparisonFieldLabels[name], available, unavailableText: reason })
    const options: ComparisonOption[] = [
      { connectionId: 'ty', connectionName: 'Trendyol', platformCode: 'TRENDYOL', running: false, fields: [field('STOCK', true), field('LIST_PRICE', true), field('DESI', true)] },
      { connectionId: 'ptt', connectionName: 'PttAVM', platformCode: 'PTTAVM', running: false, fields: [field('STOCK', true), field('LIST_PRICE', false, 'PTT AVM tek fiyat tutar.'), field('DESI', true)] },
      { connectionId: 'sh', connectionName: 'Shopify', platformCode: 'SHOPIFY', running: false, fields: [field('STOCK', true), field('LIST_PRICE', true), field('DESI', false, 'Shopify okumasında desi yok.')] }
    ]
    const both = startFields(options, ['ty', 'ptt'])
    expect(both.find(item => item.field === 'LIST_PRICE')).toMatchObject({ enabled: true, unavailable: [{ name: 'PttAVM', reason: 'PTT AVM tek fiyat tutar.' }] })
    expect(startFields(options, ['sh']).find(item => item.field === 'DESI')).toMatchObject({ enabled: false })
    expect(startFields(options, []).every(item => item.enabled)).toBe(true)
    expect(fieldsText(['STOCK', 'SALE_PRICE'])).toBe('Stok, Satış Fiyatı')
    expect(comparisonRowQuery({ ...emptyComparisonFilters, field: 'SALE_PRICE' })).toMatchObject({ field: 'SALE_PRICE' })
  })

  it('shows each differing field with both values, the stock in its own columns', () => {
    const cell = (name: string, outcome: string, panel: string | null, marketplace: string | null) => ({ field: name, fieldLabel: comparisonFieldLabels[name], outcome, panel, marketplace, note: null })
    const row = { cells: [cell('STOCK', 'DIFFERENT', '0', '2'), cell('SALE_PRICE', 'DIFFERENT', '120.00', '125.00'), cell('DESI', 'UNREADABLE', '1.50', null)] }
    expect(differingCells(row, true).map(item => item.field)).toEqual(['SALE_PRICE'])
    expect(differingCells(row, false).map(item => item.field)).toEqual(['STOCK', 'SALE_PRICE'])
    expect([cellText('SALE_PRICE', '120.00'), cellText('STOCK', '3'), cellText('DESI', null), cellText('SALE_STATE', 'Satışta')]).toEqual(['120,00', '3', '—', 'Satışta'])
    // L52-6: codes made of digits are text: no thousands dots, no lost leading zeros.
    expect([cellText('BARCODE', '8681234567890'), cellText('STOCK_CODE', '0077'), cellText('TITLE', '1500')]).toEqual(['8681234567890', '0077', '1500'])
  })

  it('offers only the marketplaces with a field to compare and no run under way', () => {
    const option = (id: string, available: boolean, running = false): ComparisonOption => ({ connectionId: id, connectionName: id, platformCode: 'TRENDYOL', running, fields: [{ field: 'STOCK', label: 'Stok', available, unavailableText: null }] })
    expect(startableConnections([option('a', true), option('b', false), option('c', true, true)]).map(x => x.connectionId)).toEqual(['a'])
  })

  it('shows one card per marketplace, its newest run, with the change against the previous comparable run', () => {
    const run = (id: string, connectionId: string, createdAt: string) => ({ id, connectionId, createdAt }) as ComparisonRun
    const cards = latestPerConnection([run('a1', 'ty', '2026-12-01T10:00:00Z'), run('b1', 'hb', '2026-12-02T09:00:00Z'), run('a2', 'ty', '2026-12-02T10:00:00Z'), run('a0', 'ty', '2026-11-30T10:00:00Z')])
    expect(cards.map(card => `${card.run.id}:${card.history.map(entry => entry.id).join('+')}`)).toEqual(['a2:a1+a0', 'b1:'])
    const figures = { same: 2915, different: 208, skipped: 0, unmatched: 4, missing: 0, unreadable: 0, notApproved: 0, passiveOffer: 0, secondListing: 0 }
    const previous = { id: 'p', createdAt: '2026-12-01T10:00:00Z', ...figures, same: 2869, different: 254 }
    const slots = figureSlots({ ...figures, status: 'COMPLETED', previous })
    expect(slots.map(slot => slot.label)).toEqual(['Farklı', 'Aynı', 'Gönderim Atlıyor', 'Eşleşmeyen', 'Pazaryerinde Yok', 'Okunamadı', 'Onaylanmamış', 'Pasif Teklif', 'İkinci İlan'])
    expect([deltaText(slots[0].delta), slots[0].deltaTone, deltaText(slots[1].delta), slots[1].deltaTone]).toEqual(['▼46', 'success', '▲46', 'success'])
    // Zeros are muted; no change figures without a comparable previous run, or while the run is not complete.
    expect(slots[2].tone).toBe('muted')
    expect(figureSlots({ ...figures, status: 'COMPLETED', previous: null }).every(slot => slot.delta == null)).toBe(true)
    expect(figureSlots({ ...figures, status: 'RUNNING', previous }).every(slot => slot.delta == null)).toBe(true)
    const bar = shareBar(figures)
    expect(Math.round(bar.same + bar.different + bar.other)).toBe(100)
    expect(retentionText({ retentionRunsKept: 5, retentionRowsKept: 2 })).toBe('Her pazaryeri için son 5 sonuç saklanır, ayrıntılar son 2 sonuçta tutulur.')
  })

  it('starts with every group closed and opens or closes them all at once', () => {
    const colour = (key: string) => ({ key }) as ComparisonColourGroup
    const sections = [{ group: { key: 'm:1', colours: [colour('a'), colour('b')] } }, { group: { key: 'm:2', colours: [colour('c')] } }]
    // Nothing is open by default (owner, 2 Dec 2026: "Default kapalı gelsin"), a group with differences included.
    expect(everythingOpen(sections, new Set())).toBe(false)
    expect(everythingOpen(sections, new Set(['m:1', 'm:2']))).toBe(false)
    // A single-colour model has no colour level to open; a many-colour model needs every colour open.
    expect(everythingOpen(sections, new Set(['m:1', 'm:2', colourOpenKey('m:1', 'a')]))).toBe(false)
    expect(everythingOpen(sections, new Set(['m:1', 'm:2', colourOpenKey('m:1', 'a'), colourOpenKey('m:1', 'b'), 'other']))).toBe(true)
    expect(everythingOpen([], new Set())).toBe(false)
    expect(colourIsLevel(sections[0].group)).toBe(true)
    expect(colourIsLevel(sections[1].group)).toBe(false)
    // The same colour key under two models stays apart.
    expect(colourOpenKey('m:1', 'a')).not.toBe(colourOpenKey('m:2', 'a'))
  })

  it('reads a price-only difference as Fiyat Farkı, the model name once, and a stock code only when it adds something', () => {
    const cell = (field: string) => ({ field, outcome: 'DIFFERENT' }) as never
    expect(rowResultLabel({ outcome: 'DIFFERENT', direction: null, cells: [cell('SALE_PRICE'), cell('LIST_PRICE')] })).toBe('Fiyat Farkı')
    expect(rowResultLabel({ outcome: 'DIFFERENT', direction: null, cells: [cell('SALE_PRICE'), cell('TITLE')] })).toBe('Farklı')
    expect(rowResultLabel({ outcome: 'DIFFERENT', direction: 'MARKETPLACE_HIGHER', cells: [cell('STOCK'), cell('SALE_PRICE')] })).toBe('Pazaryeri Fazla')
    expect(rowResultLabel({ outcome: 'DIFFERENT', direction: null, cells: [] })).toBe('Farklı')
    expect(sharedProductTitle([{ title: 'A' }, { title: 'A' }])).toBe('A')
    expect(sharedProductTitle([{ title: 'A' }, { title: 'B' }])).toBeNull()
    expect(sharedProductTitle([{ title: 'A' }, { title: null }])).toBeNull()
    expect(secondaryVariantCode({ sku: 'X1', externalCode: null, barcode: 'X1' })).toBeNull()
    expect(secondaryVariantCode({ sku: 'X1', externalCode: null, barcode: '869' })).toBe('X1')
    expect([netDifference(30, 45), netDifference(null, 4), netDifference(5, 5)]).toEqual([15, null, 0])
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
    const counts = { same: 3, different: 1, skipped: 0, unreadable: 0, passiveOffer: 0, secondListing: 2, unmatched: 0, missing: 0, onSale: 0, notApproved: 1 }
    expect(countParts(counts).map(part => part.label)).toEqual(['Farklı', 'İkinci İlan', 'Onaylanmamış', 'Aynı'])
    const group = (key: string, hasDifference: boolean) => ({ key, modelCode: key, brand: null, counts, panelTotal: 0, marketplaceTotal: 0, hasDifference, colours: [] })
    expect(orderedSections({ models: [group('M1', true)], unmatched: [group('U-calm', false), group('U-sells', true)] }).map(section => section.group.key)).toEqual(['U-sells', 'M1', 'U-calm'])
  })
})