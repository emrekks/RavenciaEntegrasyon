// When "Eşleştirmeyi Dene" may be pressed again on one model and marketplace, as the server's last answer said (nextAt). Kept while the
// page lives, so the mark's menu shows the wait without a request; the server holds the rule itself (ManualLookupDueAt).
const waits = new Map<string, number>()
const keyOf = (productIds: readonly string[], platformCode: string) => `${platformCode}|${[...productIds].sort().join(',')}`

export const keepLinkWait = (productIds: readonly string[], platformCode: string, nextAt: string) => { waits.set(keyOf(productIds, platformCode), Date.parse(nextAt)) }

/** After a press that could not ask: the server decides again. */
export const dropLinkWait = (productIds: readonly string[], platformCode: string) => { waits.delete(keyOf(productIds, platformCode)) }

/** Whole minutes left, rounded up; 0 when it may be pressed. */
export const linkWaitMinutes = (productIds: readonly string[], platformCode: string) =>
  Math.max(0, Math.ceil(((waits.get(keyOf(productIds, platformCode)) ?? 0) - Date.now()) / 60_000))
