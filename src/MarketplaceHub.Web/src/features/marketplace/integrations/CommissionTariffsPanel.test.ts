import { describe, expect, it } from 'vitest'
import {
  amountRange,
  bandLimitHint,
  bandLimitText,
  bestTiers,
  commissionTariffPlatforms,
  defaultPeriod,
  exportMessage,
  groupRangeText,
  periodDays,
  periodTabLabel,
  tariffGroups,
  validityDays,
  validityMismatch,
  weekAverage,
  weekTabLabel,
  type CommissionTariff,
  selectionBody,
  selectionState,
  type TariffPick,
  filterQuery,
  nextSort,
  ownPriceValue,
  noFilter,
  groupByModel,
  noBulk,
  ownChoice,
  pickedTier,
  priceRange,
  rateDisagrees,
  rateText,
  mostProfit,
  type CommissionTariffRow,
  type TariffBulk
} from './CommissionTariffsPanel'

describe('commission tariff models', () => {
  const row = (id: string, modelCode: string | null) => ({ id, barcode: `B${id}`, modelCode }) as CommissionTariffRow

  it('puts a model\'s variants under it in their order, a row without a model code standing alone', () => {
    const groups = groupByModel([row('1', 'MZ005'), row('2', 'MZ005'), row('3', null), row('4', ' '), row('5', 'MZ005')])
    expect(groups.map(([key, rows]) => `${key}:${rows.map(item => item.id).join('')}`)).toEqual(['MZ005|:125', 'B3:3', 'B4:4'])
  })

  it('groups a model\'s sizes by colour, each colour its own row', () => {
    const colored = (id: string, color: string) => ({ ...row(id, 'MZ019CD'), color }) as CommissionTariffRow
    const groups = groupByModel([colored('1', 'Bej'), colored('2', 'Siyah'), colored('3', 'Bej'), colored('4', 'Mürdüm')])
    expect(groups.map(([key, rows]) => `${key}:${rows.map(item => item.id).join('')}`)).toEqual(['MZ019CD|Bej:13', 'MZ019CD|Siyah:2', 'MZ019CD|Mürdüm:4'])
  })

  it('runs the sizes of a colour in size order', () => {
    const sized = (id: string, size: string) => ({ ...row(id, 'MZ040RCY'), color: 'Bej', size }) as CommissionTariffRow
    const [[, rows]] = groupByModel([sized('1', 'M'), sized('2', 'XL'), sized('3', '2XL'), sized('4', 'L'), sized('5', 'S')])
    expect(rows.map(item => item.size)).toEqual(['S', 'M', 'L', 'XL', '2XL'])
  })

  it('writes a model\'s prices and what they leave as ranges, one value when all agree', () => {
    expect(priceRange([791.01, 752.64, 899])).toBe('752,64 – 899,00 ₺')
    expect(priceRange([752.64, 752.64])).toBe('752,64 ₺')
    expect(amountRange([276.09, -12.5])).toBe('− 12,50 – 276,09 ₺')
    expect(amountRange([276.09])).toBe('276,09 ₺')
  })
})

const bands = [{ tier: 1, min: 470.64, max: null, rate: 21.5 }, { tier: 2, min: 435.98, max: 470.63, rate: 20.6 }, { tier: 3, min: 388.64, max: 435.97, rate: 19.4 }, { tier: 4, min: null, max: 388.63, rate: 17.5 }]
const bulk = (values: Partial<TariffBulk>): TariffBulk => ({ ...noBulk, ...values })

