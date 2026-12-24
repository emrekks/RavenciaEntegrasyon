// The Varyant cell of a products list row: its variants grouped by colour (sizes and stock under each), or by size or
// first option when there is no colour, each group's values in size order.
import { normalizeVariantOptionName, optionValueSortRank, preferredColorOption, variantOptionEntries, type Variant } from '../shared'

// ids: the variants the number stands for (one, unless two variants of a colour share a size).
type VariantDisplayValue = { label: string; quantity: number; ids: string[] }
type VariantDisplayGroup = { label: string; values: VariantDisplayValue[]; valueSortLabel: string }
export function productVariantDisplayGroups(variants: Variant[]) {
  const groups = new Map<string, VariantDisplayGroup>()
  const add = (key: string, label: string, value: string, { id, onHand: quantity }: Variant, valueSortLabel = label) => {
    const group = groups.get(key) ?? { label, values: [], valueSortLabel }
    const existing = group.values.find(item => item.label.localeCompare(value, 'tr', { sensitivity: 'accent' }) === 0)
    if (value) {
      if (existing) { existing.quantity += quantity; existing.ids.push(id) }
      else group.values.push({ label: value, quantity, ids: [id] })
    }
    groups.set(key, group)
  }
  for (const variant of variants) {
    const options = variantOptionEntries(variant)
    const color = preferredColorOption(options)
    const size = options.find(option => ['BEDEN', 'SIZE', 'SIZ', 'NUMARA', 'NUMBER'].includes(normalizeVariantOptionName(option.name)))
    if (color) {
      add(`color:${color.value.toLocaleLowerCase('tr-TR')}`, color.value, size?.value ?? (options.filter(option => option !== color).map(option => `${option.name}: ${option.value}`).join(', ') || variant.sku), variant, size?.name ?? 'Beden')
    } else if (size) {
      add('size', size.name, size.value, variant, size.name)
    } else if (options.length) {
      add(`option:${options[0].name.toLocaleLowerCase('tr-TR')}`, options[0].name, options.map(option => `${option.name}: ${option.value}`).join(', '), variant, options[0].name)
    } else {
      add('variant', 'Varyantlar', variant.sku, variant)
    }
  }
  return [...groups.values()].map(group => ({
    ...group,
    values: [...group.values].sort((left, right) => {
      const leftRank = optionValueSortRank(group.valueSortLabel, left.label)
      const rightRank = optionValueSortRank(group.valueSortLabel, right.label)
      return leftRank.bucket - rightRank.bucket
        || leftRank.primary - rightRank.primary
        || leftRank.secondary - rightRank.secondary
        || leftRank.text.localeCompare(rightRank.text, 'tr', { numeric: true, sensitivity: 'base' })
    })
  })).sort((left, right) => left.label.localeCompare(right.label, 'tr', { sensitivity: 'base' }))
}
