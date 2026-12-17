// A model's pictures are one gallery in the editor, whichever colour row opened it (owner, 11.11.2026, MZ051BYC). Each
// colour is its own product card on the server and on the marketplaces (Trendyol: one content per colour under the
// model's productMainId, every size of a colour with that colour's pictures), so Kaydet writes the gallery colour by
// colour:
//   - a picture assigned to variants (Varyant Görselleri, Seçeneklere Görsel Ata) belongs to those variants' colours;
//   - the size chart belongs to every colour (a card with a chart of its own keeps it unless the chart was changed);
//   - a new picture (an upload or a link added now) with no assignment belongs to every colour;
//   - any other picture stays with the colours that hold it now: nothing saved is spread or moved without an assignment.
// A card's gallery keeps its pictures that still belong to it and takes the ones that newly do, in the strip's order. A
// card is written only when its set of pictures changes, so an untouched model is not rewritten. Nothing here depends
// on the card the editor was opened from: the same screen gives the same writes from every colour row.

import { mediaImageKey, uniqueMediaUrls } from '../product-media-editor'
import { publishedPictures } from '../variant-pictures'

export type FamilyCardPictures = { productId: string; mediaUrls: readonly string[]; variantMediaUrls: readonly string[]; sizeChartUrl: string | null }
// A variant row's assignment with its card: refs ('url|…', 'file|<pending id>') before the uploads, urls after.
export type ColourRowPictures = { productId: string; refs: readonly string[] }
export type FamilyChart = { url: string | null; initialUrl: string | null }

const refKey = (ref: string) => ref.startsWith('file|') ? ref : mediaImageKey(ref.startsWith('url|') ? ref.slice(4) : ref)

function chartCards(cards: readonly FamilyCardPictures[], chart: FamilyChart): Set<string> {
  if (!chart.url) return new Set()
  const key = mediaImageKey(chart.url)
  const changed = !chart.initialUrl || mediaImageKey(chart.initialUrl) !== key
  return new Set(cards.filter(card => changed || !card.sizeChartUrl || mediaImageKey(card.sizeChartUrl) === key).map(card => card.productId))
}

// The colours (cards) a picture belongs to; `isNew` says it was added in this session (no card held it).
function cardsOf(key: string, cards: readonly FamilyCardPictures[], rows: readonly ColourRowPictures[], chart: FamilyChart, chartSet: ReadonlySet<string>, isNew: (key: string) => boolean): Set<string> {
  if (chart.url && key === mediaImageKey(chart.url)) return new Set(chartSet)
  const assigned = new Set(rows.filter(row => row.refs.some(ref => refKey(ref) === key)).map(row => row.productId))
  if (assigned.size) return assigned
  if (isNew(key)) return new Set(cards.map(card => card.productId))
  return new Set(cards.filter(card => [...card.mediaUrls, ...card.variantMediaUrls].some(url => mediaImageKey(url) === key)).map(card => card.productId))
}

// Before the uploads: the card each new file is uploaded to (the first of its colours in the family's order), so the
// stored copy lands on a card that keeps it.
export function familyUploadTargets(fileIds: readonly string[], cards: readonly FamilyCardPictures[], rows: readonly ColourRowPictures[], fallbackProductId: string): Map<string, string> {
  const targets = new Map<string, string>()
  for (const fileId of fileIds) {
    const owners = cardsOf(`file|${fileId}`, cards, rows, { url: null, initialUrl: null }, new Set(), () => true)
    targets.set(fileId, cards.find(card => owners.has(card.productId))?.productId ?? fallbackProductId)
  }
  return targets
}

export type FamilyGalleryPlan = {
  // Each card whose set of gallery pictures changes, with its whole gallery in the strip's order.
  galleryWrites: Array<{ productId: string; urls: string[]; added: number; removed: number }>
  // The size chart mark each card gets (null clears it).
  chartMarks: Array<{ productId: string; url: string | null }>
}

