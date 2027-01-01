import { priceFieldText } from '../quick-price-edit'
import { answeredUnderKey, newIdempotencyKey } from '../../../shared/idempotency'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import type { VariantPlatformStatus } from '../shared'
import { priceInputNumber } from './card-prices'

// Pazaryerlerine Özel Fiyat on a new card: a marketplace with an entry has its own price, one without sells at the
// main (panel) price. Every switch starts off and its two inputs show 0 until the user turns it on and types a price.
export type ChannelPricingDraft = { listPrice: string; salePrice: string }

// A per-variant marketplace price staged for the page's Kaydet (Toplu Düzenle, the variant price window on a new card):
// numbers, never text. A typed price is read once, when it is typed; a loaded price stays the number it was loaded as
// (review 23 Nov: a stored 631.104 turned into the text "631,104" and read again by the typed rule became NaN).
export type StagedOfferPrices = { listPrice: number; salePrice: number }

// The variant prices waiting for Kaydet without one marketplace's: its Özel Fiyat was switched off, so none of them is wanted.
export const stagedWithoutChannel = (staged: Record<string, StagedOfferPrices>, connectionId: string) =>
  Object.fromEntries(Object.entries(staged).filter(([key]) => !key.endsWith(`:${connectionId}`)))
// Whether every variant has a price of its own waiting there: the marketplace's card then needs no amount (each variant's wins over it).
// A variant without an offer there shows "—" in Toplu Düzenle and takes no price, so it is not waited for; with no offer at all (a
// product not saved yet) every variant counts.
type StagedRow = { key: string; platformStatuses?: ReadonlyArray<{ connectionId?: string | null; offerId?: string | null }> | null }
export function everyVariantStaged(rows: readonly StagedRow[], staged: Readonly<Record<string, StagedOfferPrices>>, connectionId: string): boolean {
  const offered = rows.filter(row => row.platformStatuses?.some(status => status.connectionId === connectionId && status.offerId))
  const counted = offered.length ? offered : rows
  return counted.length > 0 && counted.every(row => (staged[`${row.key}:${connectionId}`]?.salePrice ?? 0) > 0)
}
export const emptyChannelPricingDraft: ChannelPricingDraft = { listPrice: '0', salePrice: '0' }

// What the inputs show: the special price when the switch is on, else 0 (the panel price is used, not these).
export function channelPricingInputs(draft: ChannelPricingDraft | undefined): ChannelPricingDraft {
  return draft ?? emptyChannelPricingDraft
}

// A copied card keeps only the marketplaces whose saved price differs from the main price; a platform that sold at
// the main price (or has no price) starts off like on any new card.
export function copiedChannelPricing(platforms: VariantPlatformStatus[], listPrice: number, salePrice: number): Record<string, ChannelPricingDraft> {
  return Object.fromEntries(platforms.flatMap(platform => {
    if (!platform.connectionId) return []
    const platformList = platform.listPrice ?? listPrice
    const platformSale = platform.salePrice ?? salePrice
    if (platformList === listPrice && platformSale === salePrice) return []
    return [[platform.connectionId, { listPrice: priceFieldText(platformList), salePrice: priceFieldText(platformSale) }] as const]
  }))
}

// A save whose price write failed on some marketplaces (A-6): their Özel Fiyat cards keep what was typed through the
// refill after the save, so the next Kaydet writes it again; the rest refill from the saved product.
export function keptChannelPricingDrafts(channelPricing: Readonly<Record<string, ChannelPricingDraft>>, failedConnectionIds: readonly string[]): Record<string, ChannelPricingDraft> | null {
  const kept = Object.fromEntries(failedConnectionIds.filter(connectionId => connectionId in channelPricing).map(connectionId => [connectionId, channelPricing[connectionId]]))
  return Object.keys(kept).length ? kept : null
}
export function channelPricingAfterRefill(saved: Readonly<Record<string, ChannelPricingDraft>>, kept: Readonly<Record<string, ChannelPricingDraft>> | null): Record<string, ChannelPricingDraft> {
  return kept ? { ...saved, ...kept } : { ...saved }
}

// Platform Fiyatları writes its prices at once. Beside other unsaved edits the form is not refilled, so the Özel Fiyat switches of
// the marketplaces written take what the saved product now says; a switch or price the person changed in this form stays theirs.
export function channelPricingAfterOwnWrite(saved: Readonly<Record<string, ChannelPricingDraft>>, written: readonly string[], form: {
  channelPricing: Readonly<Record<string, ChannelPricingDraft>>
  base: Readonly<Record<string, ChannelPricingDraft>>
  opened: ReadonlySet<string>
}): Record<string, ChannelPricingDraft> {
  return Object.fromEntries(written.flatMap(connectionId => {
    const [prices, shown, base] = [saved[connectionId], form.channelPricing[connectionId], form.base[connectionId]]
    const switched = Boolean(shown) !== form.opened.has(connectionId)
    const typed = Boolean(shown) && (shown.listPrice !== base?.listPrice || shown.salePrice !== base?.salePrice)
    return prices && !switched && !typed ? [[connectionId, prices] as const] : []
  }))
}

