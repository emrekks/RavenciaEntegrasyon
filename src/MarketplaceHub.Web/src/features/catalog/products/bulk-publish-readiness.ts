import type { ApiAnswer } from '../../../shared/api/api-answer'
import type { QueryClient } from '@tanstack/react-query'
import { hubApi, loadAllPages } from '../../../shared/api'
import {
  blockLeftOutWhenAdding,
  fixableValueMappings,
  lacksWebColorMatch,
  withoutOwnWebColors,
  type PublicationAttributeIssue,
  type PublicationAttributeIssues,
  type PublicationAttributeSelection,
  type PublicationValueMappingFix
} from '../publication-attribute-readiness'
import { isPublicationLive, isPublicationStatusPending } from '../publication-status'
import {
  connectionCapabilitiesQueryKey,
  loadConnectionCapabilities,
  loadPublicationAttributeIssues,
  missingPublicationChecks,
  publicationAttributeSelectionsFor,
  publicationBlockingIssues,
  publicationProductChecks,
  publicationReadinessDraftFromProduct,
  publicationReadinessQueryKey,
  publicationRequirementSets,
  readCategoryRequirements,
  shopifyCapabilityIssues,
  sortRequirements,
  type CategoryRequirement,
  type ConnectionCapability,
  type PublicationProductCheck
} from '../product-editor/publication-readiness'
import { productRequiredGaps } from '../product-editor/product-required-gaps'
import { withRequiredFields } from '../product-editor/publish-gap-issues'
import { isFilledOnProduct } from '../missing-field/missing-fields'
import { savedModelHasPicture } from '../variant-pictures'
import type { Category, MarketplaceConnection, Product } from '../shared'
import { bulkPublishChunks } from './bulk-publish-run'
import { bulkPublishPlatformName, bulkPublishStatusBucket, productConnectionStatus } from './bulk-publish-status'
import { queryKeys } from '../../../shared/api/query-keys'
import { attributeListFetchingText, isAttributeListFetching } from '../publication-readiness-wait'
import { publicationReadinessFailureDetail } from '../publication-readiness-error'
import type { PublicationProductGap } from '../product-editor/publication-product-gaps'
import { modelCodeOf, productFamilyKey } from './product-family-key'
import { isLeftOutVariant } from '../publication-left-out-variants'
import type { ProductReader } from '../product-views'
import { isAnswered, unreadDetail, unreadTitle, unsaidGaps, withServerGaps, type PublicationGap, type ServerReadiness } from '../publication-server-readiness'

// The bulk publish popup runs the editor's publish checks on every selected record, a few at a time, so a card says
// what the editor's card would say for each product: the same gaps, the same value mappings to complete.

export const bulkReadinessConcurrency = 6

