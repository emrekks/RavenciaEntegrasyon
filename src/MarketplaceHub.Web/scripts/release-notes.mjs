// Release notes for the "Yeni Sürüm Hazır" card (src/app/NewBuildNotice.tsx). Every branch with a change the owner sees adds one small
// file, release-notes/<yyyy-mm-dd>-<topic>.md, holding one to three short Turkish lines; one file per change, so parallel branches never
// conflict. The build collects them into dist/release-notes.json (newest first) and writes the ids it knew into the bundle
// (__RV_RELEASE_NOTE_IDS__): a tab on an older build reads the server's list and shows the notes it did not know.
// The build only reads the notes. Their rules (name, one to three lines, at most 90 characters a line, no middle dot) are checked
// by check:release-note (scripts/check-release-note.mjs, Validate's frontend job): when the build enforced them, one 91-character
// line stopped every job that builds the web (nine red jobs, 19 Dec 2026) instead of one step.
import { readdirSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'

/** The newest notes kept in the list and in the bundle; older ones have long been seen. */
export const keptReleaseNotes = 100
/** The longest line in characters, so a note stays one short line on the card. */
export const releaseNoteLineLimit = 90
const fileName = /^(\d{4}-\d{2}-\d{2})-[a-z0-9]+(?:-[a-z0-9]+)*\.md$/
const graphemes = new Intl.Segmenter('tr', { granularity: 'grapheme' })

/** The characters of a line as a reader counts them: "ü" is one whether it is written as one code point or as u + a combining mark. */
export const characterCount = line => [...graphemes.segment(line)].length

const isNote = file => file.name !== 'README.md'
const noteLines = text => text.split(/\r?\n/).map(line => line.replace(/^\s*[-*]\s+/, '').trim()).filter(Boolean)

/**
 * Every rule the note files break, one sentence each; empty when they all follow the rules. check:release-note fails on any.
 * @param {{ name: string, text: string }[]} files
 * @returns {string[]}
 */
export function releaseNoteProblems(files) {
  const problems = []
  for (const { name, text } of files.filter(isNote)) {
    if (!fileName.test(name)) { problems.push(`release-notes/${name}: the name must be yyyy-mm-dd-topic.md (lower case, hyphens)`); continue }
    const lines = noteLines(text)
    if (lines.length < 1 || lines.length > 3) problems.push(`release-notes/${name}: write one to three lines (found ${lines.length})`)
    for (const line of lines) {
      const length = characterCount(line)
      if (length > releaseNoteLineLimit) problems.push(`release-notes/${name}: a line is ${length} characters, at most ${releaseNoteLineLimit}: ${line}`)
      if (line.includes('·')) problems.push(`release-notes/${name}: no middle dot in a note: ${line}`)
    }
  }
  return problems
}

/**
 * The notes of the given files, newest first (by the date in the name, then by name), at most keptReleaseNotes. It never stops: a
 * file whose name is not a note's, or that holds no line, is left out; the others are taken as written.
 * @param {{ name: string, text: string }[]} files
 * @returns {{ id: string, date: string, lines: string[] }[]}
 */
export function collectReleaseNotes(files) {
  const notes = files.filter(isNote).flatMap(({ name, text }) => {
    const match = fileName.exec(name)
    const lines = noteLines(text)
    return match && lines.length ? [{ id: name.slice(0, -3), date: match[1], lines }] : []
  })
  return notes.sort((a, b) => b.date.localeCompare(a.date) || b.id.localeCompare(a.id)).slice(0, keptReleaseNotes)
}

const defaultFolder = () => fileURLToPath(new URL('../release-notes/', import.meta.url))

/** The .md files of a folder (release-notes/ next to this script's folder by default) as { name, text }. */
export function readReleaseNoteFiles(folder = defaultFolder()) {
  const names = readdirSync(folder, { withFileTypes: true }).filter(entry => entry.isFile() && entry.name.endsWith('.md')).map(entry => entry.name)
  return names.map(name => ({ name, text: readFileSync(`${folder.replace(/[\\/]$/, '')}/${name}`, 'utf8') }))
}

/** The notes in a folder (release-notes/ next to this script's folder by default). */
export function readReleaseNotes(folder = defaultFolder()) {
  return collectReleaseNotes(readReleaseNoteFiles(folder))
}

/**
 * The Vite plugin: the ids go into the bundle as __RV_RELEASE_NOTE_IDS__, the list into dist/release-notes.json. A broken note is
 * only a warning here; check:release-note fails on it.
 * @param {string} [folder]
 * @returns {import('vite').Plugin}
 */
export function releaseNotesPlugin(folder) {
  let notes = []
  return {
    name: 'release-notes',
    config() {
      const files = readReleaseNoteFiles(folder)
      for (const problem of releaseNoteProblems(files)) console.warn(`release notes (check:release-note fails on it): ${problem}`)
      notes = collectReleaseNotes(files)
      return { define: { __RV_RELEASE_NOTE_IDS__: JSON.stringify(notes.map(note => note.id)) } }
    },
    generateBundle() {
      this.emitFile({ type: 'asset', fileName: 'release-notes.json', source: `${JSON.stringify(notes)}\n` })
    },
  }
}
