// What the bulk "Platformlarda Yayınla" popup sends and reports: the slices it posts, the cards with no KDV Oranı on
// their product card, and the notification that names every refused card with its reason.
import type { NotificationDetail } from '../../../shared/notifications'
import type { MarketplaceConnection, Product } from '../shared'
import { bulkPublishPlatformName } from './bulk-publish-status'
import { productFamilyKey } from './product-family-key'
import { unsentVariantsText } from '../product-publication-submit'

export type BulkPublicationFailure = { productId: string; productTitle: string; connectionId: string; code: string; message: string }
/** jobs: what was queued (the server names each job), so the result can be followed. */
// leftOut: the variants a queued card went without (a send that adds to a card already there), each with its reason.
export type BulkPublicationLeftOut = { productId: string; productTitle: string; connectionId: string; variants: Array<{ sku: string; code: string; message: string }> }
export type BulkPublicationResult = {
  queued: number; skipped: number; failed: BulkPublicationFailure[]; jobs?: Array<{ productId: string; connectionId: string; jobId: string }> | null; leftOut?: BulkPublicationLeftOut[] | null
}
export const bulkLeftOutCount = (result: Pick<BulkPublicationResult, 'leftOut'>) => (result.leftOut ?? []).reduce((count, card) => count + card.variants.length, 0)

type FamilyRecord = Pick<Product, 'id' | 'modelCode' | 'variants'> & Partial<Pick<Product, 'brandId' | 'familyKey'>>

const familyKey = (record: FamilyRecord | undefined, id: string) => productFamilyKey(record, id)

// The selection in slices of about `size` records. The colour cards of one model family stay in one slice: PttAVM and
// Shopify send a family as one product, and the server counts a sibling it adds as selected only when it is in the
// same request (cut between two slices, the second slice read the family's queued cards as already in progress).
export function bulkPublishChunks(productIds: readonly string[], records: readonly FamilyRecord[], size: number): string[][] {
  const byId = new Map(records.map(record => [record.id, record]))
  const families = new Map<string, string[]>()
  for (const id of productIds) {
    const key = familyKey(byId.get(id), id)
    const family = families.get(key)
    if (family) family.push(id)
    else families.set(key, [id])
  }
  const chunks: string[][] = []
  let current: string[] = []
  for (const family of families.values()) {
    if (current.length && current.length + family.length > size) { chunks.push(current); current = [] }
    current.push(...family)
  }
  if (current.length) chunks.push(current)
  return chunks
}

// How many selected records have no KDV Oranı on their product model: the server refuses them (VAT_RATE_REQUIRED), whatever
// their marketplace offers hold. A record the list does not hold is not
// counted; its card is unknown here.
export function bulkPublishMissingVat(records: ReadonlyArray<Pick<Product, 'variants' | 'vatRate'> | null> | null) {
  let missing = 0
  for (const record of records ?? []) {
    if (record && record.vatRate == null && record.variants.length) missing++
  }
  return missing
}

// One slice's request: the VAT is never sent, the server takes it from each product card.
export function bulkPublishRequestBody(productIds: readonly string[], connectionIds: readonly string[]) {
  return JSON.stringify({ productIds, connectionIds })
}

export function addBulkPublicationResult(total: BulkPublicationResult, part: BulkPublicationResult): BulkPublicationResult {
  return { queued: total.queued + part.queued, skipped: total.skipped + part.skipped, failed: [...total.failed, ...part.failed], jobs: [...(total.jobs ?? []), ...(part.jobs ?? [])], leftOut: [...(total.leftOut ?? []), ...(part.leftOut ?? [])] }
}

export function bulkPublishResultMessage(result: BulkPublicationResult, interrupted = false) {
  const parts = [`${result.queued.toLocaleString('tr-TR')} kayıt için aktarım başladı`]
  const leftOut = bulkLeftOutCount(result)
  if (leftOut) parts.push(`${leftOut.toLocaleString('tr-TR')} varyant gönderilmedi`)
  if (result.skipped) parts.push(`${result.skipped.toLocaleString('tr-TR')} kayıt zaten yayında veya işlemde`)
  if (result.failed.length) parts.push(`${new Set(result.failed.map(item => item.productId)).size.toLocaleString('tr-TR')} kayıt ${result.failed.length.toLocaleString('tr-TR')} gönderimde reddedildi`)
  return `${parts.join(', ')}.${interrupted ? ' Gönderim yarıda kesildi; kalanlar gönderilmedi.' : ''}`
}