export type BulkReadinessIssue = { attribute: string; detail: string }
export type BulkProductReadiness = {
  productId: string
  title: string
  // Its picture as the check read it, for a record the list page does not hold.
  picture?: string | null
  // Already on the marketplace (live, matched or in progress), as the list or the send's own answer says: the server skips it.
  skipped: boolean
  // Skipped because the owner cut its link there: left out of the send, and said as such.
  cut?: boolean
  // The list had no status for it here and the publication status says it is not out there (the editor's "Henüz
  // yayınlanmadı"): the card counts it as not published instead of unknown.
  notPublished?: boolean
  // Some of its variants are on this store already: the send adds to a live card, where a left-out value blocks (blockLeftOutWhenAdding).
  addsToListing?: boolean
  issues: BulkReadinessIssue[]
  // Nothing is known to be missing, but something could not be read (`issues` says what): neither ready nor held back by a gap.
  unknown?: boolean
  // Optional attributes the store would get without a value: they do not block, the card lists them as warnings.
  // `issue`: the check's own finding, so a warning is fixed as on a single product's card (mapping-fix.ts).
  warnings?: Array<BulkReadinessIssue & { fixable: boolean; issue: PublicationAttributeIssue }>
  fixes: PublicationValueMappingFix[]
  categoryScope?: string
  // The panel category, for "Kategori Eşle" when the store has no current mapping of it.
  categoryId?: string
  categoryName?: string
  categoryMapping?: 'missing' | 'stale'
  // The mapping check could not read what it needs (not a gap of the product): the card offers "Yeniden Dene".
  checkFailed?: boolean
  // Right after a category mapping save: the mapped category's attribute list is still being fetched (a calm line, not a failure; it is checked again by itself).
  fetchingList?: boolean
  // The same findings field by field, for "Eksikleri Gider" (publish-gaps), which lists them by cause instead of by product.
  // `model`: the product's model (brand and model code); `unread` and `checkError`: what could not be read, in words.
  model: { key: string; code: string }
  unread?: string
  checkError?: string
  productGaps?: PublicationProductGap[]
  connectionGaps?: BulkReadinessIssue[]
  mappingIssues?: PublicationAttributeIssue[]
  // What only the send itself refuses (publication-server-readiness.ts): a brand with no mapping, a barcode another card holds.
  serverGaps?: PublicationGap[]
  // The variants the send goes without while the card's others go: a warning each (publication-left-out-variants.ts).
  leftOutVariants?: PublicationGap[]
  categoryScopeName?: string
  categoryScopePath?: string
  savedCategoryId?: string
  missingValueLists?: string[]
  valueLists?: PublicationAttributeIssues['valueLists']
  // The category attributes the missing field window can write on this record, from a list of values or typed.
  fillable?: FillableAttributes
  // The record's model (every colour card: GET /products/{id} answers them all), its variants without a picture (variant-pictures.ts),
  // and whether it holds any picture at all to assign from.
  variantCount?: number
  variantsWithoutMedia?: number
  modelHasPicture?: boolean
}
// `unread`: the records nothing is known of until they are read again.
export type BulkConnectionReadiness = { entries: BulkProductReadiness[]; blocked: BulkProductReadiness[]; unread: BulkProductReadiness[]; readyCount: number; skippedCount: number }

type FillableAttributes = ReadonlyMap<string, 'list' | 'typed'>
export type Connection = Pick<MarketplaceConnection, 'id' | 'platformCode' | 'displayName'>

// Whether a record needs the check on a connection: what the list knows first, else the publication status the editor's
// card reads. Live or in progress is skipped (the editor's card says "Zaten yayında" and checks nothing).
async function marketplaceStanding(client: QueryClient, listRecord: Product | null, productId: string, connection: Connection): Promise<'skip' | 'cut' | 'check' | 'notPublished'> {
  const bucket = bulkPublishStatusBucket(listRecord ? productConnectionStatus(listRecord, connection) : null)
  if (bucket === 'cut') return 'cut'
  if (isPlaced(bucket)) return 'skip'
  if (bucket !== 'unknown') return 'check'
  const status = await client.query({
    queryKey: queryKeys.publicationStatus(productId, connection.id),
    queryFn: ({ signal }) => hubApi<ApiAnswer<'getProductsByIdPublicationStatusByConnectionId'>>(`/products/${productId}/publication-status/${connection.id}`, { cache: 'no-store', signal }),
    staleTime: 15_000,
    retry: false
  }).catch(() => null)
  // Unread stays unknown: it is checked, but not called "not published".
  if (!status) return 'check'
  return isPublicationLive(status.actualStatus) || isPublicationStatusPending(status.actualStatus, status.lastJobStatus) ? 'skip' : 'notPublished'
}

// A record as the checks read it: its product and the category's requirements, read once for every connection. A scoped recheck
// keeps the product and builds the rest again when the category's requirements changed (a saved mapping can add one).
export type CheckedRecord = {
  product: Product
  categoryId: string
  categoryName: string
  requirements: CategoryRequirement[] | null
  productChecks: PublicationProductCheck[]
  selectedAttributes: PublicationAttributeSelection[]
  variantsWithoutMedia: number
  modelHasPicture: boolean
  fillable: FillableAttributes
  model: { key: string; code: string }
}

