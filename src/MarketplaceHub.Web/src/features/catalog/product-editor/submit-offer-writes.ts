// The marketplace prices of a save, after the pictures and the stock (WEB-SAYFALAR-10): the "Özel Fiyat" choice switched
// on a marketplace, and every (variant, marketplace) offer price, a few at a time.
import { ApiRequestError, hubApi } from '../../../shared/api'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { mapWithConcurrency, mediaSaveProgressMessage } from './product-media-save'
import { editorOfferPriceReason, platformUpdateWritesOffers } from './platform-update-fields'
import { channelTakesListPrice, editorChannelOfferPrices, editorOfferUnchanged, offerHasSalePrice, panelFollowChoiceVariantIds, unpricedOfferWarning } from '../quick-price-edit'
import { VAT_RATE_REQUIRED_MESSAGE } from '../product-editor-state'
import { channelOfferWriteConcurrency } from './editor-helpers'
import { parseEditorNumber } from './editor-number'
import { channelFieldKey, fieldUntouched, readCountField, readMoneyField } from './seeded-fields'
import { rowsBySku, skuKey } from './submit-media-step'
import type { ChannelPricingDraft, StagedOfferPrices } from './marketplace-channel-pricing'
import type { Product } from '../shared'
import type { ProductUpdateRequest, VariantDraft } from './editor-types'
import type { EditorForm } from './editor-form'
import { messageOf } from '../../../shared/message-of'

type Connection = { id: string; platformCode: string }

// A marketplace switched back to the panel price stores that choice on the card's offers there, without a price (nothing goes to
// the marketplace). One switched to "Özel Fiyat" stores it with its amount, in the offer write itself (runOfferWrites): the choice
// alone would make the old stored price the marketplace's own (owner, 23 Dec 2026). Returns the marketplaces with their own price now.
// unwritten: the marketplaces whose own price this save does not write (a draft, an update that sends no price there); one
// switched on there stays off on the server.
export async function runPanelFollowChoiceWrites(input: {
  connections: Connection[]
  channelPricing: Record<string, ChannelPricingDraft>
  initialCustomChannelIds: ReadonlySet<string>
  rows: VariantDraft[]
  unwritten?: ReadonlySet<string>
}) {
  const { channelPricing, initialCustomChannelIds: before } = input
  const held = (connectionId: string) => connectionId in channelPricing && !before.has(connectionId) && Boolean(input.unwritten?.has(connectionId))
  const switchedOff = input.connections.map(connection => connection.id).filter(connectionId => before.has(connectionId) && !(connectionId in channelPricing))
  for (const connectionId of switchedOff) {
    const variantIds = panelFollowChoiceVariantIds(input.rows.map(row => ({ id: row.key, platformStatuses: row.platformStatuses })), connectionId, true)
    if (variantIds.length) await hubApi('/channel-offers/panel-price-follow', { method: 'PUT', body: JSON.stringify({ connectionId, variantIds, followsPanelPrice: true }) })
  }
  return new Set(Object.keys(channelPricing).filter(connectionId => !held(connectionId)))
}

// "Platformlarda Güncelle" writes a store's prices only when its send carries a price or the stock: a pick of the
// pictures alone writes none (live 10 Nov 2026, MZ052BOD).
export function offerConnectionIdsFor(platformUpdate: ProductUpdateRequest | null, targetConnectionIds: string[], connections: Connection[]) {
  return platformUpdate
    ? targetConnectionIds.filter(connectionId => platformUpdateWritesOffers(connections.find(item => item.id === connectionId)?.platformCode ?? '', platformUpdate.fields))
    : targetConnectionIds
}

// The marketplaces an own price was typed for in this form (Pazaryerlerine Özel Fiyat, or a variant's price there from Toplu
// Düzenle). Kaydet and Ürünü Oluştur write them, whatever they send (L41-1: Kaydet said saved and dropped them). A platform update
// writes only the prices its send carries (offerConnectionIdsFor); what else was typed stays in the form and is named.
export function typedOwnPriceConnectionIds(input: Pick<OfferWritesInput, 'connections' | 'channelPricing' | 'variantChannelPricing' | 'channelPriceEdited'>): string[] {
  const staged = Object.keys(input.variantChannelPricing)
  return input.connections.map(connection => connection.id).filter(id => (id in input.channelPricing && input.channelPriceEdited(id)) || staged.some(key => key.endsWith(`:${id}`)))
}
export const DRAFT_KEEPS_NO_OWN_PRICE = 'Pazaryerlerine Özel Fiyat kaydedilmedi: taslak üründe pazaryeri fiyatı tutulmaz. Ürünü Kaydet ile satışa açarken fiyatı yazın.'

