// Release notes for the "Yeni Sürüm Hazır" card (src/app/NewBuildNotice.tsx). Every branch with a change the owner sees adds one small
// file, release-notes/<yyyy-mm-dd>-<topic>.md, holding one to three short Turkish lines; one file per change, so parallel branches never
// conflict. The build collects them into dist/release-notes.json (newest first) and writes the ids it knew into the bundle
// (__RV_RELEASE_NOTE_IDS__): a tab on an older build reads the server's list and shows the notes it did not know.
import { readdirSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'

/** The newest notes kept in the list and in the bundle; older ones have long been seen. */
export const keptReleaseNotes = 100
/** The longest line, so a note stays one short line on the card. */
export const releaseNoteLineLimit = 90
const fileName = /^(\d{4}-\d{2}-\d{2})-[a-z0-9]+(?:-[a-z0-9]+)*\.md$/

/**
 * The notes of the given files, newest first (by the date in the name, then by name), at most keptReleaseNotes. A file whose name,
 * line count or line breaks the rules stops the build with its reason, so Validate catches it on the branch.
 * @param {{ name: string, text: string }[]} files
 * @returns {{ id: string, date: string, lines: string[] }[]}
 */
export function collectReleaseNotes(files) {
  const notes = files.filter(file => file.name !== 'README.md').map(({ name, text }) => {
    const match = fileName.exec(name)
    if (!match) throw new Error(`release-notes/${name}: the name must be yyyy-mm-dd-topic.md (lower case, hyphens)`)
    const lines = text.split(/\r?\n/).map(line => line.replace(/^\s*[-*]\s+/, '').trim()).filter(Boolean)
    if (lines.length < 1 || lines.length > 3) throw new Error(`release-notes/${name}: write one to three lines (found ${lines.length})`)
    for (const line of lines) {
      if (line.length > releaseNoteLineLimit) throw new Error(`release-notes/${name}: a line is longer than ${releaseNoteLineLimit} characters: ${line}`)
      if (line.includes('·')) throw new Error(`release-notes/${name}: no middle dot in a note: ${line}`)
    }
    return { id: name.slice(0, -3), date: match[1], lines }
  })
  return notes.sort((a, b) => b.date.localeCompare(a.date) || b.id.localeCompare(a.id)).slice(0, keptReleaseNotes)
}

/** The notes in a folder (release-notes/ next to this script's folder by default). */
export function readReleaseNotes(folder = fileURLToPath(new URL('../release-notes/', import.meta.url))) {
  const names = readdirSync(folder, { withFileTypes: true }).filter(entry => entry.isFile() && entry.name.endsWith('.md')).map(entry => entry.name)
  return collectReleaseNotes(names.map(name => ({ name, text: readFileSync(`${folder.replace(/[\\/]$/, '')}/${name}`, 'utf8') })))
}

/**
 * The Vite plugin: the ids go into the bundle as __RV_RELEASE_NOTE_IDS__, the list into dist/release-notes.json.
 * @param {string} [folder]
 * @returns {import('vite').Plugin}
 */
export function releaseNotesPlugin(folder) {
  let notes = []
  return {
    name: 'release-notes',
    config() {
      notes = readReleaseNotes(folder)
      return { define: { __RV_RELEASE_NOTE_IDS__: JSON.stringify(notes.map(note => note.id)) } }
    },
    generateBundle() {
      this.emitFile({ type: 'asset', fileName: 'release-notes.json', source: `${JSON.stringify(notes)}\n` })
    },
  }
}