export function readRequirements(client: QueryClient, categoryId: string) {
  return client.query({
    queryKey: queryKeys.categoryRequirements(categoryId),
    queryFn: ({ signal }) => hubApi<ApiAnswer<'getCatalogCategoriesByIdAttributeRequirements'>>(`/catalog/categories/${categoryId}/attribute-requirements`, { signal }),
    staleTime: 15_000,
    retry: false
  }).then(rows => sortRequirements(readCategoryRequirements(rows)), () => null)
}

const modelOf = (record: Product | null, id: string) => ({
  key: productFamilyKey(record ?? undefined, id),
  code: record ? modelCodeOf(record) : 'Ürün kartı'
})

function fillableAttributes(requirements: CategoryRequirement[], variantAttributeIds: readonly string[]): FillableAttributes {
  const webColorId = publicationRequirementSets(requirements).webColorRequirement?.attributeId
  return new Map(requirements.filter(requirement => isFilledOnProduct(requirement, webColorId, variantAttributeIds)).map(requirement => [requirement.attributeId, requirement.attribute.values.length ? 'list' : 'typed']))
}

export async function buildCheckedRecord(client: QueryClient, product: Product): Promise<CheckedRecord> {
  const categoryId = product.categoryId ?? ''
  // The editor's category list (same query), for the category's name in the "not mapped" gap.
  const categories = categoryId ? await client.query({ queryKey: queryKeys.categories('new-product'), queryFn: ({ signal }) => loadAllPages<Category>('/catalog/categories', { signal }), staleTime: 60_000, retry: false }).catch(() => null) : null
  const requirements = categoryId ? await readRequirements(client, categoryId) : null
  const draft = publicationReadinessDraftFromProduct(product, requirements ?? [])
  return {
    product,
    categoryId,
    categoryName: categories?.items.find(item => item.id === categoryId)?.name ?? '',
    requirements,
    productChecks: withRequiredFields(publicationProductChecks(draft, { items: requirements ?? [], isLoading: false, isError: Boolean(categoryId) && !requirements, isSuccess: Boolean(requirements) }),
      productRequiredGaps(product), product.vatRate == null),
    selectedAttributes: publicationAttributeSelectionsFor(draft, requirements ?? []),
    variantsWithoutMedia: draft.variantsWithoutMedia ?? 0,
    modelHasPicture: savedModelHasPicture(product),
    fillable: fillableAttributes(requirements ?? [], draft.variantAttributeIds),
    model: modelOf(product, product.id)
  }
}

// What a run shares between its records: `fresh` says whether a category was mapped a moment ago (its lists may still be on their
// way); `product` reads a record (productViewsReader) and `server` asks what the send itself would answer for it (serverReadinessBatcher), many in one request; `missingLists` keeps the refusal of a category whose field list is not there, so it is asked for once, not per record.
export type ReadinessRun = { fresh?: (connectionId: string, categoryId: string) => boolean; missingLists: Map<string, unknown>; product: ProductReader; server: ServerReadiness }
const isPlaced = (bucket: string) => bucket === 'live' || bucket === 'processing' || bucket === 'linked'
/** Whether the list already knows the record is on every store, or cut there: nothing is asked of the send about it then. */
export const isOnEveryStore = (record: Product | null, connections: readonly Connection[]) => Boolean(record) && connections.every(connection => {
  const bucket = bulkPublishStatusBucket(productConnectionStatus(record!, connection))
  return isPlaced(bucket) || bucket === 'cut'
})

// A record nothing is known of, on one store: neither ready nor held back by a gap, until it is read again.
const unreadOn = (record: CheckedRecord, connection: Connection): BulkProductReadiness => ({
  productId: record.product.id, title: record.product.title, picture: pictureOf(record.product), skipped: false, issues: [{ attribute: unreadTitle, detail: unreadDetail(connection.displayName) }], unknown: true, fixes: [],
  categoryId: record.categoryId, categoryName: record.categoryName, model: record.model, checkFailed: true, checkError: unreadDetail(connection.displayName)
})

