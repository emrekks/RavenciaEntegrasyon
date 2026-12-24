import { expect, it } from 'vitest'
import { testVariant } from '../../../test/product'
import { isVariantOptionName, optionValueSortRank } from '../shared'
import { productVariantDisplayGroups } from './variant-display-groups'

// L44-9: "Size" upper-cased in Turkish is "SİZE", which no list held.
it.each(['Beden', 'Size', 'size'])('groups by colour and sorts the sizes of an option named %s', name => {
  const variants = ['XL', 'S', 'M'].map(size => testVariant({ id: size, sku: size, onHand: 1, optionSignature: `Renk: Siyah | ${name}: ${size}`, options: { Renk: 'Siyah', [name]: size } }))
  expect(productVariantDisplayGroups(variants).map(group => [group.label, group.values.map(value => value.label)])).toEqual([['Siyah', ['S', 'M', 'XL']]])
  expect(optionValueSortRank(name, 'M').bucket).toBe(2)
  expect(isVariantOptionName(name)).toBe(true)
})
