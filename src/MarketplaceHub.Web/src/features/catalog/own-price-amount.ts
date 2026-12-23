// Owner, 23 Dec 2026 ("Tutar Zorunlu Olsun"): Özel Fiyat is stored only with its amount. Switched on without one, the price the
// marketplace held before (often an old one) used to become its own price unseen. The server refuses a choice without an amount
// too (InventoryService.SetOfferPanelFollowAsync); switching it off asks for none.
import { channelOffer, offerFollowsPanel, priceFieldText } from './quick-price-edit'

export const ownPriceAmountMissing = "Tutar yazın ya da Özel Fiyat'ı kapatın."

type OfferedVariant = { id: string; platformStatuses?: ReadonlyArray<NonNullable<Parameters<typeof channelOffer>[0]['platformStatuses']>[number] & { isLinked?: boolean; isMatched?: boolean }> | null }

/** Toplu Düzenleme: the variant sold at the panel price there until the switch was turned on in the window, so its amount is still to be
 * typed. So does a variant linked to the store without a price record: nothing would hold the choice, the amount opens the record. */
export function ownPriceDue(variant: OfferedVariant, connectionId: string, switched: boolean | 'mixed' | undefined): boolean {
  if (switched !== true) return false
  const offer = channelOffer(variant, connectionId)
  if (offer) return offerFollowsPanel(offer)
  return Boolean(variant.platformStatuses?.some(status => status.connectionId === connectionId && (status.isLinked || status.isMatched)))
}

/** A price cell's texts: empty while its amount is due, so the price held there so far is never taken for the own price. */
export const offerPriceTexts = (variant: OfferedVariant, connectionId: string, switched: boolean | 'mixed' | undefined, shown: { listPrice: number | null; salePrice: number | null }) =>
  ownPriceDue(variant, connectionId, switched) ? { list: '', sale: '' } : { list: priceFieldText(shown.listPrice), sale: priceFieldText(shown.salePrice) }

/** The editor's Toplu Düzenle: such a cell while the switch is newly on, empty for the same reason. */
export const emptyOwnPriceCell = { list: '', sale: '', follows: true, values: { list: null, sale: null } }
export const openedOwnPriceCell = <Cell extends { follows?: boolean }>(stored: Cell | null, switchedOn: boolean) => stored?.follows === true && switchedOn ? emptyOwnPriceCell : stored

/** What a Kaydet did to the switches turned on (cells: the price cells it sent). saved: every cell sent there was written, each with the
 * choice. partial: some were refused; the number of variants that keep their own price there now, so the store is mixed until the rest go. */
export function ownPriceSwitchResults(switched: Readonly<Record<string, boolean>>, cells: readonly string[], errors: Readonly<Record<string, string>>, variants: readonly OfferedVariant[]) {
  const saved: string[] = []; const partial: Record<string, number> = {}
  for (const id of Object.keys(switched).filter(key => switched[key])) {
    const sent = cells.filter(key => key.endsWith(`|${id}`)); const written = sent.filter(key => !(`p:${key}` in errors))
    if (sent.length && written.length === sent.length) { saved.push(id); continue }
    const own = variants.filter(variant => { const offer = channelOffer(variant, id); return written.includes(`${variant.id}|${id}`) || (offer && !offerFollowsPanel(offer)) })
    if (own.length) partial[id] = own.length
  }
  return { saved, partial }
}

/** What still waits for an amount, as error keys: "p:variant|marketplace" for a cell of a switch turned on in the window without a sale
 * price, "f:marketplace" for a switch turned on where no cell waits and none is typed (no variant is sold there): it would store nothing. */
export function ownPriceAmountsDue(variants: readonly OfferedVariant[], switches: Iterable<[string, { value: boolean | 'mixed' }]>, typedSale: (key: string) => string | undefined): string[] {
  const typed = (variant: OfferedVariant, id: string) => Boolean(typedSale(`${variant.id}|${id}`)?.trim())
  return [...switches].filter(([, entry]) => entry.value === true).flatMap(([id]) => {
    const due = variants.filter(variant => ownPriceDue(variant, id, true) && !typed(variant, id))
    return due.length ? due.map(variant => `p:${variant.id}|${id}`) : variants.some(variant => typed(variant, id)) ? [] : [`f:${id}`]
  })
}