/** One record's check on a store. One that fails in a way nobody foresaw is unread there: an error out of here would leave the window checking for good. */
export async function checkRecordOnConnection(...check: Parameters<typeof readRecordOnConnection>): Promise<BulkProductReadiness> {
  try { return await readRecordOnConnection(...check) } catch (error) { return stoppedCheck(error, check[1], check[2]) }
}
function stoppedCheck(error: unknown, record: CheckedRecord, connection: Connection) {
  console.error('Yayın kontrolü beklenmeyen bir hatayla durdu.', error)
  return unreadOn(record, connection)
}

// One record's mapping check on a store, with the store's own gaps (Shopify's permissions).
async function readRecordOnConnection(client: QueryClient, record: CheckedRecord, connection: Connection, run: ReadinessRun, notPublished: boolean, addsToListing = false): Promise<BulkProductReadiness> {
  const { product, categoryId, categoryName, productChecks, selectedAttributes } = record
  const isShopify = connection.platformCode.trim().toUpperCase() === 'SHOPIFY'
  const cardName = connection.displayName
  // As the editor's card: a Shopify store without its verified write permissions blocks (the server would answer
  // SHOPIFY_PUBLICATION_SCOPES_REQUIRED). The card's own query, so each store is read once.
  let capabilities: ConnectionCapability[] | undefined
  let capabilitiesFailed = false
  if (isShopify) {
    try {
      capabilities = await client.query({ queryKey: connectionCapabilitiesQueryKey(connection.id), queryFn: ({ signal }) => loadConnectionCapabilities(connection.id, signal), staleTime: 15_000, retry: false })
    } catch { capabilitiesFailed = true }
  }
  let mapping: PublicationAttributeIssues | undefined
  const place = `${connection.id}:${categoryId}`
  let mappingError: unknown = run.missingLists.get(place) ?? null
  // As the editor's card: every store needs its category mapping (Shopify its product type), nothing is checked without a category.
  if (categoryId && !mappingError) {
    try {
      const read = await client.query({
        queryKey: publicationReadinessQueryKey(connection.id, categoryId, selectedAttributes),
        queryFn: () => loadPublicationAttributeIssues(client, connection, cardName, categoryId, selectedAttributes, categoryName),
        staleTime: 15_000,
        retry: false
      })
      // Adding to a card already there: its send history decides which left-out values may be held (the editor card's query), and
      // which colours go with the store's own Web Color.
      const history = addsToListing || lacksWebColorMatch(read) ? (await client.query({
        queryKey: queryKeys.publicationStatus(product.id, connection.id),
        queryFn: ({ signal }) => hubApi<ApiAnswer<'getProductsByIdPublicationStatusByConnectionId'>>(`/products/${product.id}/publication-status/${connection.id}`, { cache: 'no-store', signal }),
        staleTime: 15_000,
        retry: false
      }).catch(() => null))?.attributeHistory : null
      mapping = withoutOwnWebColors(blockLeftOutWhenAdding(read, addsToListing, history), history)
    } catch (reason) {
      mappingError = reason
      if (isAttributeListFetching(reason)) run.missingLists.set(place, reason)
    }
  }
  // The send's own answer: a record it refuses is not ready, whatever the checks above know, nor is one it says nothing about.
  let sendGaps: PublicationGap[] = []
  let leftOutVariants: PublicationGap[] = []
  let sendError: unknown = null
  try {
    const answer = (await run.server(product.id, connection.id)).find(item => item.connectionId === connection.id)
    if (!isAnswered(answer)) sendError = new Error(unreadTitle)
    // Yayınla would pass over it: there already, or on its way.
    else if (answer.state === 'ALREADY_THERE' || answer.state === 'IN_PROGRESS')
      return { productId: product.id, title: product.title, picture: pictureOf(product), skipped: true, issues: [], fixes: [], categoryId, categoryName, model: record.model }
    else {
      if (answer.state === 'BLOCKED') sendGaps = answer.gaps
      leftOutVariants = answer.gaps.filter(isLeftOutVariant)
    }
  } catch (reason) { sendError = reason ?? new Error(unreadTitle) }
  const fresh = run.fresh?.(connection.id, categoryId) ?? false
  const waitingForFields = fresh && isAttributeListFetching(mappingError)
  const missingChecks = missingPublicationChecks(productChecks, connection.platformCode)
  const connectionGaps = shopifyCapabilityIssues(connection.platformCode, capabilities, capabilitiesFailed)
  const ownIssues = publicationBlockingIssues(missingChecks, connectionGaps, mapping?.requiredIssues ?? [], waitingForFields ? null : mappingError, cardName)
  // A gap is something found missing; a list, a permission or an answer that could not be read is none.
  const unreadable = Boolean(sendError) || (Boolean(mappingError) && !waitingForFields) || capabilitiesFailed || ownIssues.some(issue => issue.gap?.problem === 'unread')
  const found = publicationBlockingIssues(missingChecks, capabilitiesFailed ? [] : connectionGaps, mapping?.requiredIssues ?? [], null, cardName).some(issue => issue.gap?.problem !== 'unread') || unsaidGaps([], sendGaps).length > 0
  return {
    productId: product.id,
    title: product.title,
    picture: pictureOf(product),
    skipped: false,
    notPublished,
    addsToListing,
    issues: [
      ...withServerGaps(ownIssues, sendGaps),
      ...(sendError ? [{ attribute: unreadTitle, detail: unreadDetail(cardName) }] : []),
      ...(waitingForFields ? [{ attribute: `${cardName} özellik kontrolü`, detail: attributeListFetchingText(bulkPublishPlatformName(connection.platformCode)) }] : [])
    ],
    ...(unreadable && !found && !waitingForFields ? { unknown: true } : {}),
    warnings: (mapping?.optionalWarnings ?? []).map(issue => ({ attribute: issue.attribute, detail: issue.detail, fixable: Boolean(issue.fix), issue })),
    fixes: fixableValueMappings(mapping),
    categoryScope: mapping?.categoryScope,
    categoryId,
    categoryName,
    categoryMapping: mapping?.categoryMapping,
    checkFailed: (Boolean(mappingError) && !waitingForFields) || Boolean(sendError),
    // The fields' value lists follow the field list one by one; until a mapped field's list is here its values are not gaps yet.
    fetchingList: waitingForFields || (fresh && Boolean(mapping?.missingValueLists?.length)),
    model: record.model,
    checkError: mappingError && !waitingForFields ? publicationReadinessFailureDetail(cardName, mappingError) : sendError ? unreadDetail(cardName) : undefined,
    productGaps: missingChecks.flatMap(check => check.gaps ?? []),
    connectionGaps,
    mappingIssues: mapping?.requiredIssues,
    serverGaps: unsaidGaps(ownIssues, sendGaps),
    leftOutVariants,
    categoryScopeName: mapping?.categoryScopeName,
    categoryScopePath: mapping?.categoryScopePath,
    savedCategoryId: mapping?.savedCategoryId,
    missingValueLists: mapping?.missingValueLists,
    valueLists: mapping?.valueLists,
    fillable: record.fillable,
    variantCount: product.variants.length,
    variantsWithoutMedia: record.variantsWithoutMedia,
    modelHasPicture: record.modelHasPicture
  }
}

