import { describe, expect, it } from 'vitest'
import { mappingFixOf } from './mapping-fix'

const value = { externalAttributeId: '47', localValueId: 'v', attributeName: 'Renk', valueLabel: 'Bordo' }

describe('where a mapping gap is fixed, the same in every publish window', () => {
  it('opens the category fields on the field where the store has them', () => {
    expect(mappingFixOf({ externalAttributeId: '47' }, { platformCode: 'n11', categoryId: 'c' })).toEqual({ kind: 'fields', externalAttributeId: '47' })
    expect(mappingFixOf({ externalAttributeId: '47', fix: value }, { platformCode: 'TRENDYOL', categoryId: 'c', categoryScope: '10' }).kind).toBe('fields')
  })
  it('opens the missing values, and only without either the page', () => {
    expect(mappingFixOf({ fix: value }, { platformCode: 'SHOPIFY', categoryId: 'c', categoryScope: '10' }).kind).toBe('values')
    expect(mappingFixOf({}, { platformCode: 'PTTAVM', categoryId: 'c' })).toEqual({ kind: 'page', href: '/mappings/categories' })
  })
})
