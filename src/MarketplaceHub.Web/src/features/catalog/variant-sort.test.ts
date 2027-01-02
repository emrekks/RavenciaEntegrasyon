import { expect, it } from 'vitest'
import { compareLabelsAlphabetically, compareOptionValues, isColorOptionName, normalizeVariantOptionName, sortByVariant } from './shared'
import { parseVariantOptionSignature } from './variant-option-matching'

type Row = { optionSignature: string | null; sku: string }
// The order as it was worked out before, every label read again at each comparison: sortByVariant must give the very same.
const read = (label: string, names: (name: string) => boolean) => parseVariantOptionSignature(label).find(option => names(option.name))?.value
const isSize = (name: string) => ['BEDEN', 'SIZE', 'SIZ', 'NUMARA', 'NUMBER'].includes(normalizeVariantOptionName(name))
function before(rows: readonly Row[]) {
  return [...rows].sort((a, b) => {
    const [left, right] = [a, b].map(row => (row.optionSignature || row.sku).trim())
    const colours = [read(left, isColorOptionName), read(right, isColorOptionName)]; const sizes = [read(left, isSize), read(right, isSize)]
    return (colours[0] && colours[1] ? compareLabelsAlphabetically(colours[0], colours[1]) : 0) || (sizes[0] && sizes[1] ? compareOptionValues('Beden', sizes[0], sizes[1]) : 0)
      || compareLabelsAlphabetically(left, right) || compareLabelsAlphabetically(a.sku, b.sku)
  })
}

it('sorts variants by colour, size, label and stock code, as the comparison did that read every label again', () => {
  const colours = ['Çilek', 'Cam Göbeği', 'İndigo', 'Ilık Gri', 'siyah', 'Siyah', 'Şampanya', 'Beyaz 2', 'Beyaz 10']
  const sizes = ['2XL', 'S', 'XL', 'M', '38', '36', '9-12 Ay', '0-3 Ay', 'Standart', '10']
  const rows: Row[] = colours.flatMap((colour, c) => sizes.map((size, s) => ({ optionSignature: `${c % 2 ? 'Renk' : 'Color'}: ${colour} | ${s % 2 ? 'Beden' : 'Size'}: ${size}${s % 3 ? '' : ' | Boy: Uzun'}`, sku: `SKU-${c}-${s}` })))
  rows.push({ optionSignature: null, sku: 'TEK-2' }, { optionSignature: '', sku: 'TEK-10' }, { optionSignature: 'Renk: Siyah', sku: 'R-1' }, { optionSignature: 'Beden: M', sku: 'B-1' }, { optionSignature: rows[0].optionSignature, sku: 'A-1' })
  const mixed = rows.map((row, index) => ({ row, at: (index * 37) % rows.length })).sort((a, b) => a.at - b.at).map(item => item.row)
  expect(sortByVariant(mixed, row => row)).toEqual(before(mixed))
  expect(sortByVariant(mixed.filter(row => row.optionSignature?.includes('|')), row => row).slice(0, 3).map(row => row.optionSignature)).toEqual(expect.arrayContaining([expect.stringContaining('Beyaz 2')]))
})