const pictureOf = (product: Product) => product.familyImageUrl || product.primaryImageUrl || product.mediaUrls?.[0] || null

// One record on every connection: its product checks once, then each marketplace's mapping check. `onRecord` keeps what was read for
// a later scoped recheck.
export async function checkProductReadiness(
  client: QueryClient, productId: string, listRecord: Product | null, connections: Connection[],
  run: ReadinessRun, onRecord?: (record: CheckedRecord) => void
): Promise<Map<string, BulkProductReadiness>> {
  const results = new Map<string, BulkProductReadiness>()
  let product: Product
  let record: CheckedRecord
  try {
    // The run's own read, never a cached query's: a run that ends drops its reads, and must not take another's with it.
    product = await run.product(productId)
    record = await buildCheckedRecord(client, product)
  } catch {
    const unread = 'Ürün okunamadı; listeyi yenileyip yeniden deneyin.'
    for (const connection of connections)
      results.set(connection.id, { productId, title: listRecord?.title ?? 'Ürün kartı', skipped: false, issues: [{ attribute: 'Ürün kaydı', detail: unread }], unknown: true, fixes: [], model: modelOf(listRecord, productId), unread })
    return results
  }
  onRecord?.(record)
  for (const connection of connections) {
    const standing = await marketplaceStanding(client, listRecord, productId, connection).catch((error: unknown) => stoppedCheck(error, record, connection))
    if (typeof standing !== 'string') { results.set(connection.id, standing); continue }
    results.set(connection.id, standing === 'skip' || standing === 'cut'
      ? { productId, title: product.title, picture: pictureOf(product), skipped: true, cut: standing === 'cut', issues: [], fixes: [], categoryId: record.categoryId, categoryName: record.categoryName, model: record.model }
      : await checkRecordOnConnection(client, record, connection, run, standing === 'notPublished', (listRecord ? productConnectionStatus(listRecord, connection)?.matchedVariantCount ?? 0 : 0) > 0))
  }
  return results
}