describe('commission tariff picks', () => {
  // Over a cost of 160 band 1 leaves the most money (248, %155 of the cost) and so the most on the cost too.
  const costs = { cost: 160, cargo: 98.34, serviceFee: 13.19, stoppage: 4.28, netVat: -6.52, vatRate: 10 }
  const row = { choices: [{ tier: 1, price: 519.75, rate: 21.5, commission: 111.75, remaining: 248, costs }, { tier: 2, price: 470.63, rate: 20.6, commission: 96.95, remaining: 213.68, costs },
    { tier: 4, price: 388.63, rate: 17.5, commission: 68.01, remaining: 200, costs }] }

  it('takes a row its own pick, else the pick for every row, and leaves it out when neither applies', () => {
    expect(pickedTier(row, { tier: 2, price: null }, bulk({ kind: 'amount' }))).toBe(2)
    expect(pickedTier(row, { tier: null, price: 480 }, noBulk)).toBe('own')
    expect(pickedTier(row, { tier: null, price: null }, bulk({ kind: 'amount' }))).toBeNull()
    expect(pickedTier(row, undefined, noBulk)).toBeNull()
  })

  it('picks for every row by band, by the most money left or by the largest share, as far as the condition allows', () => {
    expect(pickedTier(row, undefined, bulk({ kind: 'tier', tier: 2 }))).toBe(2)
    expect(pickedTier(row, undefined, bulk({ kind: 'tier', tier: 3 }))).toBeNull()
    expect(pickedTier(row, undefined, bulk({ kind: 'amount' }))).toBe(1)
    expect(pickedTier(row, undefined, bulk({ kind: 'rate' }))).toBe(1)
    // Band 2 leaves 213,68, %133,55 of the cost: kept for at least %133 or 200 lira, left out for %134 or 250 lira.
    expect(pickedTier(row, undefined, bulk({ kind: 'tier', tier: 2, minRate: 133 }))).toBe(2)
    expect(pickedTier(row, undefined, bulk({ kind: 'tier', tier: 2, minRate: 134 }))).toBeNull()
    expect(pickedTier(row, undefined, bulk({ kind: 'tier', tier: 2, minAmount: 200 }))).toBe(2)
    expect(pickedTier(row, undefined, bulk({ kind: 'tier', tier: 2, minAmount: 250 }))).toBeNull()
    // Below a value too (Verilenden küçük değerler): kept under %134 or 250 lira, left out under %133 or 200 lira.
    expect(pickedTier(row, undefined, bulk({ kind: 'tier', tier: 2, maxRate: 134 }))).toBe(2)
    expect(pickedTier(row, undefined, bulk({ kind: 'tier', tier: 2, maxRate: 133 }))).toBeNull()
    expect(pickedTier(row, undefined, bulk({ kind: 'tier', tier: 2, maxAmount: 250 }))).toBe(2)
    expect(pickedTier(row, undefined, bulk({ kind: 'tier', tier: 2, maxAmount: 200 }))).toBeNull()
    // Without a cost the condition cannot be met; the band alone still can.
    const unknown = { choices: row.choices.map(choice => ({ ...choice, remaining: null })) }
    expect(pickedTier(unknown, undefined, bulk({ kind: 'tier', tier: 2, minRate: 10 }))).toBeNull()
    expect(pickedTier(unknown, undefined, bulk({ kind: 'tier', tier: 2 }))).toBe(2)
    expect(pickedTier(unknown, undefined, bulk({ kind: 'amount' }))).toBeNull()
  })

  it('works out a price of the seller\'s own as the server does', () => {
    // 470,63 is band 2: %20,6 of it is 96,95; with the cargo, fee and VAT rate a band of the row was priced at, a cost of
    // 160 leaves 104,39 (the server's UnitProfit gives the same).
    const priced = [{ tier: 1, price: 519.75, rate: 21.5, commission: 111.75, remaining: 136.26, costs: { cost: 160, cargo: 98.34, serviceFee: 13.19, stoppage: 4.28, netVat: -6.52, vatRate: 10 } }]
    expect(ownChoice(
      { bands, costPrice: 160, choices: priced },
      470.63
    )).toEqual({
      tier: 2,
      price: 470.63,
      rate: 20.6,
      commission: 96.95,
      remaining: 104.39,
      costs: { cost: 160, cargo: 98.34, serviceFee: 13.19, stoppage: 4.28, netVat: -6.52, vatRate: 10 }
    })
    // Melontik's 470,64 at %21,5: 101,19 of commission and a net VAT of −7,22 leave 100,86.
    expect(ownChoice({ bands, costPrice: 160, choices: priced }, 470.64)).toMatchObject({ commission: 101.19, remaining: 100.86, costs: { netVat: -7.22 } })
    expect(ownChoice({ bands, costPrice: null, choices: priced }, 400)?.remaining).toBeNull()
    expect(ownChoice({ bands, costPrice: 160 }, 400)?.remaining).toBeNull()
    expect(ownChoice({ bands: [{ tier: 1, min: 500, max: null, rate: 20 }], costPrice: 100 }, 450)).toBeNull()
    // %15 of 33,30 is 4,995: the server rounds it half away from zero to 5,00 (the float product gave 4,99).
    expect(ownChoice({ bands: [{ tier: 1, min: null, max: null, rate: 15 }], costPrice: null }, 33.3)?.commission).toBe(5)
    // 10,005 is 10,01 on the server too, not the float's 10,00.
    expect(ownChoice({ bands: [{ tier: 1, min: null, max: null, rate: 15 }], costPrice: null }, 10.005)?.price).toBe(10.01)
  })

})

