import { afterEach, expect, it } from 'vitest'
import { cleanup, render } from '../../test/render'
import { InvoiceProductSummary } from './InvoiceWorkspaceParts'
import type { InvoiceWorkspace } from './invoice-workspace-model'

afterEach(cleanup)

const line = (quantity: number, cancelledQuantity = 0) => ({ sku: 'S', barcode: null, description: 'Ürün', quantity, unitPrice: 100, vatRate: 10, imageUrl: null, cancelledQuantity })
const summary = (...lines: Array<ReturnType<typeof line>>) => render(<InvoiceProductSummary item={{ productCount: lines.filter(item => item.quantity > 0).length, lines, currency: 'TRY' } as unknown as InvoiceWorkspace} />).host.textContent

it('counts the pieces and the products of an invoice row; a cancelled line is neither', () => {
  expect(summary(line(3))).toBe('3 adet, 1 çeşit')
  expect(summary(line(1), line(2), line(0, 1))).toBe('3 adet, 2 çeşit')
})
