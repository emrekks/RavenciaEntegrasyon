// "Does this variant have a picture?": one answer for every check of the panel, the editor's publish cards (use-editor-view.ts),
// the bulk publish window's record checks (publicationReadinessDraftFromProduct) and its "Eksikleri Gider". The answer is what the
// server would send (PublicationVariantMedia.ColourPictures, which every marketplace's composer uses), picked in the server's order:
//   1. the variant's own pictures, when it has any;
//   2. else its colour card's gallery less the pictures assigned only to other colours of the model, when that leaves any;
//   3. else the card's whole gallery, when it has any;
//   4. else the pictures the card's variants hold.
// Each step that finds anything stops there, also when all it found is the size chart (a gallery holding only the chart is not empty,
// so the variant goes with the chart alone). The size chart goes last with every variant but is no picture of the product: a variant
// lacks a picture when what it would be sent with is empty or the size chart alone.
// Live RYP004 (17 Dec 2026): each colour card keeps its two pictures in its gallery and on one size; the two other sizes have none of
// their own and go with the gallery (step 2), yet the bulk window, counting a variant's own pictures only, called them "görsel yok".
// A card holding variants of two colours or more (live MZ048, 19 Dec 2026: eight colours on one card) has no gallery of a colour: a
// variant there without pictures of its own goes with every colour's pictures, so it lacks a picture of its colour until one is
// assigned to it (owner, 19 Dec 2026: "Gönderim yapılmadan ürün görsellerini eşlemesini istesin"). Its row icon shows 0 for the same
// reason (rowsSharingGallery). A card of one colour keeps the steps above: its gallery is that colour's, every size goes with it.
import { variantColorKey, type Product } from './shared'
import { mediaImageKey } from './product-media-editor'

// A picture as the editor holds it ('url|…', 'file|<upload>') or as the server answers it (a plain address); an upload not saved yet is
// a picture of its own.
export const pictureKey = (ref: string) => ref.startsWith('file|') ? ref : mediaImageKey(ref.startsWith('url|') ? ref.slice(4) : ref)
const uniqueByPicture = <T extends string>(refs: readonly T[]) => { const seen = new Set<string>(); return refs.filter(ref => { const key = pictureKey(ref); if (seen.has(key)) return false; seen.add(key); return true }) }

// The pictures a variant is sent with, steps 1 to 4, without the size chart being added (the server adds it last). `assignedColours`:
// by picture, the colours (lower case) the model's variants have it assigned to; `colour`: the variant's colour, lower case.
export function publishedPictures<T extends string>({ own, gallery, cardVariants, colour, assignedColours }: {
  own: readonly T[]
  gallery: readonly T[]
  cardVariants: readonly T[]
  colour: string
  assignedColours: ReadonlyMap<string, ReadonlySet<string>>
}): T[] {
  if (own.length) return uniqueByPicture(own)
  const fromGallery = gallery.filter(ref => { const owners = assignedColours.get(pictureKey(ref)); return !owners?.size || owners.has(colour) })
  if (fromGallery.length) return fromGallery
  if (gallery.length) return [...gallery]
  return uniqueByPicture(cardVariants)
}

// Whether a list a variant is sent with holds a picture of the product: anything but the size chart.
export function holdsPicture(refs: readonly string[], chartKeys: ReadonlySet<string>) {
  return refs.some(ref => ref.trim() !== '' && !chartKeys.has(pictureKey(ref)))
}

// The cards whose gallery several colours share: those holding variants of two colours or more (colours compared trimmed, lower case).
export function cardsSharedByColours(items: ReadonlyArray<{ cardId: string; colour: string }>): Set<string> {
  const coloursByCard = new Map<string, Set<string>>()
  for (const item of items) {
    const colour = item.colour.trim().toLocaleLowerCase('tr-TR')
    if (colour) coloursByCard.set(item.cardId, (coloursByCard.get(item.cardId) ?? new Set()).add(colour))
  }
  return new Set([...coloursByCard].filter(([, colours]) => colours.size > 1).map(([cardId]) => cardId))
}

