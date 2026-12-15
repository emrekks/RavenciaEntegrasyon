// Ürün etiketleri (owner, 15 Dec 2026): the owner's own names for groups of products ("Penye Bluz"), given from the
// products list and used to pick the products of a bulk action. A tag sits on a model (a row of the list): every colour
// card of the row carries it. The server keeps the name unique by a folded key; the same fold here tells the popover that
// a typed name already exists, so Enter picks it instead of asking the server for a duplicate.
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { newIdempotencyKey } from '../../../shared/idempotency'

export type ProductTag = ApiAnswer<'getCatalogProductTags'>['items'][number]
export type TagChip = { id: string; name: string }
export type TagCard = { id: string; familyKey?: string | null; tags?: readonly TagChip[] | null }

export const TAG_NAME_MAX = 40
export const tagListKey = queryKeys.products('tags')

/** The server's key (CatalogKeyNormalizer.Key): accents and case dropped, İ/ı/I/i one letter, other characters one gap. */
export function tagNameKey(name: string) {
  return name.normalize('NFD').replace(/\p{M}/gu, '').replace(/ı/g, 'i').toLocaleLowerCase('en-US')
    .replace(/[^\p{L}\p{N}]+/gu, '-').replace(/^-+|-+$/g, '')
}

/** The name as it is stored: trimmed, white space runs as one space. */
export function tagDisplayName(name: string) {
  return name.trim().replace(/\s+/g, ' ')
}

/** Why a typed name cannot be a tag, or null. */
export function tagNameProblem(name: string) {
  const display = tagDisplayName(name)
  if (!display) return 'Etiket adı boş olamaz.'
  if (display.length > TAG_NAME_MAX) return `Etiket adı en fazla ${TAG_NAME_MAX} karakter olabilir.`
  if (!tagNameKey(display)) return 'Etiket adı en az bir harf veya rakam içermeli.'
  return null
}

export const compareTagNames = (left: string, right: string) => left.localeCompare(right, 'tr', { sensitivity: 'base', numeric: true })

/** The list filter value: tag ids, comma separated, "all:" in front when every tag is asked. */
export function parseTagFilter(value: string): { ids: string[]; all: boolean } {
  const all = value.startsWith('all:')
  return { ids: (all ? value.slice(4) : value).split(',').map(id => id.trim()).filter(Boolean), all }
}

export function tagFilterValue(ids: readonly string[], all: boolean) {
  return ids.length ? `${all && ids.length > 1 ? 'all:' : ''}${ids.join(',')}` : ''
}

/** GET /products: tags=<ids>&tagMatch=all. */
export function appendTagParams(params: URLSearchParams, value: string | undefined) {
  if (!value) return
  const { ids, all } = parseTagFilter(value)
  if (!ids.length) return
  params.set('tags', ids.join(','))
  if (all) params.set('tagMatch', 'all')
}

export type TagState = 'on' | 'off' | 'mixed'

/**
 * Each tag's state over the picked rows: on when every row (model) carries it, mixed when some do. A row is a model: its
 * colour cards share their tags, so a card that came without them does not make the tag mixed. `productIds`: the picked
 * records; when one of them is not among the cards (not loaded), its tags are not known, so no tag counts as on every row.
 */
export function tagStates(cards: readonly TagCard[], productIds?: readonly string[]): Map<string, TagState> {
  const rows = new Map<string, Set<string>>()
  for (const card of cards) {
    const key = card.familyKey ?? card.id
    const tags = rows.get(key) ?? new Set<string>()
    for (const tag of card.tags ?? []) tags.add(tag.id)
    rows.set(key, tags)
  }
  const counts = new Map<string, number>()
  for (const tags of rows.values()) for (const id of tags) counts.set(id, (counts.get(id) ?? 0) + 1)
  const known = new Set(cards.map(card => card.id))
  const complete = !productIds || productIds.every(id => known.has(id))
  return new Map([...counts].map(([id, count]) => [id, complete && count === rows.size ? 'on' : 'mixed']))
}

/** The next state of a tag clicked in the popover: mixed → on → off → back to mixed (only a tag that started mixed). */
export function nextTagState(current: TagState, initial: TagState): TagState {
  if (current === 'on') return 'off'
  if (current === 'off') return initial === 'mixed' ? 'mixed' : 'on'
  return 'on'
}

/** What Uygula sends: the tags turned on and off against how they started. */
export function tagChanges(initial: ReadonlyMap<string, TagState>, current: ReadonlyMap<string, TagState>) {
  const add: string[] = []
  const remove: string[] = []
  for (const [id, state] of current) {
    const before = initial.get(id) ?? 'off'
    if (state === before) continue
    if (state === 'on') add.push(id)
    else if (state === 'off') remove.push(id)
  }
  return { add, remove }
}

