import { describe, expect, it } from 'vitest'
import { testProduct, testVariant } from '../../../test/product'
import { savedVariantRows, withAddedVariantRows } from './editor-helpers'

const row = (id: string, size: string) => testVariant({ id, sku: id, optionSignature: `Renk: Bej | Beden: ${size}` })
const [l, xl, xxl] = [row('l', 'L'), row('xl', 'XL'), row('2xl', '2XL')]
const opened = (savedVariantOrder: string[] | null, variants = [xxl, l, xl]) => savedVariantRows(testProduct({ variants, savedVariantOrder })).map(item => item.id)

describe('savedVariantRows', () => {
  it('is alphabetical without a saved order', () => expect(opened(null)).toEqual(['l', 'xl', '2xl']))
  it('is the saved order where there is one', () => expect(opened(['2xl', 'l', 'xl'])).toEqual(['2xl', 'l', 'xl']))
  it('puts a variant added since at the end of a dragged order', () => expect(opened(['2xl', 'xl'])).toEqual(['2xl', 'xl', 'l']))
  it('sorts a variant added since into an order that was alphabetical', () => expect(opened(['l', '2xl'])).toEqual(['l', 'xl', '2xl']))
  it('leaves out an id the model no longer has', () => expect(opened(['2xl', 'gone', 'l', 'xl'])).toEqual(['2xl', 'l', 'xl']))
})

describe('withAddedVariantRows', () => {
  const keys = (rows: Array<{ id: string }>) => rows.map(item => item.id)
  it('sorts the new rows in while the table stands alphabetically', () => expect(keys(withAddedVariantRows([l, xxl, xl], 2))).toEqual(['l', 'xl', '2xl']))
  it('keeps a dragged table as it is, the new rows below it', () => expect(keys(withAddedVariantRows([xxl, l, xl], 2))).toEqual(['2xl', 'l', 'xl']))
})
