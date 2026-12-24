// Which releases of the panel this person has opened in Sürüm Notları. A release is one day's notes; it counts as unseen while it holds
// more notes than when it was last opened, so a day that grew with a later deploy shows its dot again. Kept in the browser per tenant
// and user. In the first load (the top bar's badge), so it stays small and reads nothing from the server.
import { readStoredItem, writeStoredItem } from './local-storage'
import { scopedStorageKey } from './storage-scope'

/** How many notes each release (yyyy-mm-dd) holds. */
export type ReleaseCounts = Record<string, number>

// Days older than the oldest one kept count as seen.
const keptDays = 60
const seenEvent = 'rv-release-notes-seen'
const openEvent = 'rv-release-notes-open'

export function countReleases(ids: readonly string[]) {
  const counts: ReleaseCounts = {}
  for (const id of ids) counts[id.slice(0, 10)] = (counts[id.slice(0, 10)] ?? 0) + 1
  return counts
}

function readSeen(): ReleaseCounts {
  try {
    const seen: unknown = JSON.parse(readStoredItem(scopedStorageKey('rv-release-notes-seen')) ?? '')
    return seen && typeof seen === 'object' ? seen as ReleaseCounts : {}
  } catch { return {} }
}

/** The releases not opened yet, newest first; for a person who never opened the window only the newest one. */
export function unseenReleases(counts: ReleaseCounts) {
  const days = Object.keys(counts).sort().reverse()
  const seen = readSeen()
  const oldest = Object.keys(seen).sort()[0]
  return oldest ? days.filter(day => day >= oldest && counts[day] > (seen[day] ?? 0)) : days.slice(0, 1)
}

/** Marks the given releases as opened. */
export function markReleasesSeen(days: readonly string[], counts: ReleaseCounts) {
  const unseen = unseenReleases(counts)
  if (!days.some(day => unseen.includes(day))) return
  const before = readSeen()
  const seen = Object.keys({ ...before, ...counts }).sort().flatMap(day => {
    // One still unseen keeps the count it was last opened with, if it ever was.
    const count = days.includes(day) || !unseen.includes(day) ? counts[day] ?? before[day] : before[day]
    return count ? [[day, count]] : []
  })
  writeStoredItem(scopedStorageKey('rv-release-notes-seen'), JSON.stringify(Object.fromEntries(seen.slice(-keptDays))))
  window.dispatchEvent(new Event(seenEvent))
}

export const openReleaseNotes = () => { window.dispatchEvent(new Event(openEvent)) }

const listen = (name: string) => (heard: () => void) => {
  window.addEventListener(name, heard)
  return () => window.removeEventListener(name, heard)
}
export const onReleasesSeen = listen(seenEvent)
export const onOpenReleaseNotes = listen(openEvent)
