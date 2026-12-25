// Owner, 23 Dec 2026 ("Tutar Zorunlu Olsun"): Özel Fiyat is stored only with its amount. Switched on without one, the price the
// marketplace held before (often an old one) used to become its own price unseen. The server refuses a choice without an amount
// too (InventoryService.SetOfferPanelFollowAsync); switching it off asks for none.
import { channelOffer, offerFollowsPanel, priceFieldText } from './quick-price-edit'
import { formatMoney } from '../../shared/format-money'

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

/** The own price the product file left waiting while the offer's Özel Fiyat is off (owner, 24 Dec 2026): the panel price goes until it is
 * turned on, and turning it on puts this price in the box. Null where none waits. */
export function waitingOwnPrice(variant: Pick<OfferedVariant, 'platformStatuses'>, connectionId: string): { listPrice: number; salePrice: number } | null {
  const offer = channelOffer(variant, connectionId)
  if (!offer || !offerFollowsPanel(offer) || !offer.ownSalePrice || offer.ownSalePrice <= 0) return null
  return { listPrice: offer.ownListPrice ?? offer.ownSalePrice, salePrice: offer.ownSalePrice }
}
export function waitingOwnPriceTexts(variant: Pick<OfferedVariant, 'platformStatuses'>, connectionId: string): { list: string; sale: string } | null {
  const price = waitingOwnPrice(variant, connectionId)
  return price && { list: priceFieldText(price.listPrice), sale: priceFieldText(price.salePrice) }
}

/** Toplu Düzenleme's switch turned on: the waiting prices by their cell ("variant|marketplace"), which stand there as typed. */
export const waitingPriceCells = (items: ReadonlyArray<{ variant: OfferedVariant }>, connectionId: string) =>
  items.flatMap(({ variant }) => { const own = waitingOwnPriceTexts(variant, connectionId); return own ? [[`${variant.id}|${connectionId}`, own] as const] : [] })

/** The editor's Toplu Düzenle, whose switches are drafts of the window: only a switch that differs from the editor's is kept. */
export function flippedSwitch(switches: Record<string, boolean>, channel: { connectionId: string; custom: boolean }): Record<string, boolean> {
  const { [channel.connectionId]: drafted, ...rest } = switches
  const flipped = !(drafted ?? channel.custom)
  return flipped === channel.custom ? rest : { ...rest, [channel.connectionId]: flipped }
}
/** Its cells after the flip (switches: before it): on, the waiting prices stand there as typed; off, the marketplace's cells go. */
export function switchedChannelCells<Cell extends { list: string; sale: string }>(cells: Record<string, Cell | { list: string; sale: string }>, channel: { connectionId: string; custom: boolean }, switches: Readonly<Record<string, boolean>>,
  rows: ReadonlyArray<{ key: string }>, stored: (rowKey: string, connectionId: string) => { own?: { list: string; sale: string } | null } | null) {
  const id = channel.connectionId
  if (switches[id] ?? channel.custom) return Object.fromEntries(Object.entries(cells).filter(([key]) => !key.endsWith(`|${id}`)))
  if (channel.custom) return cells
  return { ...cells, ...Object.fromEntries(rows.flatMap(row => { const own = stored(row.key, id)?.own; return own ? [[`${row.key}|${id}`, own]] : [] })) }
}

/** The editor's switch turned on: the waiting prices, as the marketplace's one price when every variant sold there has the same, else each
 * for its own variant (by row key). */
export function openedOwnPrices(rows: ReadonlyArray<Pick<OfferedVariant, 'platformStatuses'> & { key: string }>, connectionId: string) {
  const offered = rows.filter(row => channelOffer(row, connectionId))
  const waiting = offered.flatMap(row => { const price = waitingOwnPrice(row, connectionId); return price ? [{ key: row.key, price }] : [] })
  const first = waiting[0]?.price
  if (first && waiting.length === offered.length && waiting.every(item => item.price.salePrice === first.salePrice && item.price.listPrice === first.listPrice))
    return { card: { listPrice: priceFieldText(first.listPrice), salePrice: priceFieldText(first.salePrice) }, variants: {} }
  return { card: null, variants: Object.fromEntries(waiting.map(item => [`${item.key}:${connectionId}`, item.price])) }
}

type StagedPrices = Readonly<Record<string, { listPrice: number; salePrice: number }>>
type StagedRow = Pick<OfferedVariant, 'platformStatuses'> & { key: string; sku: string; options: Readonly<Record<string, string>> }
/** Pazaryerlerine Özel Fiyat: the variants the marketplace's one price does not reach, because a price of their own waits for Kaydet. */
export const rowsWithoutStagedPrice = <Row extends { key: string }>(rows: readonly Row[], staged: StagedPrices, connectionId: string) => rows.filter(row => !staged[`${row.key}:${connectionId}`])

const keptPricesNamed = 4
/** What the window says under a marketplace whose variants open with the prices the product file left waiting (openedOwnPrices), which its
 * two boxes do not show: which variants, and that these prices go. Null where none waits; a price typed over one is no longer named. */
export function keptPricesNote(rows: readonly StagedRow[], staged: StagedPrices, connectionId: string): string | null {
  const kept = rows.flatMap(row => {
    const waiting = waitingOwnPrice(row, connectionId); const price = staged[`${row.key}:${connectionId}`]
    return waiting && price && price.salePrice === waiting.salePrice && price.listPrice === waiting.listPrice ? [{ row, price }] : []
  })
  if (!kept.length) return null
  // A variant is named by the options that tell the rows apart ("S"), else by its stock code.
  const telling = [...new Set(rows.flatMap(row => Object.keys(row.options)))].filter(name => new Set(rows.map(row => row.options[name])).size > 1)
  const named = kept.slice(0, keptPricesNamed).map(({ row, price }) => `${telling.map(name => row.options[name]).filter(Boolean).join(' / ') || row.sku} ${formatMoney(price.salePrice)}`)
  const more = kept.length > keptPricesNamed ? ` +${kept.length - keptPricesNamed}` : ''
  const where = kept.length === rows.length ? `${rows.length} varyantın hepsinde` : `${rows.length} varyanttan ${kept.length} tanesinde`
  return `${where} dosyadan saklanan fiyat var: ${named.join('; ')}${more}. Kaydedince ${kept.length === 1 ? 'o fiyat' : 'bu fiyatlar'} gider; değiştirmek için Toplu Düzenle’yi aç.`
}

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
