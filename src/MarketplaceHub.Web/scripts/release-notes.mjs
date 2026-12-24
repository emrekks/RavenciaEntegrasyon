// Release notes for the "Yeni Sürüm Hazır" card (src/app/NewBuildNotice.tsx). Every branch with a change the owner sees adds one small
// file, release-notes/<yyyy-mm-dd>-<topic>.md, holding one to three short Turkish lines; one file per change, so parallel branches never
// conflict. A header (Kategori, Tür, Başlık) and an "Ayrıntı:" part carry what the "Sürüm Notları" window shows. The build writes:
//   - dist/release-notes.json: the newest 100 notes with their short lines, for the card. Older notes stay out of it: a tab knows
//     only the newest 100 ids of its build (__RV_RELEASE_NOTE_IDS__), so an older note in this list would come up as new there.
//   - dist/release-notes-all.json: every note with its category, kind, title and details, read only when the window opens.
// The build only reads the notes. Their rules (release-notes/README.md) are checked
// by check:release-note (scripts/check-release-note.mjs, Validate's frontend job): when the build enforced them, one 91-character
// line stopped every job that builds the web (nine red jobs, 19 Dec 2026) instead of one step.
import { readdirSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'

/** The newest notes kept in the list and in the bundle; older ones have long been seen. */
export const keptReleaseNotes = 100
/** The longest line in characters, so a note stays one short line on the card. */
export const releaseNoteLineLimit = 90
/** The longest title in characters. */
export const releaseNoteTitleLimit = 70
/** Notes dated from this day on need the header and the details; the ones before it may be in the short form. */
export const detailedNotesSince = '2026-12-26'
/** The categories of the window, in the order it shows them. */
export const releaseNoteCategories = [
  'Siparişler', 'İadeler', 'Faturalar', 'Ürünler ve Katalog', 'Stok ve Fiyat', 'Entegrasyonlar ve Eşleştirmeler', 'Raporlar ve Hakediş',
  'Sorunlar ve İşlem Takibi', 'Ayarlar ve Güvenlik', 'Mobil Uygulama', 'Genel',
]
export const releaseNoteKinds = ['Yeni', 'İyileştirme', 'Düzeltme']
const fileName = /^(\d{4}-\d{2}-\d{2})-[a-z0-9]+(?:-[a-z0-9]+)*\.md$/
const graphemes = new Intl.Segmenter('tr', { granularity: 'grapheme' })

/** The characters of a line as a reader counts them: "ü" is one whether it is written as one code point or as u + a combining mark. */
export const characterCount = line => [...graphemes.segment(line)].length

const isNote = file => file.name !== 'README.md'
const noteLines = text => text.split(/\r?\n/).map(line => line.replace(/^\s*[-*]\s+/, '').trim()).filter(Boolean)

const headerLine = /^\s*(Kategori|Tür|Başlık):(.*)$/
const detailsLine = /^\s*Ayrıntı:(.*)$/
const lowerCaseWords = new Set(['ve', 'veya', 'ya', 'ile', 'da', 'de', 'ki', 'mi', 'mı', 'mu', 'mü'])
// A word starts with a capital or a digit, apart from the small joining words and names written in lower case.
const wrongTitleWord = title => title.split(/\s+/).map(word => word.replace(/^[^\p{L}\p{N}]+/u, ''))
  .find((word, index) => /^\p{Ll}/u.test(word) && !(index > 0 && lowerCaseWords.has(word)) && !/^(?:iPhone|iPad|iOS|n11)/.test(word))

// The details as blocks: a paragraph (its lines joined, a blank line ends it) or a "- " item, which keeps its mark.
function detailBlocks(lines) {
  const blocks = []
  let open = false
  for (const line of lines) {
    const text = line.trim()
    const item = /^[-*]\s+/.test(text)
    if (!text) open = false
    else if (item || !open) blocks.push(item ? text.replace(/^[-*]\s+/, '- ') : text)
    else blocks[blocks.length - 1] += ` ${text}`
    if (text) open = true
  }
  return blocks
}

/**
 * A note file read into its parts: the header lines on top (any order), the short lines, and the blocks after "Ayrıntı:". A part that is
 * not written is undefined or empty; a file of the short form is all short lines.
 * @param {string} text
 * @returns {{ category?: string, kind?: string, title?: string, lines: string[], details: string[] }}
 */
export function parseReleaseNote(text) {
  const rows = text.replace(/^\uFEFF/, '').split(/\r?\n/)
  const header = {}
  let start = 0
  for (; start < rows.length; start++) {
    const match = headerLine.exec(rows[start])
    if (match) header[match[1]] = match[2].trim() || undefined
    else if (rows[start].trim()) break
  }
  const rest = rows.slice(start)
  const at = rest.findIndex(row => detailsLine.test(row))
  return {
    category: header.Kategori, kind: header['Tür'], title: header['Başlık'],
    lines: noteLines((at < 0 ? rest : rest.slice(0, at)).join('\n')),
    details: at < 0 ? [] : detailBlocks([detailsLine.exec(rest[at])[1], ...rest.slice(at + 1)]),
  }
}

/** What the header and the details of a note break; the parts are required from detailedNotesSince on, and right wherever written. */
function detailProblems({ category, kind, title, details }, required) {
  const problems = []
  if (category ? !releaseNoteCategories.includes(category) : required) problems.push(`Kategori must be one of: ${releaseNoteCategories.join(', ')}${category ? ` (found "${category}")` : ''}`)
  if (kind ? !releaseNoteKinds.includes(kind) : required) problems.push(`Tür must be one of: ${releaseNoteKinds.join(', ')}${kind ? ` (found "${kind}")` : ''}`)
  if (!title && required) problems.push('Başlık is missing')
  if (title) {
    const length = characterCount(title)
    if (length > releaseNoteTitleLimit) problems.push(`Başlık is ${length} characters, at most ${releaseNoteTitleLimit}: ${title}`)
    const word = wrongTitleWord(title)
    if (word) problems.push(`Başlık is written in Title Case ("${word}"): ${title}`)
  }
  if (required && !details.some(block => !block.startsWith('- '))) problems.push('write at least one paragraph under "Ayrıntı:"')
  for (const text of [title, ...details]) if (text?.includes('·')) problems.push(`no middle dot in a note: ${text}`)
  return problems
}

/**
 * Every rule the note files break, one sentence each; empty when they all follow the rules. check:release-note fails on any.
 * @param {{ name: string, text: string }[]} files
 * @returns {string[]}
 */
export function releaseNoteProblems(files) {
  const problems = []
  for (const { name, text } of files.filter(isNote)) {
    if (!fileName.test(name)) { problems.push(`release-notes/${name}: the name must be yyyy-mm-dd-topic.md (lower case, hyphens)`); continue }
    const note = parseReleaseNote(text)
    const lines = note.lines
    if (lines.length < 1 || lines.length > 3) problems.push(`release-notes/${name}: write one to three lines (found ${lines.length})`)
    for (const line of lines) {
      const length = characterCount(line)
      if (length > releaseNoteLineLimit) problems.push(`release-notes/${name}: a line is ${length} characters, at most ${releaseNoteLineLimit}: ${line}`)
      if (line.includes('·')) problems.push(`release-notes/${name}: no middle dot in a note: ${line}`)
    }
    for (const problem of detailProblems(note, name.slice(0, 10) >= detailedNotesSince)) problems.push(`release-notes/${name}: ${problem}`)
  }
  return problems
}

/**
 * Every note of the given files for the window, newest first (by the date in the name, then by name). It never stops: a file whose name
 * is not a note's, or that holds no short line, is left out. What a file does not say, or says wrongly, falls back: category Genel, kind
 * İyileştirme, the first short line as the title and the short lines as the details.
 * @param {{ name: string, text: string }[]} files
 * @returns {{ id: string, date: string, category: string, kind: string, title: string, lines: string[], details: string[] }[]}
 */
export function collectReleaseHistory(files) {
  const notes = files.filter(isNote).flatMap(({ name, text }) => {
    const match = fileName.exec(name)
    const { category, kind, title, lines, details } = parseReleaseNote(text)
    return match && lines.length ? [{
      id: name.slice(0, -3), date: match[1],
      category: releaseNoteCategories.includes(category) ? category : 'Genel',
      kind: releaseNoteKinds.includes(kind) ? kind : 'İyileştirme',
      title: title ?? lines[0], lines, details: details.length ? details : lines,
    }] : []
  })
  return notes.sort((a, b) => b.date.localeCompare(a.date) || b.id.localeCompare(a.id))
}

/**
 * The card's notes: the newest keptReleaseNotes, with their short lines alone.
 * @param {{ name: string, text: string }[]} files
 * @returns {{ id: string, date: string, lines: string[] }[]}
 */
export function collectReleaseNotes(files) {
  return collectReleaseHistory(files).slice(0, keptReleaseNotes).map(({ id, date, lines }) => ({ id, date, lines }))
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
 * The Vite plugin: the ids go into the bundle as __RV_RELEASE_NOTE_IDS__, the card's list into dist/release-notes.json and the whole
 * history into dist/release-notes-all.json (the development server answers both). A broken note is only a warning here; check:release-note fails on it.
 * @param {string} [folder]
 * @returns {import('vite').Plugin}
 */
export function releaseNotesPlugin(folder) {
  let notes = []
  let history = []
  return {
    name: 'release-notes',
    config() {
      const files = readReleaseNoteFiles(folder)
      for (const problem of releaseNoteProblems(files)) console.warn(`release notes (check:release-note fails on it): ${problem}`)
      notes = collectReleaseNotes(files)
      history = collectReleaseHistory(files)
      return { define: { __RV_RELEASE_NOTE_IDS__: JSON.stringify(notes.map(note => note.id)) } }
    },
    configureServer(server) {
      const answer = (path, list) => server.middlewares.use(path, (_request, response) => {
        response.setHeader('Content-Type', 'application/json')
        response.end(JSON.stringify(list()))
      })
      answer('/release-notes.json', () => notes)
      answer('/release-notes-all.json', () => history)
    },
    generateBundle() {
      this.emitFile({ type: 'asset', fileName: 'release-notes.json', source: `${JSON.stringify(notes)}\n` })
      this.emitFile({ type: 'asset', fileName: 'release-notes-all.json', source: `${JSON.stringify(history)}\n` })
    },
  }
}