// One row per refused record and reason: the record (with its model code when the list holds it) and the stores that
// refused it for that reason. A reason shared by every store reads once, so six refusals of one card are one row.
export function bulkPublishFailureDetails(
  failed: readonly BulkPublicationFailure[],
  connections: ReadonlyArray<Pick<MarketplaceConnection,
  'id' | 'platformCode' | 'displayName'>>,
  records: ReadonlyArray<Pick<Product,
  'id' | 'title' | 'modelCode'>> = [],
  limit = 40
): NotificationDetail[] {
  const connectionName = (id: string) => storeName(id, connections)
  const groups = new Map<string, { productId: string; title: string; message: string; stores: string[] }>()
  for (const failure of failed) {
    const key = `${failure.productId}\u0000${failure.message}`
    const group = groups.get(key)
    const store = connectionName(failure.connectionId)
    if (group) { if (!group.stores.includes(store)) group.stores.push(store) }
    else groups.set(key, { productId: failure.productId, title: failure.productTitle, message: failure.message, stores: [store] })
  }
  const rows = [...groups.values()].map(group => {
    const { model, title } = cardName(group, records)
    return { ...failureRow(model, title, group.stores, group.message), tone: 'error' as const }
  })
  if (rows.length <= limit) return rows
  return [...rows.slice(0, limit - 1), { label: 'Diğerleri', value: `${(rows.length - limit + 1).toLocaleString('tr-TR')} kayıt daha reddedildi.`, tone: 'error' as const }]
}

const storeName = (id: string, connections: ReadonlyArray<Pick<MarketplaceConnection, 'id' | 'platformCode' | 'displayName'>>) => {
  const connection = connections.find(item => item.id === id)
  return connection ? connection.displayName?.trim() || bulkPublishPlatformName(connection.platformCode) : 'Bilinmeyen Mağaza'
}

// A card in a row's label: its title, and its model code when the title does not hold it.
function cardName({ productId, title: said }: { productId: string; title: string }, records: ReadonlyArray<Pick<Product, 'id' | 'title' | 'modelCode'>>) {
  const record = records.find(item => item.id === productId)
  const title = said.trim() || record?.title.trim() || 'Ürün Kartı'
  const model = record?.modelCode?.trim()
  return { model: model && !title.includes(model) ? model : '', title }
}

/** A row per variant that stayed back, in the words of one product's result (unsentVariantsText); the refusals' rows come first. */
export function bulkPublishLeftOutDetails(
  leftOut: readonly BulkPublicationLeftOut[],
  connections: ReadonlyArray<Pick<MarketplaceConnection, 'id' | 'platformCode' | 'displayName'>>,
  records: ReadonlyArray<Pick<Product, 'id' | 'title' | 'modelCode'>> = [],
  limit = 40
): NotificationDetail[] {
  const rows = leftOut.flatMap(card => {
    const { model, title } = cardName({ productId: card.productId, title: card.productTitle }, records)
    return card.variants.map(variant => failureRow(model, title, [storeName(card.connectionId, connections)], unsentVariantsText([variant])))
  })
  return rows.length <= limit ? rows : [...rows.slice(0, limit - 1), { label: 'Diğerleri', value: `${(rows.length - limit + 1).toLocaleString('tr-TR')} varyant daha gönderilmedi.` }]
}

// What the bell keeps of a detail row (readNotificationDetails): a label of 60 characters and a value of 240.
const detailLabelLimit = 60
const detailValueLimit = 240
// Cut at the last whole word when one ends near the limit, with "…" in place of the rest.
function shortened(text: string, limit: number) {
  if (text.length <= limit) return text
  const cut = text.slice(0, limit - 1)
  const space = cut.lastIndexOf(' ')
  return `${(space >= limit - 16 ? cut.slice(0, space) : cut).trimEnd()}…`
}

// "MZ067 Kadın Roba Büzgülü … (Hepsiburada)" and the reason (owner, 18 Dec 2026): the model code first and the stores after
// the title, the title shortened with "…" so the bell never cuts the row in the middle ("… Gömlek (" before). Stores too many
// for the label go in front of the reason instead.
function failureRow(model: string, title: string, stores: readonly string[], message: string) {
  const head = model ? `${model} ` : ''
  const tail = ` (${stores.join(', ')})`
  const room = detailLabelLimit - head.length - tail.length
  if (room >= 12) return { label: `${head}${shortened(title, room)}${tail}`, value: shortened(message, detailValueLimit) }
  return { label: shortened(`${head}${title}`, detailLabelLimit), value: shortened(`${stores.join(', ')}: ${message}`, detailValueLimit) }
}
