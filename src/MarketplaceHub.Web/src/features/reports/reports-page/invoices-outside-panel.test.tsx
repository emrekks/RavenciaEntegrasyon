import { afterEach, describe, expect, it } from 'vitest'
import { cleanup, render } from '../../../test/render'
import type { ReportSales } from '../report-format'
import { Invoices } from './SalesTables'

afterEach(cleanup)

const bucket = (key: string, label: string, packages: number) => ({ key, label, packages, amount: packages * 10 })
const show = (invoices: ReportSales['invoices']) => render(<Invoices data={{ invoices } as ReportSales} />).host

// Fatura Takibi: the uninvoiced packages of a store that switched it off have their own count, without a warning; a shop that
// tracks every store sees no trace of it.
describe('the invoice report and Fatura Takibi', () => {
  it('has no such column while every store is tracked', () => {
    const host = show({ buckets: [bucket('INVOICED', 'Faturalı', 2), bucket('NOT_INVOICED', 'Faturasız', 1)], platforms: [{ platformCode: 'TRENDYOL', invoiced: 2, notInvoiced: 1, unknown: 0, returned: 0, outsidePanel: 0 }] })
    expect(host.textContent).not.toContain('Panel Dışında')
    expect(host.querySelectorAll('.reports-kpis .is-warn')).toHaveLength(1)
  })

  it('counts them apart from Faturasız and warns of nothing', () => {
    const host = show({
      buckets: [bucket('INVOICED', 'Faturalı', 2), bucket('NOT_INVOICED', 'Faturasız', 0), bucket('OUTSIDE_PANEL', 'Fatura Panel Dışında', 7)],
      platforms: [
        { platformCode: 'TRENDYOL', invoiced: 2, notInvoiced: 0, unknown: 0, returned: 0, outsidePanel: 4 },
        { platformCode: 'N11', invoiced: 0, notInvoiced: 0, unknown: 0, returned: 0, outsidePanel: 3 }
      ]
    })
    const heads = [...host.querySelectorAll('thead th')].map(cell => cell.textContent)
    const column = heads.findIndex(text => text?.includes('Panel Dışında'))
    expect(column).toBe(3)
    expect(host.querySelector('tfoot tr')!.children[column].textContent).toBe('7')
    expect(host.querySelector('.reports-kpis .is-warn')).toBeNull()
  })
})
