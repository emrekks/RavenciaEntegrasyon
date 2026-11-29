// The one line under "Pazaryerlerine Özel Fiyat" in Fiyat, Stok ve Vergi: who sells at an own price, who at the main price.
export function channelPricingSummary(cards: ReadonlyArray<{ name: string; connection: { id: string } }>, channelPricing: Readonly<Record<string, unknown>>) {
  const custom = cards.filter(card => card.connection.id in channelPricing)
  if (!custom.length) return 'Tüm pazaryerleri ana fiyatla satılır.'
  if (custom.length === cards.length) return `Tüm pazaryerleri özel fiyatla satılır (${cards.length}).`
  const rest = cards.length - custom.length
  return `Özel fiyat: ${custom.map(card => card.name).join(', ')} · ${rest} pazaryeri ana fiyatla.`
}