describe('commission tariff presentation', () => {
  it('writes a commission rate as a percentage', () => {
    expect(rateText(21.5)).toBe('%21,5')
  })


  it('flags a file rate that differs from the band the price falls in', () => {
    expect(rateDisagrees({ currentRate: 21.5, currentBandRate: 21.5 })).toBe(false)
    expect(rateDisagrees({ currentRate: 20.6, currentBandRate: 21.5 })).toBe(true)
    expect(rateDisagrees({ currentRate: null, currentBandRate: 21.5 })).toBe(false)
  })

  it('shows the tariffs only where the panel reads the export', () => {
    expect(commissionTariffPlatforms.has('TRENDYOL')).toBe(true)
    expect(commissionTariffPlatforms.has('HEPSIBURADA')).toBe(false)
  })
})

describe('commission tariff filters', () => {
  it('sends only the filled fields, a stock only when it is a number', () => {
    expect(filterQuery(noFilter)).toEqual({})
    expect(filterQuery({ ...noFilter, name: ' penye ', model: 'MZ005', minStock: '1', maxStock: 'abc', category: 'Bluz', tier: '2' }))
      .toEqual({ name: 'penye', model: 'MZ005', minStock: '1', category: 'Bluz', tier: '2' })
    expect(filterQuery({ ...noFilter, maxStock: '12,5' })).toEqual({ maxStock: '12.5' })
  })
})

describe('commission tariff header order', () => {
  it('goes up, then down, then back to no order, and is sent with the filter', () => {
    const up = nextSort(noFilter, 'tier2')
    expect([up.sort, up.dir]).toEqual(['tier2', 'asc'])
    const down = nextSort(up, 'tier2')
    expect([down.sort, down.dir]).toEqual(['tier2', 'desc'])
    expect(nextSort(down, 'tier2').sort).toBeUndefined()
    expect(nextSort(down, 'name')).toMatchObject({ sort: 'name', dir: 'asc' })
    expect(filterQuery(down)).toEqual({ sort: 'tier2', dir: 'desc' })
  })
})

describe('commission tariff profit range', () => {
  it('sends a band with the profit range typed for it, nothing without a band or a range', () => {
    expect(filterQuery({ ...noFilter, profitTier: '4', minProfit: '100', maxShare: '35,5' })).toEqual({ profitTier: '4', minProfit: '100', maxShare: '35.5' })
    expect(filterQuery({ ...noFilter, profitTier: '2', minProfit: '−20' })).toEqual({ profitTier: '2', minProfit: '-20' })
    expect(filterQuery({ ...noFilter, profitTier: '4' })).toEqual({})
    expect(filterQuery({ ...noFilter, minProfit: '100' })).toEqual({})
  })

  it('reads thresholds as Turkish: "1.250" is 1250, never 1.25', () => {
    expect(filterQuery({ ...noFilter, minStock: '1.250', maxStock: '1.250,5' })).toEqual({ minStock: '1250', maxStock: '1250.5' })
    expect(filterQuery({ ...noFilter, profitTier: '1', minProfit: '1.250', maxProfit: '−1.250,50', minShare: '0.125' })).toEqual({ profitTier: '1', minProfit: '1250', maxProfit: '-1250.5' })
    expect(ownPriceValue('1.250')).toBe(1250)
    expect(ownPriceValue('1.250,50')).toBe(1250.5)
    expect(ownPriceValue('0')).toBeNull()
    expect(ownPriceValue('1,250.50')).toBeNull()
    // B4: the own price is saved; a point used as a decimal point or a comma with three digits is refused, never guessed.
    expect(ownPriceValue('1.25')).toBeNull()
    expect(ownPriceValue('1,250')).toBeNull()
    expect(ownPriceValue('12,5')).toBe(12.5)
  })
})

