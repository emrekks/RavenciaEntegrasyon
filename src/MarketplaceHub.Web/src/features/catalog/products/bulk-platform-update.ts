import { platformUpdatePlan, platformUpdateSendsPictures, type PlatformUpdateField } from '../product-editor/platform-update-fields'
import type { MarketplaceConnection, Product, ProductPlatformStatus } from '../shared'
import { isTrendyolHeld } from '../trendyol-unapproved'
import { bulkPublishStatusBucket, productConnectionStatus } from './bulk-publish-status'

// The product list's "Platformlara Güncelle": the editor's "Platformlarda Güncelle" for several saved products. Only
// what the owner picks in the window goes, when the owner presses Gönder (a manual write: the automatic price/stock
// switch stays as it is); a product goes only to a store it is already on, and a product with an empty required field
// (required-fields.ts) is held back, as the editor's Hızlı Güncelle stops on one.

type Connection = Pick<MarketplaceConnection, 'id' | 'platformCode' | 'displayName'>

// On the store already: live, partly live or matched there, or on Trendyol's unapproved list (still reviewed or refused
// there; trendyol-unapproved.ts). In progress, refused elsewhere or not there is not (an update needs the
// marketplace's listing).
export function isOnMarketplace(record: { platformStatuses?: readonly ProductPlatformStatus[] | null }, connection: Pick<MarketplaceConnection, 'platformCode' | 'displayName'>) {
  return isListedOn(record, connection) || isHeldOn(record, connection)
}

function isListedOn(record: { platformStatuses?: readonly ProductPlatformStatus[] | null }, connection: Pick<MarketplaceConnection, 'platformCode' | 'displayName'>) {
  const bucket = bulkPublishStatusBucket(productConnectionStatus(record, connection))
  return bucket === 'live' || bucket === 'partial' || bucket === 'linked'
}

// A product Trendyol still reviews or refused takes the product information (its unapproved update), not the price and
// stock: Trendyol has no offer for it yet.
function isHeldOn(record: { platformStatuses?: readonly ProductPlatformStatus[] | null }, connection: Pick<MarketplaceConnection, 'platformCode' | 'displayName'>) {
  return isTrendyolHeld(connection.platformCode, productConnectionStatus(record, connection)?.status)
}

// The menu item: off with its reason while none of the selected products is on any store that takes an update.
export function bulkPlatformUpdateMenuState(records: ReadonlyArray<{ platformStatuses?: readonly ProductPlatformStatus[] | null }>, connections: readonly Connection[]): { disabled: boolean; detail: string } {
  if (!records.length) return { disabled: true, detail: 'Önce en az bir ürün seçin' }
  if (!connections.length) return { disabled: true, detail: 'Güncellenebilir pazaryeri bağlantısı yok' }
  const anyLive = records.some(record => connections.some(connection => isOnMarketplace(record, connection)))
  return anyLive ? { disabled: false, detail: 'Seçili ürünlerin güncellemesini gönder' } : { disabled: true, detail: 'Seçili ürünlerin hiçbiri pazaryerinde yayında değil' }
}

export { productRequiredGaps } from '../product-editor/product-required-gaps'


// gaps: the required fields the card misses, by their labels (POST /products/update-readiness).
export type BulkUpdateRecord = Pick<Product, 'id' | 'title' | 'status'> & { platformStatuses?: readonly ProductPlatformStatus[] | null; gaps: readonly string[] }

export type BulkUpdateRequest =
  | { kind: 'product'; productId: string; connectionId: string; fields: PlatformUpdateField[]; sendGroupId?: string }
  | { kind: 'priceInventory'; productId: string; connectionId: string; price: boolean; stock: boolean }

// Cards of one send to one Trendyol store go in one request per step (TrendyolUpdateGroups, up to 1,000 items); a group
// is kept small so a card does not wait long for the others of its group.
export const bulkUpdateGroupSize = 25

// Whether the pick sends the card's pictures to the store (the editor's rule, use-platform-update.ts): Görseller, Hepsiburada's
// whole package, or any product field to a card Trendyol still reviews or refused (its update is the whole card).
export function picturesGoTo(record: { platformStatuses?: readonly ProductPlatformStatus[] | null }, connection: Connection, fields: readonly PlatformUpdateField[]) {
  return platformUpdateSendsPictures(connection.platformCode, fields, { trendyolUnapproved: isHeldOn(record, connection), fromList: true })
}