export function summarizeConnectionReadiness(entries: BulkProductReadiness[]): BulkConnectionReadiness {
  const unread = entries.filter(entry => !entry.skipped && entry.unknown)
  const blocked = entries.filter(entry => !entry.skipped && !entry.unknown && entry.issues.length > 0)
  const skippedCount = entries.filter(entry => entry.skipped).length
  return { entries, blocked, unread, readyCount: entries.length - blocked.length - unread.length - skippedCount, skippedCount }
}

// No record would go there: all are held back by a gap, could not be read, are there already or cut. The store cannot be selected.
export function nothingToSend(readiness: BulkConnectionReadiness | null | undefined) {
  return Boolean(readiness && readiness.entries.length > 0 && readiness.readyCount === 0)
}

// Runs `task` over `items`, at most `limit` at once.
export async function runLimited<T>(items: T[], limit: number, task: (item: T) => Promise<void>, cancelled: () => boolean) {
  let next = 0
  const worker = async () => {
    while (!cancelled() && next < items.length) await task(items[next++])
  }
  await Promise.all(Array.from({ length: Math.min(limit, items.length) }, worker))
}

// The run's slices: a store whose records all passed gets every selected record (the server skips what is already
// out there); a store with gaps, or with records that could not be read, gets only the others, and none a record whose link the owner cut there.
// Stores that get the same records share slices.
export function bulkPublishPlan(productIds: string[], records: Parameters<typeof bulkPublishChunks>[1], connectionIds: string[], readiness: Map<string, BulkConnectionReadiness>, size = 50) {
  const groups = new Map<string, { productIds: string[]; connectionIds: string[] }>()
  for (const connectionId of connectionIds) {
    const blocked = new Set((readiness.get(connectionId)?.entries ?? []).filter(entry => entry.cut || (!entry.skipped && (entry.unknown || entry.issues.length > 0))).map(entry => entry.productId))
    const ids = productIds.filter(id => !blocked.has(id))
    if (!ids.length) continue
    const key = ids.join(',')
    const group = groups.get(key)
    if (group) group.connectionIds.push(connectionId)
    else groups.set(key, { productIds: ids, connectionIds: [connectionId] })
  }
  const chunks = [...groups.values()].flatMap(group => bulkPublishChunks(group.productIds, records, size).map(part => ({ productIds: part, connectionIds: group.connectionIds })))
  return { chunks, total: chunks.reduce((count, chunk) => count + chunk.productIds.length, 0) }
}