export type SavedChannelOffer = ApiAnswer<'postChannelOffers'>
// One saved (variant, marketplace) offer written into the form's rows at once: when a later write of the same save
// fails, the offers already written keep their new versions, so the next try does not send a stale version (412). The
// stored Özel Fiyat choice comes with them: an own price written here must not read as one that follows the panel.
export function rowsWithSavedOffer<R extends {
  key: string;
  platformStatuses?: VariantPlatformStatus[] | null
}>(
  rows: ReadonlyArray<R>,
  rowKey: string,
  connectionId: string,
  saved: Pick<SavedChannelOffer,
  'id' | 'version' | 'listPrice' | 'salePrice' | 'currency' | 'followsPanelPrice'>
): R[] {
  return rows.map(row => row.key !== rowKey ? row : {
    ...row,
    platformStatuses: row.platformStatuses?.map(platform => platform.connectionId === connectionId
      ? { ...platform, offerId: saved.id, listPrice: saved.listPrice, salePrice: saved.salePrice, currency: saved.currency, offerVersion: saved.version, followsPanelPrice: saved.followsPanelPrice }
      : platform)
  })
}

// The product as the offers just written left it, for a form whose own re-read of it failed.
export type SavedOfferPlace = { variantId: string; connectionId: string; offer: SavedChannelOffer }
export function productWithSavedOffers<P extends { variants: Array<{ id: string; platformStatuses?: VariantPlatformStatus[] | null }> }>(product: P, saved: readonly SavedOfferPlace[]): P {
  const variants = saved.reduce((rows, { variantId, connectionId, offer }) => rowsWithSavedOffer(rows, variantId, connectionId, offer), product.variants.map(variant => ({ ...variant, key: variant.id })))
  return { ...product, variants }
}

// The Idempotency-Key of a new offer's POST, kept per (variant, marketplace) slot: a resend of the same price after a
// lost answer reuses it (the offer is created once), a different price gets a new key (the server refuses one key
// with another body). The caller forgets the slot once the server answered.
export function channelOfferPostKey(store: Map<string, { key: string; body: string }>, slot: string, body: string, freshKey: () => string) {
  const previous = store.get(slot)
  if (previous && previous.body === body) return previous.key
  const key = freshKey()
  store.set(slot, { key, body })
  return key
}

// Sends a new offer's POST under its slot's key. The slot is forgotten once the server answered it (a stored refusal is
// replayed for the same key, so the next try takes a new one) and kept while the outcome is open (answeredUnderKey).
export async function sendChannelOfferPost<T>(store: Map<string, { key: string; body: string }>, slot: string, body: string, send: (key: string) => Promise<T>): Promise<T> {
  try {
    const saved = await send(channelOfferPostKey(store, slot, body, newIdempotencyKey))
    store.delete(slot)
    return saved
  } catch (reason) {
    if (answeredUnderKey(reason)) store.delete(slot)
    throw reason
  }
}

const samePrice = (left: string, right: string) => left.trim() === right.trim() || (left.trim() !== '' && right.trim() !== '' && priceInputNumber(left) === priceInputNumber(right))

// The price table's drafts after its rows were read again (each saved offer is written into the rows at once): a
// typed cell whose stored price now equals what was typed was saved and starts clean; every other typed cell keeps
// its draft, so one failed price among many does not wipe the prices typed for the rest.
// loaded: the texts the cells held before this read. A side still holding its loaded text was not typed: it takes the
// stored price read now (review 24 Nov 2026: after a refused write the untouched side sent its old value back at the
// new version, undoing a price another user saved meanwhile). Only the sides the person typed stay theirs.
export function refreshedMatrixDrafts(
  current: Record<string,
  ChannelPricingDraft>,
  fresh: Record<string,
  ChannelPricingDraft>,
  dirtyKeys: readonly string[],
  loaded: Record<string,
  ChannelPricingDraft> = {}
): {
  drafts: Record<string,
  ChannelPricingDraft>;
  dirtyKeys: string[]
} {
  const drafts = { ...fresh }
  const stillDirty: string[] = []
  for (const key of dirtyKeys) {
    const typed = current[key]
    const stored = fresh[key]
    if (!typed || !stored) continue
    const before = loaded[key]
    const merged = before ? { listPrice: typed.listPrice === before.listPrice ? stored.listPrice : typed.listPrice, salePrice: typed.salePrice === before.salePrice ? stored.salePrice : typed.salePrice } : typed
    if (samePrice(merged.listPrice, stored.listPrice) && samePrice(merged.salePrice, stored.salePrice)) continue
    drafts[key] = merged
    stillDirty.push(key)
  }
  return { drafts, dirtyKeys: stillDirty }
}