export const updateKeepsOwnPriceText = (names: string[]) =>
  `${names.join(', ')}: yazdığınız özel fiyat kaydedilmedi, çünkü bu güncelleme oraya fiyat göndermiyor. Fiyat formda duruyor; saklamak için Kaydet’e basın.`


export type OfferWritesInput = {
  product: Product
  rows: VariantDraft[]
  connectionIds: string[]
  // The marketplaces this save does not send to, written only because an own price was typed for them: only those prices go.
  typedOnly?: ReadonlySet<string>
  connections: Connection[]
  form: Pick<EditorForm, 'currency' | 'vatRate' | 'vatIncluded' | 'safetyStock'>
  platformUpdate: ProductUpdateRequest | null
  channelPricing: Record<string, ChannelPricingDraft>
  variantChannelPricing: Record<string, StagedOfferPrices>
  channelPriceDraft: (connectionId: string) => ChannelPricingDraft
  channelPriceEdited: (connectionId: string) => boolean
  // The marketplace's Özel Fiyat switch is as the editor opened it, on (each variant keeps its stored choice there).
  choiceUntouched?: (connectionId: string) => boolean
  connectionPlatformName: (connectionId: string) => string
  showProgress: (message: string) => void
}

// D-2 (scan 25 Nov 2026): an offer keeps its own safety stock unless the card's Güvenlik Stoğu box was changed; the box
// opens with the first variant's value, which used to be written to every offer of the card. A new offer takes the box.
export function offerSafetyStock(formSafetyStock: string, offerSafetyStock: number | null | undefined): number {
  if (offerSafetyStock != null && fieldUntouched('safetyStock', formSafetyStock)) return offerSafetyStock
  return readCountField('safetyStock', formSafetyStock || 0)
}

export const offerChangedMeanwhileMessage = (sku: string, platformName: string) => `${sku}: ${platformName} fiyatı bu form açıkken başka bir işlemle değişti; fiyat yazılmadı. Sayfayı yenileyip tekrar deneyin.`

// One offer write the server refused (or that could not be made): the save goes on with the other marketplaces.
// conflict: the offer changed meanwhile (409/412); the refill then shows the server's new price instead of the typed one,
// so the next Kaydet cannot pass the version check unnoticed.
export type OfferWriteFailure = { sku: string; connectionId: string; message: string; conflict: boolean }

// The marketplaces whose typed card survives the refill: only those refused for another reason (500, network). One with
// a changed-meanwhile offer anywhere refills from the server.
export function connectionsKeepingTypedPrice(failures: readonly OfferWriteFailure[]): string[] {
  const conflicted = new Set(failures.filter(failure => failure.conflict).map(failure => failure.connectionId))
  return [...new Set(failures.filter(failure => !conflicted.has(failure.connectionId)).map(failure => failure.connectionId))]
}

// The marketplaces whose price could not be written are not sent: each is named with what stopped it (A-6, scan 25 Nov
// 2026). The others are written and sent as usual.
export function offerWriteFailureWarnings(failures: readonly OfferWriteFailure[], platformName: (connectionId: string) => string, typedOnly?: ReadonlySet<string>): string[] {
  const byConnection = new Map<string, string[]>()
  for (const failure of failures) byConnection.set(failure.connectionId, [...(byConnection.get(failure.connectionId) ?? []), failure.message])
  return [...byConnection].map(([connectionId, messages]) => {
    const name = platformName(connectionId)
    return `${name}: ${typedOnly?.has(connectionId) ? 'özel fiyat kaydedilemedi.' : 'fiyat yazılamadığı için bu platforma gönderilmedi.'} ${[...new Set(messages)].join(' ')}`
  })
}

// The send targets left once the marketplaces whose price write failed are taken out.
export function connectionsWithWrittenOffers(connectionIds: readonly string[], failures: readonly OfferWriteFailure[]): string[] {
  const failed = new Set(failures.map(failure => failure.connectionId))
  return connectionIds.filter(connectionId => !failed.has(connectionId))
}