// What Gönder sends: for each picked store, each ready product on it gets the product information this marketplace
// takes of the pick (one job) and the price and/or stock part (one job). A draft or a product with a required gap is
// held back; a product not on the store is left out there, and so is one `heldOn` holds back there (a variant without a
// picture of its colour where the pictures go: both its jobs stay, the owner assigns the pictures first).
export function bulkPlatformUpdateRequests(records: readonly BulkUpdateRecord[], connections: readonly Connection[], connectionIds: readonly string[], fields: readonly PlatformUpdateField[], newGroupId: () => string,
  heldOn: (record: BulkUpdateRecord, connection: Connection) => boolean = () => false): BulkUpdateRequest[] {
  const requests: BulkUpdateRequest[] = []
  const ready = records.filter(record => !record.gaps.length && record.status.trim().toUpperCase() !== 'DRAFT')
  for (const connectionId of new Set(connectionIds)) {
    const connection = connections.find(item => item.id === connectionId)
    if (!connection) continue
    const plan = platformUpdatePlan(connection.platformCode, fields, { fromList: true })
    const onStore = bulkUpdateCardsOn(ready, connection).filter(record => !heldOn(record, connection))
    if (plan.productFields.length) {
      for (let start = 0; start < onStore.length; start += bulkUpdateGroupSize) {
        const group = onStore.slice(start, start + bulkUpdateGroupSize)
        const sendGroupId = group.length > 1 ? newGroupId() : undefined
        for (const record of group) requests.push({ kind: 'product', productId: record.id, connectionId, fields: [...plan.productFields], ...(sendGroupId ? { sendGroupId } : {}) })
      }
    }
    if (plan.price || plan.stock) for (const record of onStore.filter(item => isListedOn(item, connection))) requests.push({ kind: 'priceInventory', productId: record.id, connectionId, price: plan.price, stock: plan.stock })
  }
  return requests
}

// The records the product information goes to on one store: ready (no gap, not a draft) and on that store.
export function bulkUpdateCardsOn<T extends Pick<BulkUpdateRecord, 'gaps' | 'status' | 'platformStatuses'>>(records: readonly T[], connection: Connection) {
  return records.filter(record => !record.gaps.length && record.status.trim().toUpperCase() !== 'DRAFT' && isOnMarketplace(record, connection))
}

// How many of the records are on each store, for the store's card ("4/6 renk kartı bu mağazada").
export function onMarketplaceCount(records: ReadonlyArray<{ platformStatuses?: readonly ProductPlatformStatus[] | null }>, connection: Connection) {
  return records.filter(record => isOnMarketplace(record, connection)).length
}

// The question Gönder asks over a whole filter (owner, 19 Dec 2026: the count it reaches, said plainly), in products (models, as
// the list head counts them): how many go to how many stores, how many wait for their pictures and how many are held back.
// pictureCodes: the model codes of those waiting for pictures (five are named).
export function bulkUpdateConfirmation({ products, stores, pictureCodes, heldBack }: { products: number; stores: number; pictureCodes: readonly string[]; heldBack: number }) {
  const count = (value: number) => value.toLocaleString('tr-TR')
  const named = pictureCodes.slice(0, 5).join(', ')
  const more = pictureCodes.length - 5
  const lines = [`Filtredeki ${count(products)} modelin seçili bilgileri ${count(stores)} mağazaya gönderilecek.`]
  if (pictureCodes.length) lines.push(`${count(pictureCodes.length)} modelin görseli eşlenmemiş; görsel giden mağazalara gönderilmeyecek: ${named}${more > 0 ? ` ve ${count(more)} model daha` : ''}.`)
  if (heldBack) lines.push(`${count(heldBack)} model zorunlu eksik ya da taslak olduğu için gönderilmeyecek.`)
  return { title: 'Filtredeki Ürünleri Güncelle', confirmLabel: `${count(products)} Modeli Gönder`, lines }
}
