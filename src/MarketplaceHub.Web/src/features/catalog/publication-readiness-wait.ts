import { useCallback, useEffect, useState } from 'react'
import { PublicationReadinessSourceError } from './publication-readiness-error'

// A category mapping save queues a reference job that fetches the mapped category's attribute list from the marketplace (Trendyol,
// N11, Pazarama, Hepsiburada; PttAVM and Shopify have none). The recheck that follows the save runs before that list is stored and
// the API answers 422 REFERENCE_SNAPSHOT_UNAVAILABLE: right after a save of this panel that means "being fetched", not a failure.
// The panel knows a save just happened from the mapping dialog's own onSaved (useFreshMappingSave); without one, the same code keeps
// its old meaning (the failure text). It checks again every 3 s for up to 90 s (the read job took 6 s on live).
export const READINESS_WAIT_POLL_MS = 3_000
export const READINESS_WAIT_LIMIT_MS = 90_000

const ATTRIBUTE_LIST_SOURCE = /kategori özellik listesi$/

// The failed recheck is the mapped category's attribute list not being there yet (and nothing else).
export function isAttributeListFetching(error: unknown): boolean {
  return error instanceof PublicationReadinessSourceError && error.apiCode === 'REFERENCE_SNAPSHOT_UNAVAILABLE' && ATTRIBUTE_LIST_SOURCE.test(error.source)
}

export const attributeListFetchingText = (platformName: string) => `${platformName} kategori özellikleri alınıyor…`
// After the limit the failure text of today stands, with how to retry.
export const attributeListWaitedOutNote = 'Liste hâlâ hazır değil; biraz sonra bu eksiğe basarak yeniden kontrol edin.'

// "A save of the category mapping happened in the last 90 s": opens at saved(), closes by itself.
export function useFreshMappingSave() {
  const [savedAt, setSavedAt] = useState<number | null>(null)
  const [open, setOpen] = useState(false)
  useEffect(() => {
    if (savedAt === null) return undefined
    setOpen(true)
    const timer = window.setTimeout(() => setOpen(false), READINESS_WAIT_LIMIT_MS)
    return () => window.clearTimeout(timer)
  }, [savedAt])
  const saved = useCallback(() => setSavedAt(Date.now()), [])
  return { open, saved }
}
