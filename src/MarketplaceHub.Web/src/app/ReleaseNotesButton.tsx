import { useEffect, useReducer, useState } from 'react'
import { useIsHostWorkspace } from '../features/host-workspace'
import { useToastStack } from '../shared/components/toast-stack-context'
import { UiIcon } from '../shared/components/UiIcon'
import { loadWithoutReload } from '../shared/lazy-page'
import { builtReleaseDays } from '../shared/release-notes'
import { countReleases, onOpenReleaseNotes, onReleasesSeen, openReleaseNotes, unseenReleases } from '../shared/release-notes-seen'

// "Sürüm Notları" (owner, 24 Dec 2026): a button right of the bell with the number of releases not opened yet, and the window it opens.
// Only the installation's own workspace has it (owner, 30 Dec 2026): no other firm reads a note, and the server refuses it the list.
// The window's code and styles are a chunk of their own and its notes are read when it opens; only the button is in the first load.
type ReleaseNotesWindow = typeof import('./ReleaseNotesWindow').ReleaseNotesWindow
let loadedWindow: ReleaseNotesWindow | null = null
const importWindow = () => import('./ReleaseNotesWindow')
export const loadReleaseNotesWindow = (load = importWindow) => loadWithoutReload(load).then(module => { loadedWindow = module.ReleaseNotesWindow })

export function ReleaseNotesButton({ built = builtReleaseDays }: { built?: readonly string[] }) {
  const own = useIsHostWorkspace()
  const [, readAgain] = useReducer((count: number) => count + 1, 0)
  useEffect(() => onReleasesSeen(readAgain), [])
  if (!own) return null
  const unseen = unseenReleases(countReleases(built)).length
  return <div className="rv-topbar-notifications">
    <button type="button" className="rv-topbar-notification-trigger" aria-label="Sürüm Notları" title="Sürüm Notları" aria-haspopup="dialog" onClick={openReleaseNotes}>
      <UiIcon name="news" size={18} />
      {unseen > 0 && <span className="rv-topbar-notification-count" aria-label={`${unseen} yeni sürüm`}>{unseen}</span>}
    </button>
  </div>
}

/** Opens the window for the button; it stands among the pages, where the toasts are. */
export function ReleaseNotesHost({ load = loadReleaseNotesWindow, built = builtReleaseDays }: { load?: () => Promise<unknown>; built?: readonly string[] }) {
  const [open, setOpen] = useState(false)
  const stack = useToastStack()
  // An open tab of an older build may not find the chunk any more: said in words, never a reload that would drop unsaved work.
  useEffect(() => onOpenReleaseNotes(() => void load().then(() => setOpen(true), () => stack.show({
    kind: 'error', key: 'release-notes', title: 'Sürüm Notları Açılamadı', message: 'Sayfayı yenileyip yeniden deneyin.' }))), [load, stack])
  const Window = loadedWindow
  return open && Window ? <Window built={built} onClose={() => setOpen(false)} /> : null
}