describe('bandLimitText', () => {
  // Trendyol's 29 Ekim tariff: 563,84 ₺ and up, 563,83–510,42, 510,41–457,01, 457,00 ₺ and down (each limit included).
  const bands = [{ tier: 1, min: 563.84, max: null, rate: 21.5 }, { tier: 2, min: 510.42, max: 563.83, rate: 20.8 }, { tier: 3, min: 457.01, max: 510.41, rate: 19.3 }, { tier: 4, min: null, max: 457, rate: 17.5 }]
  it('heads the top band by its lower limit and every other band by its upper one, as the Trendyol panel does', () => {
    expect(bands.map(band => bandLimitText([band]))).toEqual(['563,84 ₺ ve üstü', '563,83 ₺ ve altı', '510,41 ₺ ve altı', '457,00 ₺ ve altı'])
    expect(bandLimitText([undefined])).toBeNull()
  })
  it('over a model\'s variants covers the prices of all of them', () => {
    expect(bandLimitText([{ tier: 1, min: 463.13, max: null, rate: 21.5 }, { tier: 1, min: 464.63, max: null, rate: 21.5 }])).toBe('464,63 – 463,13 ₺ ve üstü')
    expect(bandLimitText([bands[1], { tier: 2, min: 500.02, max: 553.5, rate: 20.8 }])).toBe('563,83 – 553,50 ₺ ve altı')
    expect(bandLimitText([bands[3], { tier: 4, min: null, max: 450, rate: 17.5 }])).toBe('457,00 – 450,00 ₺ ve altı')
  })
  it('says in words that both limits are included', () => {
    expect(bandLimitHint([bands[1]])).toBe('563,83 ₺ ile 510,42 ₺ arası (ikisi de dahil)')
    expect(bandLimitHint([bands[0]])).toBe('563,84 ₺ ve üstü (563,84 ₺ dahil)')
    expect(bandLimitHint([bands[3]])).toBe('457,00 ₺ ve altı (457,00 ₺ dahil)')
    expect(bandLimitHint([bands[1], bands[1]])).toBe('563,83 ₺ ile 510,42 ₺ arası (ikisi de dahil)')
    expect(bandLimitHint([undefined])).toBeUndefined()
  })
})

describe('saved tariff picks', () => {
  it('sends the picks in row order and reads them back as they were', () => {
    const picks = new Map<string, TariffPick>([['b', { tier: 2, price: null }], ['a', { tier: null, price: 400.1 }], ['c', { tier: null, price: null }]])
    const bulk: TariffBulk = { kind: 'tier', tier: 4, minRate: 20, minAmount: null, maxRate: null, maxAmount: null }
    const body = selectionBody(picks, bulk)
    expect(body).toEqual({ bulk: 'tier', tier: 4, minRate: 20, minAmount: null, maxRate: null, maxAmount: null,
      choices: [{ rowId: 'a', tier: null, price: 400.1 }, { rowId: 'b', tier: 2, price: null }, { rowId: 'c', tier: null, price: null }] })
    const state = selectionState(body)
    expect(state.bulk).toEqual(bulk)
    expect([...state.picks].sort()).toEqual([...picks].sort())
    // The same picks in another order read the same, so an unchanged page sends nothing.
    expect(JSON.stringify(selectionBody(state.picks, state.bulk))).toBe(JSON.stringify(body))
  })

  it('keeps no condition without a pick for every row and reads nothing saved as no pick', () => {
    expect(selectionBody(new Map(), { ...noBulk, minRate: 5 })).toEqual({ bulk: null, tier: null, minRate: null, minAmount: null, maxRate: null, maxAmount: null, choices: [] })
    expect(selectionState(undefined)).toEqual({ picks: new Map(), bulk: noBulk })
    expect(selectionState({ bulk: 'other', tier: 3, minRate: 1, minAmount: null, maxRate: null, maxAmount: null, choices: [] }).bulk).toEqual(noBulk)
    expect(selectionState({ bulk: 'amount', tier: null, minRate: null, minAmount: 50, maxRate: null, maxAmount: null, choices: [] }).bulk).toEqual({ kind: 'amount', tier: 1, minRate: null, minAmount: 50, maxRate: null, maxAmount: null })
  })

  it('tells how many prices the Trendyol file carries and when it was written again', () => {
    expect(exportMessage(12, false)).toMatch(/^12 ürünün fiyatı Trendyol tarife dosyasına yazıldı/)
    expect(exportMessage(Number.NaN, false)).toMatch(/^Seçilen ürünlerin fiyatı/)
    expect(exportMessage(1, true)).toContain('aynı tarife dosyasını bir kez daha yükleyin')
  })
})

