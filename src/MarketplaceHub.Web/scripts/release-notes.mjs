// Release notes for the "Sürüm Notları" window (src/app/ReleaseNotesWindow.tsx). Every branch with a change the owner sees adds one small
// file, release-notes/<yyyy-mm-dd>-<topic>.md, holding one to three short Turkish lines; one file per change, so parallel branches never
// conflict. A header (Kategori, Tür, Başlık, Kime, Saat) and an "Ayrıntı:" part carry the rest of what the window shows. The build writes two
// lists, read only when the window opens: dist/owner/release-notes.json, every note, which Caddy sends to the installation's own workspace
// alone, and dist/release-notes.json, the ones for everyone ("Kime: Herkes"), an open file. The days of the newest 100 of each go into the
// bundle (__RV_RELEASE_NOTE_DAYS__) for the button's count of releases not opened yet; the bundle is open too, so it names no note.
// The build only reads the notes. Their rules (release-notes/README.md) are checked
// by check:release-note (scripts/check-release-note.mjs, Validate's frontend job): when the build enforced them, one 91-character
// line stopped every job that builds the web (nine red jobs, 19 Dec 2026) instead of one step.
import { readdirSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'

/** The newest notes whose days go into the bundle; older ones have long been seen. */
export const keptReleaseNotes = 100
/** The longest line in characters, so a note's short text stays one line. */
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
/** Who reads a note: every workspace, or the installation's own alone, which is also what a note without the line says. */
export const releaseNoteAudiences = ['Herkes', 'Sahip']
const fileName = /^(\d{4}-\d{2}-\d{2})-[a-z0-9]+(?:-[a-z0-9]+)*\.md$/
const graphemes = new Intl.Segmenter('tr', { granularity: 'grapheme' })

/** The characters of a line as a reader counts them: "ü" is one whether it is written as one code point or as u + a combining mark. */
export const characterCount = line => [...graphemes.segment(line)].length

const isNote = file => file.name !== 'README.md'
const noteLines = text => text.split(/\r?\n/).map(line => line.replace(/^\s*[-*]\s+/, '').trim()).filter(Boolean)

const headerLine = /^\s*(Kategori|Tür|Başlık|Kime|Saat):(.*)$/
const detailsLine = /^\s*Ayrıntı:(.*)$/
// A time on Istanbul's clock, with "26.12 " before it when the day is not the note's: what the server records
// (deploy/scripts/release-note-times.sh) and what a note's own "Saat:" line, shown when there is no record, may say.
const shownTime = /^(?:\d{2}\.\d{2} )?(?:[01]\d|2[0-3]):[0-5]\d$/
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
 * @returns {{ category?: string, kind?: string, title?: string, audience?: string, time?: string, lines: string[], details: string[] }}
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
    category: header.Kategori, kind: header['Tür'], title: header['Başlık'], audience: header.Kime, time: header.Saat,
    lines: noteLines((at < 0 ? rest : rest.slice(0, at)).join('\n')),
    details: at < 0 ? [] : detailBlocks([detailsLine.exec(rest[at])[1], ...rest.slice(at + 1)]),
  }
}

