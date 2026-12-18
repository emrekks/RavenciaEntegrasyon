// The notes of a waiting build (scripts/release-notes.mjs writes them): the build puts the ids it knew into the bundle, the server's
// /release-notes.json (sent with no-store, like the shell) holds the notes of the build it runs now. The notes this page did not know
// are what the waiting build brings.

import { fetchReleaseNotes } from './api/client'

declare const __RV_RELEASE_NOTE_IDS__: readonly string[] | undefined

export type ReleaseNote = { id: string; date: string; lines: string[] }

/** The notes this build was built with; empty under the test runner, which has no build. */
export const knownReleaseNoteIds: readonly string[] = typeof __RV_RELEASE_NOTE_IDS__ === 'undefined' ? [] : __RV_RELEASE_NOTE_IDS__

const isNote = (value: unknown): value is ReleaseNote => {
  if (!value || typeof value !== 'object') return false
  const note = value as Partial<ReleaseNote>
  return typeof note.id === 'string' && typeof note.date === 'string' && Array.isArray(note.lines) && note.lines.every(line => typeof line === 'string')
}

/** The server's notes this page did not know, newest first; an empty list whenever they could not be read (never an error). */
export async function readNewReleaseNotes(known: readonly string[] = knownReleaseNoteIds): Promise<ReleaseNote[]> {
  try {
    const response = await fetchReleaseNotes()
    if (!response.ok) return []
    const list: unknown = await response.json()
    if (!Array.isArray(list)) return []
    const seen = new Set(known)
    return list.filter(isNote).filter(note => !seen.has(note.id))
  } catch {
    return []
  }
}