// After the uploads: strip and rows hold urls (a new file by its stored copy); `uploaded` names the urls each card got
// from them, `newUrls` every picture added in this session; `removedKeys` the pictures the owner took away.
export function familyGalleryPlan(input: {
  strip: readonly string[]
  cards: readonly FamilyCardPictures[]
  rows: readonly ColourRowPictures[]
  uploaded: ReadonlyMap<string, readonly string[]>
  newUrls: readonly string[]
  removedKeys: ReadonlySet<string>
  chart: FamilyChart
}): FamilyGalleryPlan {
  const { strip, cards, rows, uploaded, removedKeys, chart } = input
  const newKeys = new Set(input.newUrls.map(mediaImageKey))
  const chartSet = chartCards(cards, chart)
  const stripRank = new Map<string, number>()
  strip.forEach(url => { const key = mediaImageKey(url); if (!stripRank.has(key)) stripRank.set(key, stripRank.size) })
  const ownersByKey = new Map<string, Set<string>>()
  const owners = (url: string) => {
    const key = mediaImageKey(url)
    let found = ownersByKey.get(key)
    if (!found) ownersByKey.set(key, found = cardsOf(key, cards, rows, chart, chartSet, candidate => newKeys.has(candidate)))
    return found
  }
  const inOrder = (urls: string[]) => urls
    .map((url, index) => ({ url, index, rank: stripRank.get(mediaImageKey(url)) ?? Number.MAX_SAFE_INTEGER }))
    .sort((left, right) => left.rank - right.rank || left.index - right.index)
    .map(item => item.url)
  const sameSet = (left: readonly string[], right: readonly string[]) => {
    const leftKeys = new Set(left.map(mediaImageKey))
    const rightKeys = new Set(right.map(mediaImageKey))
    return leftKeys.size === rightKeys.size && [...leftKeys].every(key => rightKeys.has(key))
  }

  const galleryWrites: FamilyGalleryPlan['galleryWrites'] = []
  for (const card of cards) {
    const current = uniqueMediaUrls([...card.mediaUrls, ...(uploaded.get(card.productId) ?? [])])
    const held = new Set([...current, ...card.variantMediaUrls].map(mediaImageKey))
    // A card without a gallery is published with its variants' pictures: those are its base when a picture joins it.
    const base = current.length ? current : uniqueMediaUrls(rows.filter(row => row.productId === card.productId).flatMap(row => [...row.refs]))
    const kept = base.filter(url => !removedKeys.has(mediaImageKey(url)) && owners(url).has(card.productId))
    const added = strip.filter(url => !removedKeys.has(mediaImageKey(url)) && !held.has(mediaImageKey(url)) && owners(url).has(card.productId))
    const desired = inOrder(uniqueMediaUrls([...kept, ...added]))
    const changed = current.length ? !sameSet(desired, current) : added.length > 0
    if (!changed) continue
    const desiredKeys = new Set(desired.map(mediaImageKey))
    galleryWrites.push({ productId: card.productId, urls: desired, added: added.length, removed: uniqueMediaUrls([...card.mediaUrls]).filter(url => !desiredKeys.has(mediaImageKey(url))).length })
  }
  // A card that only gains pictures goes first: none of its writes takes a stored picture away from the others.
  galleryWrites.sort((left, right) => Number(left.removed > 0) - Number(right.removed > 0))

  const chartMarks: FamilyGalleryPlan['chartMarks'] = []
  if (chart.url) {
    const key = mediaImageKey(chart.url)
    for (const card of cards) if (chartSet.has(card.productId) && (!card.sizeChartUrl || mediaImageKey(card.sizeChartUrl) !== key)) chartMarks.push({ productId: card.productId, url: chart.url })
  } else if (chart.initialUrl) {
    const key = mediaImageKey(chart.initialUrl)
    for (const card of cards) if (card.sizeChartUrl && mediaImageKey(card.sizeChartUrl) === key) chartMarks.push({ productId: card.productId, url: null })
  }
  return { galleryWrites, chartMarks }
}

