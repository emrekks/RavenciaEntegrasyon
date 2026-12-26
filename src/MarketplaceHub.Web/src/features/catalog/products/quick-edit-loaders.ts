// Code the quick edit window downloads after it is on screen. The window asks for it when it opens and again at the press
// that needs it; named here so a test can hold one of them back.
import { loadWithoutReload } from '../../../shared/lazy-page'

// Varyantlara Uygula in the editor's window; null when the download fails. A failure of THIS download never reloads the page, at
// the opening or at the press, even after a new release: the editor behind the window holds unsaved work, and the press says what
// to do. The window's other downloads are not held so: after a new release one of them can still ask for the reload.
export const loadDraftApply = () => loadWithoutReload(() => import('./quick-edit-draft-apply')).catch(() => null)
// The line under the fields after Uygula.
export const loadApplied = () => import('./quick-edit-applied')
