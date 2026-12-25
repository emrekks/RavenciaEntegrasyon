import { describe, expect, it } from 'vitest'
import { isCancelTab, tabFilters, tabKind } from './order-date-filters'

const both = { dateFrom: '2026-11-01', dateTo: '2026-11-02', cancelFrom: '2026-10-30', cancelTo: '2026-10-31', cancelPart: 'ALL' }

describe('order date filters by tab', () => {
  it('offers İptal Tarihi only in İptal and Kısmi İptal', () => {
    expect(['CANCELLED', 'PARTIALLY_CANCELLED'].every(isCancelTab)).toBe(true)
    expect(['ALL', 'NEW', 'PROCESSING', 'SHIPPED', 'DELIVERED', 'RESENT'].some(isCancelTab)).toBe(false)
  })

  it('keeps only the date filter the tab offers, so no hidden date narrows the list', () => {
    expect(tabFilters('CANCELLED', both)).toEqual({ dateFrom: '', dateTo: '', cancelFrom: '2026-10-30', cancelTo: '2026-10-31', cancelPart: 'ALL' })
    expect(tabFilters('PARTIALLY_CANCELLED', both)).toEqual({ dateFrom: '', dateTo: '', cancelFrom: '2026-10-30', cancelTo: '2026-10-31', cancelPart: 'ALL' })
    expect(tabFilters('NEW', both)).toEqual({ dateFrom: '2026-11-01', dateTo: '2026-11-02', cancelFrom: '', cancelTo: '', cancelPart: 'ALL' })
    expect(tabFilters('ALL', both)).toEqual({ dateFrom: '2026-11-01', dateTo: '2026-11-02', cancelFrom: '', cancelTo: '', cancelPart: 'ALL' })
  })

  it('leaves a tab change between two cancel tabs, or two other tabs, as it was', () => {
    const cancelOnly = { dateFrom: '', dateTo: '', cancelFrom: '2026-10-30', cancelTo: '2026-10-30', cancelPart: 'ALL' }
    expect(tabFilters('PARTIALLY_CANCELLED', cancelOnly)).toEqual(cancelOnly)
    const orderOnly = { dateFrom: '2026-11-01', dateTo: '', cancelFrom: '', cancelTo: '', cancelPart: 'ALL' }
    expect(tabFilters('SHIPPED', orderOnly)).toEqual(orderOnly)
  })

  // No order of the İptal tab is partly cancelled: the Kısmi İptali Olanlar choice would always leave it empty.
  it('drops the Kısmi İptali Olanlar choice in İptal and keeps it in the other tabs', () => {
    const partial = { ...both, cancelPart: 'PARTIAL' }
    expect(tabFilters('CANCELLED', partial).cancelPart).toBe('ALL')
    for (const tab of ['ALL', 'SHIPPED', 'PARTIALLY_CANCELLED']) expect(tabFilters(tab, partial).cancelPart).toBe('PARTIAL')
  })

  // Sipariş Türü: the unshipped resends mean something in Yeniden Gönderimler only.
  it('keeps the unshipped-resends kind only in the Yeniden Gönderimler tab and the micro-export kind everywhere', () => {
    expect(tabKind('RESENT', 'RESENT_UNSHIPPED')).toBe('RESENT_UNSHIPPED')
    expect(tabKind('NEW', 'RESENT_UNSHIPPED')).toBe('ALL')
    expect(tabKind('ALL', 'MICRO')).toBe('MICRO')
    expect(tabKind('CANCELLED', 'MICRO')).toBe('MICRO')
    expect(tabKind('NEW', 'nonsense')).toBe('ALL')
  })
})
