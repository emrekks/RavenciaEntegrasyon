// What the Pazaryerlerine Özel Fiyat window says of the prices waiting per variant; its own file, so only that window loads it.
import { formatMoney } from '../../../shared/format-money'
import { waitingOwnPrice, type OfferedVariant } from '../own-price-amount'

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
  return `${where} ürün dosyasına yazdığın fiyat duruyor: ${named.join('; ')}${more}. Kaydedince ${kept.length === 1 ? 'bu varyantta o fiyat' : 'bu varyantlarda o fiyatlar'} geçerli olur; değiştirmek için Toplu Düzenle’yi aç.`
}
