import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, click, render } from '../../../test/render'
import { cancelRowText, microCountryRows, OrderMetricCards, resentTipText } from './OrderMetricCards'

afterEach(cleanup)

const metric = (value: number | undefined, loading = false) => ({ value, loading })
const newRows = [{ key: 'ty', code: 'TRENDYOL', name: 'Trendyol', units: 36 }, { key: 'pz', code: 'PAZARAMA', name: 'Pazarama', units: 1 }]
const props = (extra: Partial<Parameters<typeof OrderMetricCards>[
  0
]> = {
  }) => (
  {
    newOrders: metric(12),
    newUnits: 37,
    newRows,
    processing: metric(1234),
    processingUnits: 2,
    processingRows: [{ key: 'pz', code: 'PAZARAMA', name: 'Pazarama', units: 2 }],
    late: metric(2),
    microExport: metric(186),
    microCountries: { SA: 55, BG: 40, RO: 33, AZ: 24, GR: 22, AE: 12 },
    cancelled: metric(68),
    cancelledUnits: 75,
    partiallyCancelled: metric(1),
    partialUnits: 2,
    resent: metric(3),
    ...extra
  }
)
const card = (host: HTMLElement, title: string) => Array.from(host.querySelectorAll('article')).find(item => item.querySelector('small')?.textContent === title)!

