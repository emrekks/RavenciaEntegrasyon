// "Does this variant have a picture?": one answer for every check of the panel, the editor's publish cards (use-editor-view.ts),
// the bulk publish window's record checks (publicationReadinessDraftFromProduct) and its "Eksikleri Gider". It is the server's own
// rule (PublicationVariantMedia.For, which every marketplace's composer sends): a variant goes with its own pictures; without them
// with its colour card's gallery (less the pictures assigned only to other colours, or all of it when that leaves none); failing
// that with the pictures its card's other variants hold. The size chart goes last with every variant but is no picture of the
// product. So a variant lacks a picture only when it has none of its own and its colour card holds none but the size chart.
// Live RYP004 (17 Dec 2026): each colour card keeps its two pictures in its gallery and on one size; the two other sizes have none
// of their own and go with the gallery, yet the bulk window, counting a variant's own pictures only, called them "görsel yok".
import type { Product } from './shared'
import { mediaImageKey } from './product-media-editor'

// A picture as the editor holds it ('url|…', 'file|<upload>') or as the server answers it (a plain address). An upload not saved yet
// is a picture; the size chart is not.
const pictureKey = (ref: string) => ref.startsWith('file|') ? ref : mediaImageKey(ref.startsWith('url|') ? ref.slice(4) : ref)
const isPicture = (ref: string, chartKeys: ReadonlySet<string>) => Boolean(ref.trim()) && !chartKeys.has(pictureKey(ref))

// `own`: the variant's own pictures; `card`: every picture its colour card holds (its gallery and its variants' pictures).
export function variantHasPicture(own: readonly string[], card: readonly string[], chartKeys: ReadonlySet<string>): boolean {
  return own.some(ref => isPicture(ref, chartKeys)) || card.some(ref => isPicture(ref, chartKeys))
}

type SavedModel = Pick<Product, 'id' | 'variants' | 'mediaUrls' | 'familyGalleries' | 'sizeChartUrl'>
const cardOf = (product: SavedModel, variant: SavedModel['variants'][number]) => variant.productId || product.id

// A saved model as GET /products/{id} answers it: every colour card's variants, and each card's gallery, variant pictures and size
// chart (familyGalleries). An answer without the galleries is read from the opened card's own pictures and the variants' own.
function savedPictures(product: SavedModel) {
  const galleries = product.familyGalleries ?? []
  const chartKeys = new Set([product.sizeChartUrl, ...galleries.map(card => card.sizeChartUrl)].flatMap(url => url ? [mediaImageKey(url)] : []))
  const byCard = new Map<string, string[]>()
  const add = (id: string, urls: readonly string[] | null | undefined) => byCard.set(id, [...(byCard.get(id) ?? []), ...(urls ?? [])])
  for (const card of galleries) add(card.productId, [...card.mediaUrls, ...card.variantMediaUrls])
  add(product.id, product.mediaUrls)
  for (const variant of product.variants) add(cardOf(product, variant), variant.mediaUrls)
  return { chartKeys, byCard }
}

// The variants of the colour card `cardId` (of every card when left out) that have no picture.
export function savedVariantsWithoutPicture(product: SavedModel, cardId?: string) {
  const { chartKeys, byCard } = savedPictures(product)
  return product.variants.filter(variant => (!cardId || cardOf(product, variant) === cardId) && !variantHasPicture(variant.mediaUrls ?? [], byCard.get(cardOf(product, variant)) ?? [], chartKeys))
}

// Whether the model holds a picture but the size chart on any colour card: without one there is nothing to assign from.
export function savedModelHasPicture(product: SavedModel) {
  const { chartKeys, byCard } = savedPictures(product)
  return [...byCard.values()].some(pictures => variantHasPicture([], pictures, chartKeys))
}

// The editor's rows as they stand (not saved yet): a row's assignment, and its card's pictures after the save, the strip's pictures
// that belong to the card (`owners`: by picture, the cards it is saved to; null when the model is one card, which holds them all)
// and every row of the card's assignment.
export function draftVariantsWithoutPicture<R extends { key: string; mediaRefs: readonly string[] }>({ rows, cardOf: rowCard, strip, owners, chartKey }: {
  rows: readonly R[]
  cardOf: (row: R) => string
  strip: readonly string[]
  owners: ReadonlyMap<string, ReadonlySet<string>> | null
  chartKey: string | null
}): R[] {
  const chartKeys = new Set(chartKey ? [chartKey] : [])
  const cardPictures = new Map<string, string[]>()
  const picturesOf = (cardId: string) => {
    let held = cardPictures.get(cardId)
    if (!held) {
      held = [...strip.filter(ref => !owners || (owners.get(pictureKey(ref))?.has(cardId) ?? false)), ...rows.filter(row => rowCard(row) === cardId).flatMap(row => row.mediaRefs)]
      cardPictures.set(cardId, held)
    }
    return held
  }
  return rows.filter(row => !variantHasPicture(row.mediaRefs, picturesOf(rowCard(row)), chartKeys))
}