/** What the header and the details of a note break; the parts are required from detailedNotesSince on, and right wherever written. */
function detailProblems({ category, kind, title, audience, time, details }, required) {
  const problems = []
  if (time && !shownTime.test(time)) problems.push(`Saat must be the Istanbul time as HH:MM or GG.AA HH:MM${time ? ` (found "${time}")` : ''}`)
  if (category ? !releaseNoteCategories.includes(category) : required) problems.push(`Kategori must be one of: ${releaseNoteCategories.join(', ')}${category ? ` (found "${category}")` : ''}`)
  if (kind ? !releaseNoteKinds.includes(kind) : required) problems.push(`Tür must be one of: ${releaseNoteKinds.join(', ')}${kind ? ` (found "${kind}")` : ''}`)
  if (audience && !releaseNoteAudiences.includes(audience)) problems.push(`Kime must be one of: ${releaseNoteAudiences.join(', ')} (found "${audience}")`)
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

// The window shows the clock alone; the whole moment goes beside it. A time without a day is of the day in the note's name; a
// month before the note's is in the next year (a note of 31 December that went live on 1 January).
function clockAndMoment(date, shown) {
  const clock = shown.slice(-5)
  const [day, month] = shown.length > 5 ? shown.slice(0, 5).split('.') : [date.slice(8), date.slice(5, 7)]
  const year = Number(date.slice(0, 4)) + (month < date.slice(5, 7) ? 1 : 0)
  return { time: clock, at: `${year}-${month}-${day}T${clock}+03:00` }
}

/**
 * Every note of the given files for the window, newest first (by the date in the name, then by name). It never stops: a file whose name
 * is not a note's, or that holds no short line, is left out. What a file does not say, or says wrongly, falls back: category Genel, kind
 * İyileştirme, the first short line as the title and the short lines as the details. The time of a note is the server's record of it,
 * else its own right Saat, else none.
 * @param {{ name: string, text: string }[]} files
 * @param {Record<string, string>} [times] by note id
 * @returns {{ id: string, date: string, category: string, kind: string, title: string, time?: string, at?: string, lines: string[], details: string[] }[]}
 */
export function collectReleaseHistory(files, times = {}) {
  const notes = files.filter(isNote).flatMap(({ name, text }) => {
    const match = fileName.exec(name)
    const { category, kind, title, time, lines, details } = parseReleaseNote(text)
    const id = name.slice(0, -3)
    const shown = [times[id], time].find(value => shownTime.test(value ?? ''))
    return match && lines.length ? [{
      id, date: match[1],
      category: releaseNoteCategories.includes(category) ? category : 'Genel',
      kind: releaseNoteKinds.includes(kind) ? kind : 'İyileştirme',
      title: title ?? lines[0], lines, details: details.length ? details : lines,
      ...(shown && clockAndMoment(match[1], shown)),
    }] : []
  })
  return notes.sort((a, b) => b.date.localeCompare(a.date) || b.id.localeCompare(a.id))
}

/** Whether a note file is for every workspace: only the exact word says so, whatever else the line holds is the owner's. */
export const isForEveryone = ({ text }) => parseReleaseNote(text).audience === 'Herkes'

/**
 * What the bundle carries: the days of the newest keptReleaseNotes, one entry a note.
 * @param {{ name: string, text: string }[]} files
 * @returns {string[]}
 */
export function newestReleaseNoteDays(files) {
  return collectReleaseHistory(files).slice(0, keptReleaseNotes).map(note => note.date)
}

const defaultFolder = () => fileURLToPath(new URL('../release-notes/', import.meta.url))

/** The .md files of a folder (release-notes/ next to this script's folder by default) as { name, text }. */
export function readReleaseNoteFiles(folder = defaultFolder()) {
  const names = readdirSync(folder, { withFileTypes: true }).filter(entry => entry.isFile() && entry.name.endsWith('.md')).map(entry => entry.name)
  return names.map(name => ({ name, text: readFileSync(`${folder.replace(/[\\/]$/, '')}/${name}`, 'utf8') }))
}

/**
 * The server's record of the times, {} when there is none or it cannot be read.
 * @param {string} [folder]
 * @returns {Record<string, string>}
 */
export function readReleaseNoteTimes(folder = defaultFolder()) {
  try { return JSON.parse(readFileSync(`${folder.replace(/[\\/]$/, '')}/.times.json`, 'utf8')) ?? {} } catch { return {} }
}

/**
 * The Vite plugin: the days go into the bundle as __RV_RELEASE_NOTE_DAYS__, the two lists into dist/ (the development server answers them
 * too, both without a session). A broken note is only a warning here; check:release-note fails on it.
 * @param {string} [folder]
 * @returns {import('vite').Plugin}
 */
export function releaseNotesPlugin(folder) {
  let lists = {}
  return {
    name: 'release-notes',
    config() {
      const files = readReleaseNoteFiles(folder)
      const everyone = files.filter(isForEveryone)
      const times = readReleaseNoteTimes(folder)
      for (const problem of releaseNoteProblems(files)) console.warn(`release notes (check:release-note fails on it): ${problem}`)
      lists = { 'owner/release-notes.json': collectReleaseHistory(files, times), 'release-notes.json': collectReleaseHistory(everyone, times) }
      return { define: { __RV_RELEASE_NOTE_DAYS__: JSON.stringify({ owner: newestReleaseNoteDays(files), everyone: newestReleaseNoteDays(everyone) }) } }
    },
    configureServer(server) {
      for (const [fileName, list] of Object.entries(lists)) server.middlewares.use(`/${fileName}`, (_request, response) => {
        response.setHeader('Content-Type', 'application/json')
        response.end(JSON.stringify(list))
      })
    },
    generateBundle() {
      for (const [fileName, list] of Object.entries(lists)) this.emitFile({ type: 'asset', fileName, source: `${JSON.stringify(list)}\n` })
    },
  }
}