describe('order summary cards', () => {

  it('reads a store row as packages and units when the packages are known', () => {
    const { host } = render(<OrderMetricCards {...props({ newRows: [{ key: 'ty', code: 'TRENDYOL', name: 'Trendyol', units: 25, packages: 19 }] })} />)
    expect(card(host, 'Yeni Sipariş').querySelector('.rr-metric-tip-r b')?.textContent).toBe('19 paket, 25 adet')
  })

  it('lists the cargo companies in words under the stores, after a line', () => {
    const { host } = render(<OrderMetricCards {...props({ newCargo: [{ cargo: 'Trendyol Express Marketplace', orders: 11, units: 30 }, { cargo: '', orders: 1, units: 7 }] })} />)

    const tip = card(host, 'Yeni Sipariş').querySelector('.rr-metric-tip')!
    expect(tip.querySelector('.rr-metric-tip-sep')).not.toBeNull()
    expect(Array.from(tip.querySelectorAll('.rr-metric-tip-cargo')).map(row => row.textContent)).toEqual(['Trendyol Express11 paket', 'Kargo Belirlenmedi1 paket'])
    expect(tip.querySelector('.rr-metric-tip-cargo img')).toBeNull()
  })
  it('shows six cards in one grid, a title and a package count each, with their products on Yeni Sipariş and İşleme Alınan', () => {
    const { host } = render(<OrderMetricCards {...props()} />)

    const row = host.querySelector('.rr-metrics.rr-metrics-6')!
    const cards = Array.from(row.querySelectorAll('article')).map(item => [item.querySelector('small')?.textContent, item.querySelector('strong')?.textContent])
    expect(cards).toEqual([
      ['Yeni Sipariş', '12 Paket | 37 Adet Ürün'],
      ['İşleme Alınan', `${(1234).toLocaleString('tr-TR')} Paket | 2 Adet Ürün`],
      ['Geciken', '2 Paket'],
      ['Mikro İhracat Sipariş', '186 Paket'],
      ['İptal', '68 Paket'],
      ['Yeniden Gönderim', '3 Paket']
    ])
    // Neither Kargoda nor Kargolanacak Ürün Adedi is a card any more.
    expect(card(host, 'Kargoda')).toBeUndefined()
    expect(card(host, 'Kargolanacak Ürün Adedi')).toBeUndefined()
  })

  it('waits for the summary, shows a missing or empty count as a dash and never shows unknown units as 0', () => {
    const {
      host
    } = render(<OrderMetricCards {
      ...props({
        newOrders: metric(undefined, true),
        newUnits: undefined,
        newRows: undefined,
        processing: metric(undefined, true),
        late: metric(undefined),
        microExport: metric(undefined, true),
        microCountries: undefined,
        cancelled: metric(undefined, true),
        cancelledUnits: undefined,
        partiallyCancelled: metric(undefined, true),
        resent: metric(undefined, true)
      })
    } />)

    const values = Array.from(host.querySelectorAll('article strong')).map(value => value.textContent)
    expect(values).toEqual(['…', '…', '—', '…', '…', '…'])
    // While the data loads, the chip is not drawn and no hover panel opens (an empty card has none).
    expect(host.querySelector('.rr-metric-chip')).toBeNull()
    expect(host.querySelectorAll('.rr-metric-tip-r:not(.is-empty)')).toHaveLength(0)
    expect(host.querySelectorAll('.rr-metric-tip')).toHaveLength(0)
    cleanup()
    // An older API: the packages without their products.
    const older = render(<OrderMetricCards {...props({ newUnits: undefined, newRows: undefined, processingUnits: undefined, processingRows: undefined, cancelledUnits: undefined, partialUnits: undefined })} />).host
    expect(card(older, 'Yeni Sipariş').querySelector('strong')!.textContent).toBe('12 Paket')
    expect(card(older, 'İşleme Alınan').querySelector('strong')!.textContent).toBe(`${(1234).toLocaleString('tr-TR')} Paket`)
    expect(older.querySelector('.rr-metric-chip')!.textContent).toBe('1 Kısmi İptal')
  })

  // L49-12 (owner, 5 Nov 2026: no card opens a list): Mikro İhracat, İptal and Yeniden Gönderim were buttons that did nothing.
  it('has nothing to press on a card but its (i) and the gear', () => {
    const { host } = render(<OrderMetricCards {...props({ onOpenResentRecords: () => undefined })} />)

    const chip = host.querySelector('.rr-metric-chip')!
    expect(chip.textContent).toBe('1 Kısmi İptal | 2 Adet Ürün')
    // The units are their own span (hidden on a phone, where the chip is one "N Kısmi İptal" line) and sit in the chip's tip too.
    expect(chip.querySelector('.rr-metric-adet')?.textContent).toContain('2 Adet Ürün')
    expect([...host.querySelectorAll('button')].filter(button => !button.matches('.rr-tip-mark')).map(button => button.getAttribute('aria-label'))).toEqual(['Yeniden Gönderim Ekle'])
    expect(host.querySelector('[aria-pressed], [role="button"], [tabindex]')).toBeNull()
  })

  it('keeps the cancelled count and its pulsing chip together, and draws no chip when no order is partly cancelled', () => {
    const { host } = render(<OrderMetricCards {...props()} />)
    const cancelled = card(host, 'İptal')
    expect(cancelled.classList.contains('rr-metric-chipped')).toBe(true)
    // The decorative background icon comes first, then the title with its figure, the chip and the hover panel.
    expect(Array.from(cancelled.children).map(child => child.className)).toEqual(['rv-card-bg', 'rr-metric-open', 'rr-metric-chip rr-metric-chip-alert'])
    cleanup()

    const plain = render(<OrderMetricCards {...props({ partiallyCancelled: metric(0) })} />).host
    expect(plain.querySelector('.rr-metric-chip')).toBeNull()
    expect(card(plain, 'İptal').classList.contains('rr-metric-chipped')).toBe(false)
    expect(plain.querySelectorAll('.rr-metric-open')).toHaveLength(3)
  })

  it('lists the countries of the pending micro-export orders on hover, the biggest first', () => {
    const { host } = render(<OrderMetricCards {...props()} />)

    const micro = card(host, 'Mikro İhracat Sipariş')
    // No day heading: the card counts the pending orders, whatever day they were placed.
    expect(micro.querySelector('.rr-metric-tip-h')).toBeNull()
    // The panel says it; a native title would open over it.
    expect(micro.getAttribute('title')).toBeNull()
    const rows = Array.from(micro.querySelectorAll('.rr-metric-tip-r')).map(row => [row.querySelector('span')?.textContent, row.querySelector('b')?.textContent, row.querySelector('svg.rr-omark-flag') !== null])
    expect(rows).toEqual([
      ['Suudi Arabistan', '55', true], ['Bulgaristan', '40', true], ['Romanya', '33', true],
      ['Azerbaycan', '24', true], ['Yunanistan', '22', true], ['Birleşik Arap Emirlikleri', '12', true]
    ])
  })

  it('lists the processing orders\' products per store on hover like Yeni Sipariş', () => {
    const { host } = render(<OrderMetricCards {...props()} />)
    const processing = card(host, 'İşleme Alınan')
    expect(processing.className).toBe('rr-warn rr-metric-tipped')
    expect(Array.from(processing.querySelectorAll('.rr-metric-tip-r')).map(row => row.textContent)).toEqual(['Pazarama2 adet'])
    cleanup()
    expect(card(render(<OrderMetricCards {...props({ processingRows: [] })} />).host, 'İşleme Alınan').className).toBe('rr-warn')
  })

  it('lists the new orders\' products per store on hover, and draws no panel without them', () => {
    const { host } = render(<OrderMetricCards {...props()} />)

    const fresh = card(host, 'Yeni Sipariş')
    expect(fresh.classList.contains('rr-metric-tipped')).toBe(true)
    expect(fresh.querySelector('button.rr-tip-mark')?.getAttribute('aria-label')).toBe('Yeni Sipariş hakkında'); expect(fresh.hasAttribute('tabindex')).toBe(false)
    expect(Array.from(fresh.querySelectorAll('.rr-metric-tip-r')).map(row => [row.querySelector('span')?.textContent, row.querySelector('b')?.textContent])).toEqual([['Trendyol', '36 adet'], ['Pazarama', '1 adet']])
    cleanup()
    const none = render(<OrderMetricCards {...props({ newRows: [] })} />).host
    expect(card(none, 'Yeni Sipariş').querySelector('.rr-metric-tip')).toBeNull()
    expect(card(none, 'Yeni Sipariş').querySelector('.rr-tip-mark')).toBeNull()
  })

  it('shows the unshipped resends as a bare count, like the other cards', () => {
    const { host } = render(<OrderMetricCards {...props()} />)

    expect(card(host, 'Yeniden Gönderim').querySelector('.rr-metric-note')).toBeNull()
  })

  // Geciken warns only above 0: a red number and a softly pulsing red box (rr-alert); at 0 it is as plain as the other
  // cards. İptal keeps just its red number above 0 and is plain at 0. Yeni Sipariş keeps its amber tone either way.
  it('shows a dash with a reason, not a number or an endless "…", when the summary could not be read', () => {
    const failed = { value: undefined, loading: false, error: true }
    const { host } = render(<OrderMetricCards {...props({ newOrders: failed, newUnits: undefined, newRows: undefined, processing: failed, processingUnits: undefined, processingRows: undefined, late: failed })} />)
    for (const title of ['Yeni Sipariş', 'İşleme Alınan', 'Geciken']) {
      const strong = card(host, title).querySelector('strong')!
      expect(strong.textContent).toBe('—')
      expect(strong.getAttribute('title')).toBe('Sayı okunamadı; sayfayı yenileyip tekrar deneyin.')
    }
    expect(card(host, 'Geciken').classList.contains('rr-bad')).toBe(false)
  })

  it('warns with Geciken and İptal only above zero', () => {
    const classes = (host: HTMLElement) => Object.fromEntries(Array.from(host.querySelectorAll('article')).map(item => [item.querySelector('small')?.textContent, item.className]))
    const warning = render(<OrderMetricCards {...props({ late: metric(3), cancelled: metric(68), partiallyCancelled: metric(0) })} />).host
    expect(classes(warning)['Geciken']).toBe('rr-bad rr-alert rr-metric-tipped')
    expect(classes(warning)['İptal']).toBe('rr-bad rr-metric-link rr-metric-tipped')
    expect(classes(warning)['Yeni Sipariş']).toBe('rr-warn rr-metric-tipped')
    cleanup()
    const quiet = render(<OrderMetricCards {...props({ late: metric(0), cancelled: metric(0), partiallyCancelled: metric(0), newRows: [] })} />).host
    expect(classes(quiet)['Geciken']).toBe('rr-metric-tipped')
    expect(classes(quiet)['İptal']).toBe('rr-metric-link rr-metric-tipped')
    expect(classes(quiet)['Yeni Sipariş']).toBe('rr-warn')
    cleanup()
    // While the summary loads nothing warns.
    const loading = render(<OrderMetricCards {...props({ late: metric(undefined, true), cancelled: metric(undefined, true), partiallyCancelled: metric(0) })} />).host
    expect(classes(loading)['Geciken']).toBe('rr-metric-tipped')
    expect(classes(loading)['İptal']).toBe('rr-metric-link rr-metric-tipped')
  })

  it('puts the orders of no known country last and shows only the empty row without countries', () => {
    expect(microCountryRows({ '': 4, SA: 2, BG: 2, RO: 0 })).toEqual([['BG', 2], ['SA', 2], ['', 4]])
    expect(microCountryRows(undefined)).toEqual([])
    const { host } = render(<OrderMetricCards {...props({ microExport: metric(0), microCountries: {} })} />)
    const micro = card(host, 'Mikro İhracat Sipariş')
    expect(micro.querySelector('.rr-metric-tip')).toBeNull()
    expect(micro.classList.contains('rr-metric-tipped')).toBe(true)
    // Without countries a native title says what it counts.
    expect(micro.getAttribute('title')).toBe('Kargoya verilmemiş mikro ihracat siparişleri')
  })

  it('lists the stores of Geciken, İptal and Yeniden Gönderim on hover while they count any', () => {
    const lateRows = [{ key: 'ty', code: 'TRENDYOL', name: 'Trendyol', packages: 2 }]
    const resentRows = [{ key: 'hb', code: 'HEPSIBURADA', name: 'Hepsiburada', packages: 3 }]
    const cancelledRows = [{ key: 'ty', code: 'TRENDYOL', name: 'Trendyol', packages: 68, units: 75, partial: 0, partialUnits: 0 }, { key: 'hb', code: 'HEPSIBURADA', name: 'Hepsiburada', packages: 0, units: 0, partial: 1, partialUnits: 2 }]
    const tip = (host: HTMLElement, title: string) => Array.from(card(host, title).querySelectorAll('.rr-metric-tip-r')).map(row => [row.querySelector('span')?.textContent, row.querySelector('b')?.textContent])
    const { host } = render(<OrderMetricCards {...props({ lateRows, resentRows, cancelledRows })} />)
    expect(tip(host, 'Geciken')).toEqual([['Trendyol', '2 paket']])
    expect(tip(host, 'Yeniden Gönderim')).toEqual([['Hepsiburada', '3 paket']])
    expect(tip(host, 'İptal')).toEqual([['Trendyol', '68 paket, 75 adet'], ['Hepsiburada', '1 kısmi, 2 adet']])
    expect(card(host, 'Geciken').className).toBe('rr-bad rr-alert rr-metric-tipped')
    expect(card(host, 'İptal').className).toBe('rr-bad rr-metric-link rr-metric-chipped rr-metric-tipped')
    // The panel says it; a native title would open over it.
    expect(card(host, 'İptal').getAttribute('title')).toBeNull()
    cleanup()
    // At 0 a card lists no store: the panel is still there with its one empty row.
    const quiet = render(<OrderMetricCards {...props({ late: metric(0), resent: metric(0), cancelled: metric(0), partiallyCancelled: metric(0), lateRows, resentRows, cancelledRows })} />).host
    for (const title of ['Geciken', 'İptal', 'Yeniden Gönderim']) {
      expect(card(quiet, title).querySelector('.rr-metric-tip')).toBeNull()
    }
    expect(card(quiet, 'Geciken').querySelector('.rr-tip-mark')).toBeNull()
  })

  it('writes an İptal store row with its partly cancelled orders and leaves unknown units out', () => {
    expect(cancelRowText({ packages: 2, units: 3, partial: 1, partialUnits: 1 })).toBe('2 paket, 3 adet; 1 kısmi, 1 adet')
    expect(cancelRowText({ packages: 2, units: undefined, partial: 0, partialUnits: undefined })).toBe('2 paket')
  })

  // Owner, 23 Nov 2026: the gear keeps records (marketplace + order number) instead of a typed count.
  describe('Yeniden Gönderim gear', () => {
    const gear = (host: HTMLElement) => card(host, 'Yeniden Gönderim').querySelector<HTMLButtonElement>('button[aria-label="Yeniden Gönderim Ekle"]')
    const figure = (host: HTMLElement) => card(host, 'Yeniden Gönderim').querySelector('.rr-metric-pk')?.textContent

    it('has no gear without a window to open, and opens it', () => {
      const plain = render(<OrderMetricCards {...props()} />).host
      expect(gear(plain)).toBeNull()
      cleanup()
      const onOpen = vi.fn()
      const { host } = render(<OrderMetricCards {...props({ onOpenResentRecords: onOpen })} />)
      click(gear(host)!)
      expect(onOpen).toHaveBeenCalledTimes(1)
    })

    it('counts the listed rows only; an old typed count is named beside the figure, never added to it', () => {
      const { host } = render(<OrderMetricCards {...props({ resentReminder: 4, onOpenResentRecords: () => undefined })} />)
      expect(figure(host)).toContain('3 Paket')
      expect(figure(host)).toContain('Eski Hatırlatma: 4')
      expect(figure(host)).not.toContain('7')
      cleanup()
      const zero = render(<OrderMetricCards {...props({ resent: metric(0), resentReminder: 0, onOpenResentRecords: () => undefined })} />).host
      expect(figure(zero)).not.toContain('Eski Hatırlatma')
    })
  })
})

// Owner, 23 Nov 2026: the Yeniden Gönderim hover says what it counts.
describe('resend card hover', () => {
  it('names the exchanges among the resends waiting for the carrier', () => {
    expect(resentTipText({ packages: 1, exchanges: 1 })).toBe('1 paket (değişim, kargoya verilmesi bekleniyor)')
    expect(resentTipText({ packages: 3, exchanges: 1 })).toBe('3 paket, 1 değişim')
    expect(resentTipText({ packages: 2, exchanges: 0 })).toBe('2 paket')
    expect(resentTipText({ packages: 2 })).toBe('2 paket')
  })
})