/** The row's chips: the union of its cards' tags, by name. */
export function rowTags(cards: readonly TagCard[]): TagChip[] {
  const byId = new Map<string, TagChip>()
  for (const card of cards) for (const tag of card.tags ?? []) byId.set(tag.id, tag)
  return [...byId.values()].sort((left, right) => compareTagNames(left.name, right.name))
}

export const loadProductTags = (signal?: AbortSignal) => hubApi<ApiAnswer<'getCatalogProductTags'>>('/catalog/product-tags', { signal }).then(answer => answer.items)

export const createProductTag = (name: string) =>
  hubApi<ApiAnswer<'postCatalogProductTags'>>('/catalog/product-tags', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ name: tagDisplayName(name) }) })

export const renameProductTag = (id: string, name: string) =>
  hubApi<ApiAnswer<'patchCatalogProductTagsById'>>(`/catalog/product-tags/${id}`, { method: 'PATCH', body: JSON.stringify({ name: tagDisplayName(name) }) })

export const deleteProductTag = (id: string) => hubApi<ApiAnswer<'deleteCatalogProductTagsById'>>(`/catalog/product-tags/${id}`, { method: 'DELETE' })

export const MAX_TAG_PRODUCTS = 2000

/**
 * The requests of an assignment: at most `size` cards each, the colour cards of a model kept in one request, so the answers'
 * model counts add up with every model counted once (a model cut in two would be counted by both). A card whose model is not
 * known (not loaded) stands alone; a model with more cards than a request holds is cut (a model has a handful of colours).
 */
export function tagRequestChunks(productIds: readonly string[], cards: readonly TagCard[], size = MAX_TAG_PRODUCTS): string[][] {
  const modelOf = new Map(cards.map(card => [card.id, card.familyKey ?? card.id]))
  const models = new Map<string, string[]>()
  for (const id of new Set(productIds)) {
    const key = modelOf.get(id) ?? id
    const members = models.get(key)
    if (members) members.push(id)
    else models.set(key, [id])
  }
  const chunks: string[][] = []
  let chunk: string[] = []
  for (const members of models.values()) {
    for (let index = 0; index < members.length; index += size) {
      const part = members.slice(index, index + size)
      if (chunk.length + part.length > size) { chunks.push(chunk); chunk = [] }
      chunk.push(...part)
    }
  }
  if (chunk.length) chunks.push(chunk)
  return chunks
}

/** A later request of a large assignment failed: what the earlier requests wrote is saved, the rest is not. */
export class TagAssignPartialError extends Error {
  readonly appliedModels: number
  readonly remainingRecords: number
  readonly reason: unknown
  constructor(appliedModels: number, remainingRecords: number, reason: unknown) {
    super('Etiket işlemi yarıda kaldı.')
    this.name = 'TagAssignPartialError'
    this.appliedModels = appliedModels
    this.remainingRecords = remainingRecords
    this.reason = reason
  }
}

/** What the popover says after a partial assignment; `reason` is the failed request's own message. */
export function tagPartialMessage(error: TagAssignPartialError, reason: string) {
  const count = (value: number) => value.toLocaleString('tr-TR')
  return `${count(error.appliedModels)} ürün kartına uygulandı; kalan ${count(error.remainingRecords)} katalog kaydına uygulanamadı: ${reason} Uygula ile yeniden deneyin (uygulananlar değişmez).`
}

/**
 * Adds and removes tags on the models of the given cards, 2.000 cards a request (tagRequestChunks), and answers how many
 * models (rows) it reached. When a request after the first fails, the earlier ones stay written: TagAssignPartialError says
 * how many models they reached and how many cards are left. Sending it all again is safe (the server skips what is there).
 */
export async function assignProductTags(productIds: readonly string[], add: readonly string[], remove: readonly string[], cards: readonly TagCard[] = []) {
  const chunks = tagRequestChunks(productIds, cards)
  let modelCount = 0
  for (const [index, chunk] of chunks.entries()) {
    try {
      const answer = await hubApi<ApiAnswer<'postCatalogProductTagsAssignments'>>('/catalog/product-tags/assignments', {
        method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ productIds: chunk, addTagIds: add, removeTagIds: remove })
      })
      modelCount += answer.modelCount
    } catch (error) {
      if (index === 0) throw error
      throw new TagAssignPartialError(modelCount, chunks.slice(index).reduce((sum, rest) => sum + rest.length, 0), error)
    }
  }
  return modelCount
}

/** The panel head's link that selects every row of the tag filter. */
export function tagSelectAllLabel(value: string, count: number) {
  const many = parseTagFilter(value).ids.length > 1
  return `${many ? 'Bu Etiketlere' : 'Bu Etikete'} Sahip Tüm Ürünleri Seç (${count.toLocaleString('tr-TR')})`
}
