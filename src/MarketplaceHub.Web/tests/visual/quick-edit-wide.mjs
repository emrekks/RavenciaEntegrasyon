// A model for the Toplu Düzenleme matrix that does not fit one size per column: eight sizes, one colour with two variants of
// some sizes (another option tells them apart) and one colour that lacks a size. Every colour must stay one line, each cell under its
// own size heading, the matrix scrolling sideways inside its frame. Used by the style snapshot (prod-quick-wide-*) and by the layout check.
import { catalog } from './fixtures/catalog.mjs'

const productPage = catalog.find(([matcher]) => matcher === 'GET /products')[1]
const extraSizes = ['2XL', '3XL', '4XL', '5XL']
const duplicated = ['S', 'M', '3XL']

export function wideVariants(variants) {
  const clone = (source, id, size, tag) => ({ ...structuredClone(source), id, sku: `${source.sku}-${tag}`, barcode: `${source.barcode}${tag.length}`, options: { ...source.options, Beden: size }, optionSignature: `Renk:${source.options.Renk}_Beden:${size}${tag === 'X' ? '_2' : ''}` })
  const out = [...variants]
  let next = 50
  for (const color of [...new Set(variants.map(item => item.options.Renk))]) {
    const own = variants.filter(item => item.options.Renk === color)
    for (const size of extraSizes) out.push(clone(own[0], `p1-v${next++}`, size, size))
    // The first colour holds a second variant of some sizes, told apart by a second option (here its signature).
    if (color === 'Siyah') for (const size of duplicated) {
      const base = out.find(item => item.options.Renk === color && item.options.Beden === size)
      out.push({ ...clone(base, `p1-v${next++}`, size, 'X'), options: { ...base.options, Boy: 'Uzun' } })
    }
  }
  // Siyah has no XL (Bej, a sibling model of the same group, keeps its four sizes: a hole under the wide heads).
  return out.filter(item => !(item.options.Renk === 'Siyah' && item.options.Beden === 'XL'))
}

const productById = catalog.find(([matcher]) => matcher === '^/products/([^/]+)$')[1]
const widen = item => item.id === 'p1' ? { ...item, variants: wideVariants(item.variants) } : item
export const wideMatrixApi = [
  ['GET /products', context => { const page = productPage(context); return { ...page, items: page.items.map(widen) } }],
  ['^/products/([^/]+)$', context => widen(productById(context))],
]
