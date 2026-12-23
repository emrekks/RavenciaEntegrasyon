// Owner, 23 Dec 2026 ("Tutar Zorunlu Olsun"): Özel Fiyat is stored only with its amount. Switched on without one, the price the
// marketplace held before (often an old one) used to become its own price unseen. The server refuses a choice without an amount
// too (InventoryService.SetOfferPanelFollowAsync); switching it off asks for none.
import { channelOffer, offerFollowsPanel, priceFieldText } from './quick-price-edit'

export const ownPriceAmountMissing = "Tutar yazın ya da Özel Fiyat'ı kapatın."

type OfferedVariant = Parameters<typeof channelOffer>[0] & { id: string }

/** Toplu Düzenleme: the variant's offer followed the panel until the switch was turned on in the window, so its amount is still to be typed. */
export function ownPriceDue(variant: OfferedVariant, connectionId: string, switched: boolean | 'mixed' | undefined): boolean {
  const offer = switched === true ? channelOffer(variant, connectionId) : null
  return Boolean(offer && offerFollowsPanel(offer))
}

/** A price cell's texts: empty while its amount is due, so the price held there so far is never taken for the own price. */
export const offerPriceTexts = (variant: OfferedVariant, connectionId: string, switched: boolean | 'mixed' | undefined, shown: { listPrice: number | null; salePrice: number | null }) =>
  ownPriceDue(variant, connectionId, switched) ? { list: '', sale: '' } : { list: priceFieldText(shown.listPrice), sale: priceFieldText(shown.salePrice) }

/** The editor's Toplu Düzenle: such a cell while the switch is newly on, empty for the same reason. */
export const emptyOwnPriceCell = { list: '', sale: '', follows: true, values: { list: null, sale: null } }
export const openedOwnPriceCell = <Cell extends { follows?: boolean }>(stored: Cell | null, switchedOn: boolean) => stored?.follows === true && switchedOn ? emptyOwnPriceCell : stored

/** The switches turned on whose cells were all written: each write carried the choice with its price. */
export const ownPriceSwitchesWritten = (switched: Readonly<Record<string, boolean>>, errors: Readonly<Record<string, string>>) =>
  Object.keys(switched).filter(id => switched[id] && !Object.keys(errors).some(key => key.startsWith('p:') && key.endsWith(`|${id}`)))

/** The cells ("variant|marketplace") of the switches turned on in the window that still have no sale price typed. */
export function ownPriceCellsDue(variants: readonly OfferedVariant[], switches: Iterable<[string, { value: boolean | 'mixed' }]>, typedSale: (key: string) => string | undefined): string[] {
  return [...switches].flatMap(([connectionId, entry]) => variants
    .filter(variant => ownPriceDue(variant, connectionId, entry.value))
    .map(variant => `${variant.id}|${connectionId}`)
    .filter(key => !typedSale(key)?.trim()))
}
