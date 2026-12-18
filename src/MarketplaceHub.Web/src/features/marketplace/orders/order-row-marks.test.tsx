import { act } from 'react'
import { afterEach, describe, expect, it } from 'vitest'
import { cleanup, render } from '../../../test/render'
import { BuyerTypeTag, buyerTypeLabel, OrderRowMarkIcons, unreadableLinesLabel, type OrderRowMarks } from './order-row-marks'

afterEach(cleanup)

const none: OrderRowMarks = { microExport: false, microExportCountryCode: null, deliveryPoint: false, deliveryPointType: null, fastDeliveryType: null }
// A mark's tip: its data-tip, or (the micro-export and Belirsiz marks) the text of the card it describes itself by.
const tipText = (mark: Element) => mark.getAttribute('data-tip') ?? document.getElementById(mark.getAttribute('aria-describedby') ?? '')?.textContent ?? null
const tips = (host: HTMLElement) => Array.from(host.querySelectorAll('.rr-omark')).map(mark => [tipText(mark), mark.getAttribute('aria-label')])

describe('order row marks', () => {
  it('shows the flag, the fast delivery and (last, the orange one) the delivery point icons, each with its explanation', () => {
    const { host } = render(<OrderRowMarkIcons marks={{ microExport: true, microExportCountryCode: 'RO', deliveryPoint: true, deliveryPointType: null, fastDeliveryType: 'SameDayShipping' }} />)

    expect(tips(host)).toEqual([
      ['Mikro İhracat · Romanya', 'Mikro İhracat · Romanya'],
      ['Aynı Gün Kargo', 'Aynı Gün Kargo'],
      ['Teslimat Noktası Siparişi', 'Teslimat Noktası Siparişi'],
    ])
    expect(host.querySelector('.rr-omark-micro .rr-omark-flag')).not.toBeNull()
    expect(host.querySelector('img')).toBeNull()
  })

  // Review O-2 (27 Nov 2026): an order the micro-export rule cannot tell is marked Belirsiz, its tip the rule's reason.
  it('marks an order whose micro-export kind is unknown as Belirsiz with the reason', () => {
    const { host } = render(<OrderRowMarkIcons marks={{ ...none, microExportUnknownReason: 'Trendyol paketinde mikro ihracat alanı (micro) yok' }} />)
    expect(tips(host)).toEqual([['Belirsiz · Trendyol paketinde mikro ihracat alanı (micro) yok', 'Belirsiz · Trendyol paketinde mikro ihracat alanı (micro) yok']])
    expect(host.querySelector('.rr-omark-unknown .rr-omark-word')?.textContent).toBe('Belirsiz')
    // Its card is drawn on the page body (no table cell or scroll box can cut it) and opens on focus.
    const mark = host.querySelector<HTMLButtonElement>('.rr-omark-unknown')!
    const card = document.getElementById(mark.getAttribute('aria-describedby')!)!
    expect(host.contains(card)).toBe(false)
    expect(card.getAttribute('role')).toBe('tooltip')
    expect(card.className).toContain('rr-omark-tip')
    // A micro-export order never shows it.
    const micro = render(<OrderRowMarkIcons marks={{ ...none, microExport: true, microExportUnknownReason: 'x' }} />)
    expect(micro.host.querySelector('.rr-omark-unknown')).toBeNull()
  })

  // 28 Nov 2026: every mark (not only micro export and Belirsiz) shows its tip as the shared card on the page body.
  it('draws every mark\'s tip as a body-level tooltip, never as a ::after of the row', () => {
    const { host } = render(<OrderRowMarkIcons marks={{ microExport: true, microExportCountryCode: 'RO', deliveryPoint: true, deliveryPointType: null, fastDeliveryType: 'SameDayShipping' }} unreadableLines={1} />)
    const marks = Array.from(host.querySelectorAll('.rr-omark'))
    expect(marks.map(mark => mark.className.match(/rr-omark-(unreadable|micro|fast|point)/)?.[1])).toEqual(['unreadable', 'micro', 'fast', 'point'])
    for (const mark of marks) {
      expect(mark.hasAttribute('data-tip')).toBe(false)
      const card = document.getElementById(mark.getAttribute('aria-describedby')!)!
      expect(card.getAttribute('role')).toBe('tooltip')
      expect(card.className).toContain('rr-omark-tip')
      expect(card.parentElement).toBe(document.body)
      expect(host.contains(card)).toBe(false)
      expect(card.hidden).toBe(true)
    }
    // A tap opens the card of the mark that was tapped, under it and inside the window.
    const fast = host.querySelector<HTMLElement>('.rr-omark-fast')!
    act(() => fast.click())
    const card = document.getElementById(fast.getAttribute('aria-describedby')!)!
    expect(card.hidden).toBe(false)
    expect(card.textContent).toBe('Aynı Gün Kargo')
    expect(card.style.left).not.toBe('')
  })

  it.each([
    ['TodayDelivery', 'Bugün Teslimat'],
    ['SameDayShipping', 'Aynı Gün Kargo'],
    ['FastDelivery', 'Hızlı Teslimat'],
  ])('names the fast delivery type %s', (type, label) => {
    const { host } = render(<OrderRowMarkIcons marks={{ ...none, fastDeliveryType: type }} />)
    expect(tips(host)).toEqual([[label, label]])
  })

  it('shows nothing when the order has no marks or the fast delivery value is unknown', () => {
    expect(render(<OrderRowMarkIcons marks={null} />).host.querySelector('.rr-omarks')).toBeNull()
    expect(render(<OrderRowMarkIcons marks={undefined} />).host.querySelector('.rr-omarks')).toBeNull()
    expect(render(<OrderRowMarkIcons marks={none} />).host.querySelector('.rr-omarks')).toBeNull()
    expect(render(<OrderRowMarkIcons marks={{ ...none, fastDeliveryType: 'SomethingNew' }} />).host.querySelector('.rr-omarks')).toBeNull()
  })

  it('shows only the marks that are set', () => {
    const { host } = render(<OrderRowMarkIcons marks={{ ...none, deliveryPoint: true, deliveryPointType: 'KTN' }} />)
    expect(tips(host)).toEqual([['Teslimat Noktası Siparişi', 'Teslimat Noktası Siparişi']])
    expect(host.querySelector('.rr-omark-micro, .rr-omark-fast')).toBeNull()
  })

  it('keeps the micro export mark without a flag when the country is unknown, and names a country it has no drawing for by its code', () => {
    const unknown = render(<OrderRowMarkIcons marks={{ ...none, microExport: true }} />).host
    expect(tips(unknown)).toEqual([['Mikro İhracat', 'Mikro İhracat']])
    expect(unknown.querySelector('.rr-omark-flag')).toBeNull()
    cleanup()
    const other = render(<OrderRowMarkIcons marks={{ ...none, microExport: true, microExportCountryCode: 'FR' }} />).host
    expect(tips(other)).toEqual([['Mikro İhracat · FR', 'Mikro İhracat · FR']])
  })

  it.each([
    ['SA', 'Suudi Arabistan'], ['AZ', 'Azerbaycan'], ['BG', 'Bulgaristan'], ['RO', 'Romanya'], ['GR', 'Yunanistan'], ['AE', 'Birleşik Arap Emirlikleri'],
  ])('draws the %s flag for the storefront countries', (code, name) => {
    const { host } = render(<OrderRowMarkIcons marks={{ ...none, microExport: true, microExportCountryCode: code }} />)
    expect(tips(host)).toEqual([[`Mikro İhracat · ${name}`, `Mikro İhracat · ${name}`]])
    expect(host.querySelector('.rr-omark-flag')).not.toBeNull()
  })

  // Every marketplace: a product line that could not be read marks the order, with or without other marks.
  it('marks an order with unreadable product lines, first, and says no invoice is issued', () => {
    const alone = render(<OrderRowMarkIcons marks={null} unreadableLines={2} />).host
    expect(tips(alone)).toEqual([[unreadableLinesLabel(2), unreadableLinesLabel(2)]])
    expect(unreadableLinesLabel(2)).toContain('Okunamayan Ürün Satırı (2)')
    expect(unreadableLinesLabel(2)).toContain('fatura kesilmez')
    // PTT AVM sends no order total: the amount is the read lines' sum and the tip says it may be short.
    expect(unreadableLinesLabel(2)).not.toContain('Tutar eksik olabilir')
    expect(unreadableLinesLabel(2, true)).toContain('Tutar eksik olabilir')
    const ptt = render(<OrderRowMarkIcons marks={null} unreadableLines={1} amountMayBeIncomplete />).host
    expect(tips(ptt)[0][0]).toBe(unreadableLinesLabel(1, true))
    cleanup()
    const withOthers = render(<OrderRowMarkIcons marks={{ ...none, deliveryPoint: true }} unreadableLines={1} />).host
    expect(tips(withOthers).map(([tip]) => tip)).toEqual([unreadableLinesLabel(1), 'Teslimat Noktası Siparişi'])
    cleanup()
    expect(render(<OrderRowMarkIcons marks={none} unreadableLines={0} />).host.querySelector('.rr-omarks')).toBeNull()
  })
})

