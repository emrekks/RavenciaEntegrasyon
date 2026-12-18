// The notes of a waiting build (scripts/release-notes.mjs writes them): the build puts the ids it knew into the bundle, the server's
// /release-notes.json (sent with no-store, like the shell) holds the notes of the build it runs now. The notes this page did not know
// are what the waiting build brings; a build that brings none shows the newest notes of the list instead, so the card is never empty
// while the list has anything (owner, 18 Dec 2026).

import { fetchReleaseNotes } from './api/client'

declare const __RV_RELEASE_NOTE_IDS__: readonly string[] | undefined

export type ReleaseNote = { id: string; date: string; lines: string[] }

/** The notes this build was built with; empty under the test runner, which has no build. */
export const knownReleaseNoteIds: readonly string[] = typeof __RV_RELEASE_NOTE_IDS__ === 'undefined' ? [] : __RV_RELEASE_NOTE_IDS__

/** The most notes the "Son Değişiklikler" fallback shows. */
export const latestReleaseNotesShown = 4

const isNote = (value: unknown): value is ReleaseNote => {
  if (!value || typeof value !== 'object') return false
  const note = value as Partial<ReleaseNote>
  return typeof note.id === 'string' && typeof note.date === 'string' && Array.isArray(note.lines) && note.lines.every(line => typeof line === 'string')
}

/** The server's notes, newest first; an empty list whenever they could not be read (never an error). */
async function readServerNotes(): Promise<ReleaseNote[]> {
  try {
    const response = await fetchReleaseNotes()
    if (!response.ok) return []
    const list: unknown = await response.json()
    if (!Array.isArray(list)) return []
    return list.filter(isNote).sort((a, b) => b.date.localeCompare(a.date) || b.id.localeCompare(a.id))
  } catch {
    return []
  }
}

export type CardNotes = { label: 'Bu sürümde' | 'Son Değişiklikler'; lines: string[] }

/**
 * What the card lists: the notes this page did not know ("Bu sürümde"); when there are none, the newest notes of the server's list
 * ("Son Değişiklikler": those of the newest date, at most latestReleaseNotesShown notes). No list, or one that cannot be read: no lines.
 */
export async function readCardNotes(known: readonly string[] = knownReleaseNoteIds): Promise<CardNotes> {
  const all = await readServerNotes()
  const seen = new Set(known)
  const fresh = all.filter(note => !seen.has(note.id))
  if (fresh.length) return { label: 'Bu sürümde', lines: fresh.flatMap(note => note.lines) }
  const newest = all.filter(note => note.date === all[0]?.date).slice(0, latestReleaseNotesShown)
  return { label: 'Son Değişiklikler', lines: newest.flatMap(note => note.lines) }
}