describe('commission tariff periods', () => {
  // Trendyol's file of 31 Oct 2026: a 3-day and a 4-day period, stored as a tariff each (the end exclusive, in UTC).
  const period = (id: string, start: string, end: string, values: Partial<CommissionTariff> = {}) =>
    ({ id, platformCode: 'TRENDYOL', periodStart: start, periodEnd: end, periodText: id, fileName: '930112.xlsx', uploadedAt: start, rowCount: 641, matchedRowCount: 600, isCurrent: false, ...values }) as CommissionTariff
  const three = period('p3', '2026-10-29T05:00:00Z', '2026-11-01T05:00:00Z', { periodLabel: '3 Gün', groupId: 'p3' })
  const four = period('p4', '2026-11-01T05:00:00Z', '2026-11-05T05:00:00Z', { periodLabel: '4 Gün', groupId: 'p3' })
  const older = period('old', '2026-10-22T05:00:00Z', '2026-10-29T05:00:00Z')

  it('lists a file once with its periods in order, a tariff of an older server as a file of its own', () => {
    const groups = tariffGroups([four, three, older])
    expect(groups.map(group => `${group.id}:${group.periods.map(item => item.id).join(',')}`)).toEqual(['p3:p3,p4', 'old:old'])
  })

  it('opens the period in force now, else the first', () => {
    expect(defaultPeriod([three, { ...four, isCurrent: true }])?.id).toBe('p4')
    expect(defaultPeriod([three, four])?.id).toBe('p3')
    expect(defaultPeriod([])).toBeNull()
  })

  it('names the span and each period as the tabs show them, up to the last minute of each with its hour', () => {
    expect(groupRangeText([three, four])).toBe('29 Eki 2026 08:00 – 5 Kas 2026 07:59')
    expect(periodTabLabel(three)).toBe('3 Gün (29 Eki 08:00 – 1 Kas 07:59)')
    expect(periodTabLabel(four)).toBe('4 Gün (1 Kas 08:00 – 5 Kas 07:59)')
    // Without the file's name for it, a period is named by its days.
    expect(periodTabLabel(older)).toBe('7 Gün (22 Eki 08:00 – 29 Eki 07:59)')
  })

  it('names the two periods together as the 7-day tab and weighs what a price leaves by each period\'s days', () => {
    expect([periodDays(three), periodDays(four)]).toEqual([3, 4])
    expect(weekTabLabel([three, four])).toBe('7 Gün (29 Eki 08:00 – 5 Kas 07:59)')
    // 3 days leaving 100 ₺ and 4 days leaving 135 ₺: (3 × 100 + 4 × 135) / 7 = 120 ₺ a sale.
    expect(weekAverage([{ days: 3, value: 100 }, { days: 4, value: 135 }])).toBe(120)
    expect(weekAverage([{ days: 3, value: 173.49 }, { days: 4, value: 176.77 }])).toBe(175.36)
    expect(weekAverage([{ days: 3, value: -10 }, { days: 4, value: 4 }])).toBe(-2)
    // A period whose profit is not known leaves the week's unknown.
    expect(weekAverage([{ days: 3, value: 100 }, { days: 4, value: null }])).toBeNull()
    expect(weekAverage([])).toBeNull()
  })

  // Trendyol's file of 17 Dec 2026, "15 Aralık 08.00-18 Aralık 07.59" (3 Gün) and "18 Aralık 08.00-22 Aralık 07.59" (4 Gün),
  // uploaded with 15–22 Aralık picked before the picked days took the file's hours: stored 15 Aralık 00:00 – 23 Aralık
  // 00:00 (eight days). The tabs and the day count follow the file's own seven days; the card warns about the rest.
  const file3 = { filePeriodStart: '2026-12-15T05:00:00Z', filePeriodEnd: '2026-12-18T05:00:00Z' }
  const file4 = { filePeriodStart: '2026-12-18T05:00:00Z', filePeriodEnd: '2026-12-22T05:00:00Z' }
  const dec3 = period('d3', '2026-12-14T21:00:00Z', '2026-12-18T05:00:00Z', { periodLabel: '3 Gün', groupId: 'd3', ...file3 })
  const dec4 = period('d4', '2026-12-18T05:00:00Z', '2026-12-22T21:00:00Z', { periodLabel: '4 Gün', groupId: 'd3', ...file4 })

  it('counts a week stored on whole days by the file\'s own seven days and warns that the picked days differ', () => {
    expect([periodDays(dec3), periodDays(dec4)]).toEqual([3, 4])
    expect(weekTabLabel([dec3, dec4])).toBe('7 Gün (15 Ara 08:00 – 22 Ara 07:59)')
    expect(periodTabLabel(dec3)).toBe('3 Gün (15 Ara 08:00 – 18 Ara 07:59)')
    expect(periodTabLabel(dec4)).toBe('4 Gün (18 Ara 08:00 – 22 Ara 07:59)')
    // What the calculations use: the picked days.
    expect(groupRangeText([dec3, dec4])).toBe('15–22 Ara 2026')
    expect(validityMismatch([dec3, dec4])).toBe('Dosyadaki dönemler 15 Aralık 08:00 – 22 Aralık 07:59; girilen geçerlilik 15 Aralık 00:00 – 22 Aralık 23:59. '
      + 'Avantajlı Ürün Etiketi ve Flash Ürünler komisyonu girilen tarihlerle hesaplanır. '
      + "Dosyanın saatlerine dönmek için Tarihleri Değiştir'de aynı günleri kaydedin.")
    // Saved again with the file's hours: no warning, and the span is the file's.
    const fixed = [{ ...dec3, periodStart: file3.filePeriodStart }, { ...dec4, periodEnd: file4.filePeriodEnd }]
    expect(validityMismatch(fixed)).toBeNull()
    expect(groupRangeText(fixed)).toBe('15 Ara 2026 08:00 – 22 Ara 2026 07:59')
    // An older server's answer without the file's span: no warning, the stored days.
    expect(validityMismatch([three, four])).toBeNull()
    expect(validityDays([dec3, dec4])).toEqual({ from: '2026-12-15', to: '2026-12-22' })
  })

  it('reads whole days as days, both included', () => {
    const week = period('w', '2026-12-14T21:00:00Z', '2026-12-21T21:00:00Z')
    expect(periodTabLabel(week)).toBe('7 Gün (15–21 Ara 2026)')
    expect(periodTabLabel(period('m', '2026-10-28T21:00:00Z', '2026-11-01T21:00:00Z'))).toBe('4 Gün (29 Eki – 1 Kas 2026)')
    expect(weekTabLabel([period('a', '2026-12-14T21:00:00Z', '2026-12-17T21:00:00Z'), period('b', '2026-12-17T21:00:00Z', '2026-12-21T21:00:00Z')])).toBe('7 Gün (15–21 Ara 2026)')
  })

  it('tells how many products took the open period\'s price where the periods\' prices differ', () => {
    expect(exportMessage(3, false, 1, '3 Gün')).toContain('1 üründe iki dönem için farklı fiyat seçili; dosya ürün başına tek fiyat taşıdığından bu ürünlere 3 Gün döneminin fiyatı yazıldı.')
    expect(exportMessage(3, false, 0, '3 Gün')).not.toContain('farklı fiyat')
  })
})

