import type { FollowedJob } from '../../../shared/job-outcome'
import { scopedStorageKey } from '../../../shared/storage-scope'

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

// The lookups of "Eşleştirmeyi Dene" that have not ended, kept in this tab's sessionStorage: the mark shows them, also after a reload, when
// use-sale-intent takes up the following again (Çalışanlar's running-sends lists marketplace sends only, never a lookup).
type LinkStore = { connectionId: string; displayName: string; variantIds: string[] }
/** lost: the variants asked about because the marketplace no longer found them (what a Geri Al gives back); lostJobs: their jobs. */
export type LinkSearch = { productIds: string[]; platformCode: string; model: string; jobs: FollowedJob[]; lost: LinkStore[]; lostJobs: string[] }

const storage = 'rv-link-searches'
const listeners = new Set<() => void>()
const followed = new Set<string>()
let read: { raw: string | null; list: LinkSearch[] } = { raw: null, list: [] }

function searches() {
  try {
    const raw = sessionStorage.getItem(scopedStorageKey(storage))
    if (raw !== read.raw) read = { raw, list: raw ? JSON.parse(raw) as LinkSearch[] : [] }
    return read.list
  } catch { return [] }
}

function write(list: LinkSearch[]) {
  try { sessionStorage.setItem(scopedStorageKey(storage), JSON.stringify(list)) } catch { /* only the mark's sign is lost */ }
  for (const listener of listeners) listener()
}

const isOther = (search: LinkSearch) => (item: LinkSearch) => item.jobs[0].jobId !== search.jobs[0].jobId

/** Shows the search on its mark; this page follows it from now on. */
export function startLinkSearch(search: LinkSearch) {
  followed.add(search.jobs[0].jobId)
  write([...searches().filter(isOther(search)), search])
}

export const endLinkSearch = (search: LinkSearch) => write(searches().filter(isOther(search)))

/** A search a reload left without its follower. */
export const leftLinkSearch = () => searches().find(search => !followed.has(search.jobs[0].jobId))

export const isLinkSearched = (productIds: readonly string[], platformCode: string) =>
  searches().some(search => search.platformCode === platformCode && search.productIds.some(id => productIds.includes(id)))

export const subscribeLinkSearches = (listener: () => void) => { listeners.add(listener); return () => { listeners.delete(listener) } }
