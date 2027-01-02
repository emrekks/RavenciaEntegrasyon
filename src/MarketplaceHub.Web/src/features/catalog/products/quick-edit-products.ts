// The products a quick edit window works on, read one by one from the server while it is open. The products list
// holds only its current page, and a product kept from another page (or dropped from the page by a filter after the
// save) would stay at the version it had when it was selected: every later save of it would be refused (409/412).
// A product that cannot be read keeps the copy the page had, so the window does not lose a row.
export async function loadProductsByIds<P extends { id: string }>(ids: readonly string[], read: (id: string) => Promise<P>, fallback: (id: string) => P | undefined, concurrency = 6): Promise<P[]> {
  const results: Array<P | undefined> = new Array(ids.length)
  let next = 0
  async function worker() {
    while (next < ids.length) {
      const index = next++
      const id = ids[index]
      results[index] = await read(id).catch(() => fallback(id))
    }
  }
  await Promise.all(Array.from({ length: Math.min(concurrency, ids.length) }, worker))
  return results.filter((product): product is P => Boolean(product))
}

type FamilyVariant = { productId?: string | null; defaultListPrice?: number | null; defaultSalePrice?: number | null }
type FamilyRead = {
  id: string; version: number; defaultListPrice?: number | null; defaultSalePrice?: number | null
  familyProductIds?: readonly string[] | null; familyVersions?: Readonly<Record<string, number>> | null; variants: readonly FamilyVariant[]
}

// Another colour card of the model, out of the read of one of its cards; null when that read cannot stand for the card's own.
// A variant without a panel price shows its card's (panelPrices), and the read carries only the opened card's: such a card is
// read by its own id, never priced by another card.
function cardFromFamilyRead<P extends FamilyRead>(read: P, id: string): P | null {
  if (!read.familyProductIds?.includes(id) || read.variants.some(variant => !variant.productId)) return null
  const own = read.variants.filter(variant => variant.productId === id)
  if (!own.length || own.some(variant => variant.defaultListPrice == null || variant.defaultSalePrice == null)) return null
  return { ...read, id, version: read.familyVersions?.[id] ?? read.version, defaultListPrice: null, defaultSalePrice: null }
}

// The same products with one read a model: GET /products/{id} answers every colour card of the model with its variants, so a
// model of 17 colours is one read, not 17 answers holding the same rows. `familyOf` only picks which card is read first; what a
// read covers is decided by its own answer, and a card it does not cover (or whose model could not be read) is read by its own id.
export async function loadQuickEditProducts<P extends FamilyRead>(ids: readonly string[], read: (id: string) => Promise<P>, fallback: (id: string) => P | undefined, familyOf: (id: string) => string, concurrency = 6): Promise<P[]> {
  const firstOf = new Map<string, string>()
  for (const id of ids) if (!firstOf.has(familyOf(id))) firstOf.set(familyOf(id), id)
  const known = new Map((await loadProductsByIds([...firstOf.values()], read, fallback, concurrency)).map(product => [product.id, product]))
  const rest: string[] = []
  for (const id of ids) {
    const first = firstOf.get(familyOf(id))!
    if (id === first) continue
    const model = known.get(first)
    const card = model ? cardFromFamilyRead(model, id) : null
    if (card) known.set(id, card)
    else rest.push(id)
  }
  for (const product of await loadProductsByIds(rest, read, fallback, concurrency)) known.set(product.id, product)
  return ids.flatMap(id => known.get(id) ?? [])
}

// The quick edit rows: each variant once, beside its own colour card. A product read by id (GET /products/{id}) lists
// every card of its model family (variant.productId names the card a row belongs to), so ten cards of one family read
// one by one would put each variant on screen ten times, nine of them beside another card. A card keeps only its own
// variants; a variant of a card not in the window is left out, and a variant id seen twice keeps its first row, so a
// save never goes out twice for one variant or takes another card's price as its fallback.
export function quickEditVariantItems<P extends { id: string; variants: ReadonlyArray<{ id: string; productId?: string | null }> }>(products: readonly P[]): Array<{ product: P; variant: P['variants'][number] }> {
  const seen = new Set<string>()
  const items: Array<{ product: P; variant: P['variants'][number] }> = []
  for (const product of products) {
    for (const variant of product.variants) {
      if ((variant.productId ?? product.id) !== product.id || seen.has(variant.id)) continue
      seen.add(variant.id)
      items.push({ product, variant })
    }
  }
  return items
}

// A stock cell after its own save: it keeps showing the saved value until the product read again carries a new
// stock. Until then the variant still holds the stock from before the save, and showing (and saving against) that
// one would undo the change on screen and make the next save fail as stale.
export type SavedStock = { value: number; previousOnHand: number }
export function quickStockCellValue(onHand: number, saved: SavedStock | null): { value: number; saved: SavedStock | null } {
  if (saved && onHand === saved.previousOnHand) return { value: saved.value, saved }
  return { value: onHand, saved: null }
}