// The pictures a variant row goes to the marketplaces with, the same rule as the server (PublicationVariantMedia, through
// publishedPictures in variant-pictures.ts): an assigned row (Seçeneklere Görsel Ata or its own picture icon) with exactly its
// assignment; an unassigned row with its card's gallery after the save minus the pictures assigned only to other colours, else the
// whole gallery, else the pictures its card's rows are assigned (`cardRowRefs`); in the strip's order, the size chart last. The row
// icon shows this list's count (owner, 11.11.2026: "onlar yazsın varyantta görsel olarak"), and the publish check reads it.
export function variantOutgoingRefs(input: {
  rowRefs: readonly string[]
  rowCardId: string
  rowColour: string
  strip: readonly string[]
  owners: ReadonlyMap<string, ReadonlySet<string>> | null
  assignedColours: ReadonlyMap<string, ReadonlySet<string>>
  chartRef: string | null
  cardRowRefs?: readonly string[]
}): { refs: string[]; assigned: boolean } {
  const chartKey = input.chartRef ? refKey(input.chartRef) : null
  const rank = new Map(input.strip.map((ref, index) => [refKey(ref), index]))
  const withChartLast = (refs: string[]) => {
    const others = refs.filter(ref => refKey(ref) !== chartKey)
    return chartKey && input.chartRef ? [...others, refs.find(ref => refKey(ref) === chartKey) ?? input.chartRef] : others
  }
  if (input.rowRefs.length) {
    const seen = new Set<string>()
    const own = input.rowRefs.filter(ref => { const key = refKey(ref); if (seen.has(key)) return false; seen.add(key); return true })
    const ordered = own.map((ref, index) => ({ ref, rank: rank.get(refKey(ref)) ?? Number.MAX_SAFE_INTEGER, index })).sort((left, right) => left.rank - right.rank || left.index - right.index).map(item => item.ref)
    return { refs: withChartLast(ordered), assigned: true }
  }
  const gallery = input.strip.filter(ref => !input.owners || (input.owners.get(refKey(ref))?.has(input.rowCardId) ?? false))
  const sent = publishedPictures({ own: [], gallery, cardVariants: input.cardRowRefs ?? [], colour: input.rowColour.toLocaleLowerCase('tr-TR'), assignedColours: input.assignedColours })
  return { refs: sent.length || chartKey ? withChartLast(sent) : [], assigned: false }
}

// The card a NEW row of an edited product is saved to: the server's ProductFamilyVariantPlacement.Place (the family's cards,
// the saved rows with their colours, the rows deleted in the same save). A row with no colour, or a family with no colour on
// any saved row, goes to the opened card; else to the card holding its colour (rows being deleted count only when no
// remaining row holds the colour; several cards: one of that colour alone, then the opened card, then the card with most
// rows of it); a colour no card holds goes to the opened card in a one-card family, else to its own new card ("new:<colour>").
// Live MZ066 (16.12.2026): 16 variants deleted and created again were saved into the same one-card product. The icon judges
// the row by this card; what is sent and the gallery save (which read the saved rows' real cards) do not use it.
const colourKey = (colour: string) => colour.trim().toLocaleLowerCase('tr-TR').normalize('NFD').replace(/[\u0300-\u036f]/g, '').replace(/ı/g, 'i')

export function plannedCardIdOfNewRow(input: { openedProductId: string; familyProductIds: readonly string[]; savedRows: ReadonlyArray<{ productId: string; colour: string; deleting: boolean }>; colour: string }): string {
  const key = colourKey(input.colour)
  const rows = input.savedRows.map(row => ({ productId: row.productId, key: colourKey(row.colour), deleting: row.deleting }))
  if (!key || !rows.some(row => row.key)) return input.openedProductId
  const cardFor = (list: typeof rows) => {
    const byCard = new Map<string, string[]>()
    for (const row of list) byCard.set(row.productId, [...(byCard.get(row.productId) ?? []), row.key])
    const cards = [...byCard.entries()].map(([productId, keys]) => ({ productId, matching: keys.filter(item => item === key).length, pure: keys.every(item => item === key) })).filter(card => card.matching > 0)
    if (!cards.length) return null
    if (cards.length === 1) return cards[0].productId
    const pool = cards.some(card => card.pure) ? cards.filter(card => card.pure) : cards
    if (pool.some(card => card.productId === input.openedProductId)) return input.openedProductId
    return [...pool].sort((left, right) => right.matching - left.matching || left.productId.localeCompare(right.productId))[0].productId
  }
  const target = cardFor(rows.filter(row => !row.deleting)) ?? cardFor(rows)
  if (target) return target
  return input.familyProductIds.every(productId => productId === input.openedProductId) ? input.openedProductId : `new:${key}`
}

