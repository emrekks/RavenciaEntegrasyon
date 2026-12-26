// Code the quick edit window downloads after it is on screen. The window asks for it when it opens and again at the press
// that needs it; named here so a test can hold one of them back.

// Varyantlara Uygula in the editor's window; null when the download fails.
export const loadDraftApply = () => import('./quick-edit-draft-apply').catch(() => null)
// The line under the fields after Uygula.
export const loadApplied = () => import('./quick-edit-applied')
