import type { InvoiceRemovedUnits } from '../../shared/api/generated/api-types'

// Owner, 27 Dec 2026: a product returned or cancelled before its order was invoiced stays off the invoice, and the preview asks
// about it first ("bize kesmeden önce sorsun ürün dahil edilsin mi diye"). The server works out the amounts (InvoiceSaleChoice).
export type RemovedUnits = InvoiceRemovedUnits
/** What came back, told when nothing is asked (another reason stops the invoice). */
export type PreviewReturnedLine = { description: string; sku: string | null; quantity: number; returnedQuantity: number }
/** An included product with the units it was asked about: the server takes it only while they are still those. */
export type RemovedUnitChoice = Pick<RemovedUnits, 'orderLineId' | 'kind' | 'orderedQuantity' | 'cancelledQuantity' | 'returnedQuantity'>

export const removedUnitChoice = ({ orderLineId, kind, orderedQuantity, cancelledQuantity, returnedQuantity }: RemovedUnits): RemovedUnitChoice => ({ orderLineId, kind, orderedQuantity, cancelledQuantity, returnedQuantity })

/** What the preview on screen includes; an empty list when everything stays off. */
export const includedChoices = (rows: readonly RemovedUnits[]) => rows.filter(row => row.included).map(removedUnitChoice)