// The rows whose card gallery is shared by several colours (owner, 16.12.2026: a copy made new showed "21" on every row
// with nothing assigned): one card holding two or more colours, or, before the first save (no stored cards: persisted is
// false, every row is a "new:<colour>" card), a product with two or more colours. An unassigned such row shows 0 on its
// picture icon, as its pictures are not its colour's alone; a card of one colour (or a product with no colour option)
// shows the card's count. Only the icon's number: what is sent stays variantOutgoingRefs.
//
// A NEW row of an edited product (card id "new:...", a row added or created again in this session, owner 16.12.2026,
// MZ066: "yeni eklenen ürünlerin en sağında 12 yazıyor atama yapmadan, kaydedince 0 oluyor") is judged by its pictures
// instead, when `outgoing` (the pictures, chart aside, each row goes with, by row key) is given: it shares its gallery
// when no picture it goes with is its colour's alone, i.e. every one also goes to a row of another colour, or it has none.
// Without `outgoing` the card rule above applies to every row.
export function rowsSharingGallery(rows: ReadonlyArray<{ key: string; cardId: string; colour: string }>, persisted: boolean, outgoing?: ReadonlyMap<string, readonly string[]>): Set<string> {
  const norm = (colour: string) => colour.trim().toLocaleLowerCase('tr-TR')
  const coloursByCard = new Map<string, Set<string>>()
  const all = new Set<string>()
  for (const item of rows) {
    const colour = norm(item.colour)
    if (!colour) continue
    all.add(colour)
    const set = coloursByCard.get(item.cardId) ?? new Set<string>()
    set.add(colour)
    coloursByCard.set(item.cardId, set)
  }
  const isNewRow = (item: { cardId: string }) => Boolean(outgoing) && item.cardId.startsWith('new:')
  const ownPicture = (item: { key: string; colour: string }) => {
    const others = new Set(rows.filter(other => norm(other.colour) !== norm(item.colour)).flatMap(other => outgoing?.get(other.key) ?? []))
    return (outgoing?.get(item.key) ?? []).some(picture => !others.has(picture))
  }
  return new Set(rows.filter(item => isNewRow(item) ? !ownPicture(item) : persisted ? (coloursByCard.get(item.cardId)?.size ?? 0) > 1 : all.size > 1).map(item => item.key))
}

// A row added later starts with its pictures pre-selected (owner, 12.11.2026: "Renk seçip Bordoya yeni bir beden
// eklenirse onda da görseller otomatik seçilmiş olarak eklensin … her XL'ye görsel eklediyse ve XL beden eklendiyse o XL
// görseli yenisinde de seçilmiş olarak eklensin"): the pictures every existing row of its colour holds, joined with
// those every existing row of its size holds across the other colours (two colours at least: one colour's size holds
// that colour's pictures), in the gallery's order, once each. A colour or size with no existing row gives nothing. This
// happens once, when the row is added; the owner can change it on the row's icon and the save writes it as the
// variant's own list. Nothing is stored for a colour or a size, and nothing is matched by name or look.
type AssignmentRow = { key: string; mediaRefs: string[] }
const commonRefs = (rows: ReadonlyArray<AssignmentRow>) => {
  if (!rows.length) return []
  const others = rows.slice(1).map(row => new Set(row.mediaRefs.map(refKey)))
  return rows[0].mediaRefs.filter(ref => others.every(keys => keys.has(refKey(ref))))
}
const textKey = (value: string) => value.trim().toLocaleLowerCase('tr-TR')