type SavedModel = Pick<Product, 'id' | 'variants' | 'mediaUrls' | 'familyGalleries' | 'sizeChartUrl'>
const cardOf = (product: SavedModel, variant: SavedModel['variants'][number]) => variant.productId || product.id

// A saved model as GET /products/{id} answers it: every colour card's variants with their own pictures, and each card's gallery (its
// product-level pictures, the size chart among them) and size chart (familyGalleries). An answer without the galleries takes the opened
// card's pictures for its gallery and leaves the other cards' galleries empty.
function savedModel(product: SavedModel) {
  const galleries = product.familyGalleries
  const chartKeys = new Set([product.sizeChartUrl, ...(galleries ?? []).map(card => card.sizeChartUrl)].flatMap(url => url ? [mediaImageKey(url)] : []))
  const galleryOf = new Map<string, readonly string[]>(galleries ? galleries.map(card => [card.productId, card.mediaUrls]) : [[product.id, product.mediaUrls ?? []]])
  const variantsOf = new Map<string, string[]>()
  const assignedColours = new Map<string, Set<string>>()
  for (const variant of product.variants) {
    const own = variant.mediaUrls ?? []
    variantsOf.set(cardOf(product, variant), [...(variantsOf.get(cardOf(product, variant)) ?? []), ...own])
    for (const url of own) assignedColours.set(pictureKey(url), (assignedColours.get(pictureKey(url)) ?? new Set()).add(variantColorKey(variant) ?? ''))
  }
  const sent = (variant: SavedModel['variants'][number]) => publishedPictures({
    own: variant.mediaUrls ?? [], gallery: galleryOf.get(cardOf(product, variant)) ?? [], cardVariants: variantsOf.get(cardOf(product, variant)) ?? [], colour: variantColorKey(variant) ?? '', assignedColours
  })
  const sharedCards = cardsSharedByColours(product.variants.map(variant => ({ cardId: cardOf(product, variant), colour: variantColorKey(variant) ?? '' })))
  // Sent with no picture, or (on a card several colours share) with none assigned to it.
  const lacksPicture = (variant: SavedModel['variants'][number]) => !holdsPicture(sent(variant), chartKeys) || (!variant.mediaUrls?.length && sharedCards.has(cardOf(product, variant)))
  return { chartKeys, galleryOf, variantsOf, lacksPicture }
}

// The variants of the colour card `cardId` (of every card when left out) that would be sent with no picture of their colour.
export function savedVariantsWithoutPicture(product: SavedModel, cardId?: string) {
  const { lacksPicture } = savedModel(product)
  return product.variants.filter(variant => (!cardId || cardOf(product, variant) === cardId) && lacksPicture(variant))
}

// Whether the model holds a picture but the size chart on any colour card, in a gallery or on a variant: without one there is nothing
// to assign from.
export function savedModelHasPicture(product: SavedModel) {
  const { chartKeys, galleryOf, variantsOf } = savedModel(product)
  return [...galleryOf.values(), ...variantsOf.values()].some(pictures => holdsPicture(pictures, chartKeys))
}

// The editor's rows as they stand (not saved yet), by what each would be sent with (the editor's variantOutgoingRefs, built on
// publishedPictures): those sent with no picture, and the unassigned rows of a gallery several colours share (`sharedRows`, the
// editor's rowsSharingGallery: the saved cards by cardsSharedByColours, a row not saved yet by its pictures).
export function draftVariantsWithoutPicture<R extends { key: string }>(rows: readonly R[], outgoing: ReadonlyMap<string, { refs: readonly string[]; assigned?: boolean }>, chartKey: string | null, sharedRows?: { has: (key: string) => boolean }): R[] {
  const chartKeys = new Set(chartKey ? [chartKey] : [])
  return rows.filter(row => {
    const sent = outgoing.get(row.key)
    return !holdsPicture(sent?.refs ?? [], chartKeys) || (!sent?.assigned && Boolean(sharedRows?.has(row.key)))
  })
}
