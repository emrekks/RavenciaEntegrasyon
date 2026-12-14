// Tests of the quick edit window: POST /variants/price-writes (one Kaydet's price writes in one request) answered as the
// server runs it, write by write through the single requests the test already fakes (PATCH /variants/{id}/default-prices,
// PATCH /channel-offers/{id}) in the body's order; a refused panel price skips its cell's offers. So a test can keep
// asserting the single writes it always did.
type Init = RequestInit | undefined
type Single = (path: string, init?: RequestInit) => Promise<unknown>
type Cell = { variantPrice: { variantId: string; expectedVersion: number; listPrice: number; salePrice: number; reason?: string } | null; offers: Array<{ offerId: string; expectedVersion: number; command: unknown }> }

export const priceWritesPath = '/variants/price-writes'

export async function answerPriceWrites(init: Init, single: Single) {
  const { cells } = JSON.parse(String(init?.body)) as { cells: Cell[] }
  const run = async (id: string, path: string, version: number, body: unknown) => {
    try {
      await single(path, { method: 'PATCH', headers: { 'If-Match': `"v${version}"` }, body: JSON.stringify(body) })
      return { id, status: 200, code: null, message: null, version: version + 1 }
    } catch (error) {
      const failure = error as { status?: number; code?: string; message?: string }
      return { id, status: failure.status || 500, code: failure.code ?? null, message: failure.message ?? null, version: null }
    }
  }
  const answers = []
  for (const cell of cells) {
    const price = cell.variantPrice
    const panel = price ? await run(price.variantId, `/variants/${price.variantId}/default-prices`, price.expectedVersion, { listPrice: price.listPrice, salePrice: price.salePrice, reason: price.reason }) : null
    if (panel && panel.status !== 200) { answers.push({ variantPrice: panel, offers: [] }); continue }
    const offers = []
    for (const offer of cell.offers) offers.push(await run(offer.offerId, `/channel-offers/${offer.offerId}`, offer.expectedVersion, offer.command))
    answers.push({ variantPrice: panel, offers })
  }
  return { cells: answers }
}
