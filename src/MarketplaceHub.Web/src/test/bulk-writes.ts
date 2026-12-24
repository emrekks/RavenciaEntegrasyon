// Tests of the quick edit window: POST /variants/bulk-writes (one Kaydet's stock and price writes in one request) answered as
// the server runs it, write by write through the single requests the test already fakes (PUT /inventory/{id}/on-hand,
// PATCH /variants/{id}/default-prices, PATCH /channel-offers/{id}): the stock rows first, then the panel prices and offers in
// the body's order; a refused panel price skips its row's offers. So a test can keep asserting the single writes it always did.
type Init = RequestInit | undefined
type Single = (path: string, init?: RequestInit) => Promise<unknown>
type Row = {
  variantId: string
  panelPrice?: { expectedVersion: number; listPrice: number; salePrice: number } | null
  stock?: { onHand: number; expectedOnHand: number; relative?: boolean } | null
  offers?: Array<{ offerId: string; expectedVersion: number; command: unknown }>
}

export const bulkWritesPath = '/variants/bulk-writes'

export async function answerBulkWrites(init: Init, single: Single) {
  const { reason, rows } = JSON.parse(String(init?.body)) as { reason?: string; rows: Row[] }
  const run = async (id: string, path: string, method: string, version: number | null, body: unknown) => {
    try {
      await single(path, { method, headers: version == null ? {} : { 'If-Match': `"v${version}"` }, body: JSON.stringify(body) })
      return { id, status: 200, code: null, message: null, version: (version ?? 0) + 1 }
    } catch (error) {
      const failure = error as { status?: number; code?: string; message?: string }
      return { id, status: failure.status || 500, code: failure.code ?? null, message: failure.message ?? null, version: null }
    }
  }
  const stock = new Map<number, Awaited<ReturnType<typeof run>>>()
  for (const [index, row] of rows.entries())
    if (row.stock) stock.set(index, await run(row.variantId, `/inventory/${row.variantId}/on-hand`, 'PUT', null, { onHand: row.stock.onHand, expectedOnHand: row.stock.expectedOnHand, relative: row.stock.relative, reason, sourceEventId: `bulk-${index}` }))
  const answers = []
  for (const [index, row] of rows.entries()) {
    const price = row.panelPrice
    const panel = price ? await run(row.variantId, `/variants/${row.variantId}/default-prices`, 'PATCH', price.expectedVersion, { listPrice: price.listPrice, salePrice: price.salePrice, reason }) : null
    if (panel && panel.status !== 200) { answers.push({ variantId: row.variantId, panelPrice: panel, stock: stock.get(index) ?? null, offers: [] }); continue }
    const offers = []
    for (const offer of row.offers ?? []) offers.push(await run(offer.offerId, `/channel-offers/${offer.offerId}`, 'PATCH', offer.expectedVersion, offer.command))
    answers.push({ variantId: row.variantId, panelPrice: panel, stock: stock.get(index) ?? null, offers })
  }
  return { rows: answers }
}
