// The send's check (POST /products/publication-readiness) in tests that are about something else: every asked card can go on every
// asked store. A card without an answer is "Durum Okunamadı" (publication-server-readiness.ts), so an empty list is no neutral answer.
export function everyCardReady(init?: { body?: unknown }) {
  const { productIds, connectionIds } = JSON.parse(String(init?.body ?? '{}')) as { productIds?: string[]; connectionIds?: string[] }
  const asked: Array<string | null> = productIds?.length ? productIds : [null]
  return { items: (connectionIds ?? []).flatMap(connectionId => asked.map(productId => ({ productId, connectionId, state: 'READY', gaps: [] }))) }
}

/** The bulk check's run with a send that takes every card. */
export const readyRun = (connectionIds: readonly string[]) => ({
  missingLists: new Map<string, unknown>(),
  server: async (productId: string) => connectionIds.map(connectionId => ({ productId, connectionId, state: 'READY', gaps: [] }))
})