describe('mostProfit', () => {
  const choice = (remaining: number | null) => ({ tier: 2, price: 563.83, rate: 20.8, commission: 117.28, remaining, costs: null })
  it('takes the variant leaving the most at the band\'s price, never one whose profit is unknown', () => {
    // A model whose sizes leave 150,75 and 170,75 ₺ at 563,83 ₺: the badge shows 170,75 ₺.
    expect(mostProfit([choice(150.75), choice(170.75), choice(null)])?.remaining).toBe(170.75)
    expect(mostProfit([choice(-20), choice(-5)])?.remaining).toBe(-5)
    expect(mostProfit([choice(null)])).toBeNull()
  })
})

describe('bestTiers', () => {
  it('stars the band leaving the most, every one on a tie, never an unknown one', () => {
    // RYP004: 563,84+ leaves 173,49, 510–563 176,77, 457–510 144,34.
    expect([...bestTiers([[1, 173.49], [2, 176.77], [3, 144.34], [4, null]])]).toEqual([2])
    expect([...bestTiers([[1, 120], [2, 120], [3, 90]])]).toEqual([1, 2])
    expect([...bestTiers([[1, -5], [2, -2], [3, null]])]).toEqual([2])
    expect(bestTiers([[1, null], [2, null]]).size).toBe(0)
  })
})