// The buyer kind by the invoice's rule, on every marketplace: one tag and its tone, with no tooltip.
describe('buyer type tag', () => {
  it.each([
    ['Individual', 'Pazaryeri bireysel olarak işaretledi', 'Bireysel', 'rr-buyer-individual'],
    ['Corporate', 'Vergi numarası var', 'Kurumsal', 'rr-buyer-corporate'],
    ['CorporateTaxIdMissing', 'Şirket adı var, vergi numarası yok — fatura kesilirken sorulacak', 'Kurumsal (Vergi No Yok)', 'rr-buyer-missing'],
    ['CorporateTaxIdUnclear', 'Hepsiburada alıcı türünü açıkça bildirmedi (vergi bilgileri eksik ya da çelişkili) — fatura kesilmez, siz kontrol edersiniz', 'Kurumsal (Vergi No Belirsiz)', 'rr-buyer-missing'],
  ])('shows %s as its label without a tooltip', (kind, reason, label, tone) => {
    const { host } = render(<BuyerTypeTag buyerType={{ kind, reason }} />)
    const tag = host.querySelector('.rr-buyer-tag')
    expect(tag?.textContent).toBe(label)
    expect(tag?.classList.contains(tone)).toBe(true)
    expect(tag?.hasAttribute('title')).toBe(false)
    expect(tag?.hasAttribute('data-tip')).toBe(false)
    expect(buyerTypeLabel(kind)).toBe(label)
  })

  it('shows nothing when the buyer type is missing or unknown', () => {
    expect(render(<BuyerTypeTag buyerType={null} />).host.querySelector('.rr-buyer-tag')).toBeNull()
    expect(render(<BuyerTypeTag buyerType={undefined} />).host.querySelector('.rr-buyer-tag')).toBeNull()
    expect(render(<BuyerTypeTag buyerType={{ kind: 'Other', reason: '' }} />).host.querySelector('.rr-buyer-tag')).toBeNull()
    expect(buyerTypeLabel(null)).toBeNull()
  })
})