export function inheritAssignments<R extends AssignmentRow>(before: readonly R[], after: readonly R[], colourOf: (row: R) => string, sizeOf: (row: R) => string, strip: readonly string[] = []): R[] {
  const beforeKeys = new Set(before.map(row => row.key))
  const rank = new Map(strip.map((ref, index) => [refKey(ref), index]))
  return after.map(row => {
    if (beforeKeys.has(row.key) || row.mediaRefs.length) return row
    const colour = textKey(colourOf(row))
    const size = textKey(sizeOf(row))
    const byColour = colour ? commonRefs(before.filter(other => textKey(colourOf(other)) === colour)) : []
    const sizeRows = size ? before.filter(other => textKey(sizeOf(other)) === size && textKey(colourOf(other)) !== colour) : []
    const bySize = new Set(sizeRows.map(other => textKey(colourOf(other)))).size >= 2 ? commonRefs(sizeRows) : []
    const seen = new Set<string>()
    const refs = [...byColour, ...bySize]
      .filter(ref => { const key = refKey(ref); if (seen.has(key)) return false; seen.add(key); return true })
      .map((ref, index) => ({ ref, index, rank: rank.get(refKey(ref)) ?? Number.MAX_SAFE_INTEGER }))
      .sort((left, right) => left.rank - right.rank || left.index - right.index)
      .map(item => item.ref)
    return refs.length ? { ...row, mediaRefs: refs } : row
  })
}

// The colours each picture is assigned to by the rows (lower case), for variantOutgoingRefs.
export function assignedColoursByPicture(rows: ReadonlyArray<{ colour: string; refs: readonly string[] }>): Map<string, Set<string>> {
  const result = new Map<string, Set<string>>()
  for (const row of rows) for (const ref of row.refs) {
    const key = refKey(ref)
    const colours = result.get(key) ?? new Set<string>()
    colours.add(row.colour.toLocaleLowerCase('tr-TR'))
    result.set(key, colours)
  }
  return result
}

// Trendyol keeps one content (contentId) per colour and one picture list per content: the colours whose sizes would go
// with different lists (an update of such a content is refused, PRODUCT_CONTENT_GROUP_MISMATCH).
export function coloursWithMixedPictures(rows: ReadonlyArray<{ colour: string; refs: readonly string[] }>): string[] {
  const lists = new Map<string, { label: string; lists: Set<string> }>()
  for (const row of rows) {
    if (!row.colour.trim()) continue
    const key = row.colour.trim().toLocaleLowerCase('tr-TR')
    const entry = lists.get(key) ?? { label: row.colour.trim(), lists: new Set<string>() }
    entry.lists.add(row.refs.map(refKey).join('\n'))
    lists.set(key, entry)
  }
  return [...lists.values()].filter(entry => entry.lists.size > 1).map(entry => entry.label)
}

// The editor's size chart: the first colour card's in the family's order that has one, whichever row was opened.
export function familySizeChartUrl(cards: readonly FamilyCardPictures[] | null | undefined, openedCardChart: string | null): string | null {
  return cards?.find(card => card.sizeChartUrl)?.sizeChartUrl ?? openedCardChart
}

// Which colour labels each picture belongs to, for the strip's tile captions ("Siyah", "Tüm Renkler").
export function pictureColourLabel(owners: ReadonlySet<string>, cardColours: ReadonlyMap<string, string>): string {
  if (!owners.size) return ''
  if (cardColours.size > 1 && [...cardColours.keys()].every(productId => owners.has(productId))) return 'Tüm Renkler'
  return [...cardColours.entries()].filter(([productId]) => owners.has(productId)).map(([, colour]) => colour).join(', ')
}

// The owners of every strip picture as the save will place them (the same rule), for the captions.
export function familyPictureOwners(input: { strip: readonly string[]; cards: readonly FamilyCardPictures[]; rows: readonly ColourRowPictures[]; newRefs: readonly string[]; chart: FamilyChart }): Map<string, Set<string>> {
  const newKeys = new Set(input.newRefs.map(refKey))
  const chartSet = chartCards(input.cards, input.chart)
  return new Map(input.strip.map(ref => [refKey(ref), cardsOf(refKey(ref), input.cards, input.rows, input.chart, chartSet, key => newKeys.has(key))]))
}