// Every (variant, store) price is its own row, so they are written a few at a time instead of one by one. A refused
// write does not stop the others: each failure is returned with its marketplace (A-6). Returns the warning for the
// variants left without a price, if any.
export async function runOfferWrites(input: OfferWritesInput): Promise<{ unpricedWarning: string | null; failures: OfferWriteFailure[] }> {
  const { product, connections, form, platformUpdate, channelPricing } = input
  const bySku = rowsBySku(input.rows)
  const offerWrites = product.variants.flatMap(variant => {
    const row = bySku.get(skuKey(variant.sku))
    const typedHere = (connectionId: string) => (connectionId in channelPricing && input.channelPriceEdited(connectionId)) || Boolean(row && input.variantChannelPricing[`${row.key}:${connectionId}`])
    return row ? input.connectionIds.filter(connectionId => !input.typedOnly?.has(connectionId) || typedHere(connectionId)).map(connectionId => ({ variant, row, connectionId })) : []
  })
  let offersWritten = 0
  const failures: OfferWriteFailure[] = []
  const unpricedOfferSkus = new Set<string>()
  await mapWithConcurrency(offerWrites, channelOfferWriteConcurrency, async ({ variant, row, connectionId }) => {
    const pricing = input.channelPriceDraft(connectionId)
    const platform = row.platformStatuses?.find(item => item.connectionId === connectionId)
    const variantPricing = input.variantChannelPricing[`${row.key}:${connectionId}`]
    // A marketplace that follows the panel takes this variant's own panel price; the card price is only the price
    // of a marketplace switched to "Özel Fiyat".
    const takesListPrice = channelTakesListPrice(connections.find(item => item.id === connectionId)?.platformCode ?? platform?.platformCode)
    const offerPrices = editorChannelOfferPrices({
      custom: connectionId in channelPricing,
      panel: { listPrice: row.listPrice, salePrice: row.salePrice },
      card: { listPrice: readMoneyField(channelFieldKey(connectionId, 'listPrice'), pricing.listPrice), salePrice: readMoneyField(channelFieldKey(connectionId, 'salePrice'), pricing.salePrice) },
      cardEdited: input.channelPriceEdited(connectionId),
      variantPrice: variantPricing ? { listPrice: variantPricing.listPrice, salePrice: variantPricing.salePrice } : null,
      offer: platform,
      choiceUntouched: input.choiceUntouched?.(connectionId) ?? false,
      takesListPrice
    })
    // A variant without a panel price (0 or empty in the variant table, often a colour imported without one) has
    // no price to write: the server refuses a sale price of zero, and one such row used to stop the whole save
    // after the card was written (owner 7.11.2026, MZ052BOD: "Satış fiyatı sıfırdan büyük olmalıdır").
    if (!offerHasSalePrice(offerPrices)) { unpricedOfferSkus.add(row.sku); return }
    const offerCommand = {
      connectionId,
      variantId: variant.id,
      listPrice: offerPrices.listPrice,
      salePrice: offerPrices.salePrice,
      followsPanelPrice: offerPrices.followsPanelPrice,
      currency: platform?.currency ?? form.currency ?? 'TRY',
      // The form's rate, else the one the row holds, else unknown (null): never a guessed 0.
      vatRate: form.vatRate.trim() ? parseEditorNumber(form.vatRate) : platform?.vatRate ?? null,
      // KDV Dahil mi of a card without a rate is only the box's opening value: a row keeps its own, or its price would turn from KDV hariç to dahil.
      vatInclusion: (!form.vatRate.trim() && platform?.vatInclusion) || form.vatIncluded || platform?.vatInclusion || 'INCLUDED',
      roundingMode: platform?.roundingMode ?? 'HALF_EVEN',
      safetyStock: offerSafetyStock(form.safetyStock, platform?.safetyStock),
      status: platform?.offerStatus || 'ACTIVE',
      reason: editorOfferPriceReason(platformUpdate)
    }
    // An offer the variant already has is written at the version this form loaded (PATCH + If-Match), so a price
    // changed meanwhile elsewhere is refused instead of overwritten; one the write would leave as it is is skipped.
    // POST only creates: the server refuses it over an offer this form did not know of.
    try {
      if (platform?.offerId) {
        if (platform.offerVersion == null) throw new Error(`${row.sku}: platform fiyat sürümü eksik; fiyat güncellenmedi.`)
        if (!editorOfferUnchanged(platform, offerCommand, takesListPrice)) await hubApi(`/channel-offers/${platform.offerId}`, { method: 'PATCH', headers: { 'If-Match': `"v${platform.offerVersion}"` }, body: JSON.stringify(offerCommand) })
      } else {
        // A first offer needs the card's KDV Oranı: with it empty the price waits and the result says so.
        if (offerCommand.vatRate === null) throw new Error(VAT_RATE_REQUIRED_MESSAGE)
        await hubApi('/channel-offers', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify(offerCommand) })
      }
    } catch (reason) {
      const said = messageOf(reason, 'Fiyat yazılamadı.')
      const conflict = reason instanceof ApiRequestError && (reason.status === 409 || reason.status === 412)
      const message = conflict
        ? offerChangedMeanwhileMessage(row.sku, input.connectionPlatformName(connectionId))
        : said.startsWith(`${row.sku}:`) ? said : `${row.sku}: ${said}`
      failures.push({ sku: row.sku, connectionId, message, conflict })
      return
    }
    offersWritten++
    if (offerWrites.length > channelOfferWriteConcurrency) input.showProgress(mediaSaveProgressMessage('prices', offersWritten, offerWrites.length))
  })
  return { unpricedWarning: unpricedOfferWarning(unpricedOfferSkus), failures }
}
