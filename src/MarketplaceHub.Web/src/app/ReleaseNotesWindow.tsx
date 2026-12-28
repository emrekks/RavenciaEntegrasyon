import { useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { fetchReleaseNotes } from '../shared/api/client'
import { EmptyState } from '../shared/components/EmptyState'
import { SearchInput } from '../shared/components/SearchInput'
import { UiIcon } from '../shared/components/UiIcon'
import { formatIstanbul } from '../shared/format-date'
import { useMediaQuery } from '../shared/hooks/useMediaQuery'
import { PanelSelect } from '../shared/PanelSelect'
import type { BuiltReleaseDays } from '../shared/release-notes'
import { countReleases, markReleasesSeen, onReleasesSeen, unseenReleases } from '../shared/release-notes-seen'
import { RrModal } from '../shared/ui/rr-modal'
import { matchingKey } from '../shared/value-matching'
import { type ReleaseNoteView, useBuiltReleaseDays, useReleaseNoteView } from './release-note-view'
import './release-notes-window.css'

// Sürüm Notları: every release (one day's notes) at the left, the chosen one's changes at the right, by category, one thin row each that
// opens in place. The search, the category and the kind look through every release: the list keeps the ones with a match. On a phone the
// list of releases is a menu too.

/** As scripts/release-notes.mjs writes release-notes.json and owner/release-notes.json. */
export type ReleaseHistoryNote = { id: string; date: string; category: string; kind: string; title: string; time?: string; at?: string; lines: string[]; details: string[] }
type Release = { date: string; notes: ReleaseHistoryNote[] }

/** The order the categories are shown in; one that is not here comes last (release-notes-window.test.tsx holds it to the script's list). */
export const categoryOrder = [
  'Siparişler', 'İadeler', 'Faturalar', 'Ürünler ve Katalog', 'Stok ve Fiyat', 'Entegrasyonlar ve Eşleştirmeler', 'Raporlar ve Hakediş',
  'Sorunlar ve İşlem Takibi', 'Ayarlar ve Güvenlik', 'Mobil Uygulama', 'Genel',
]
const kindClass: Record<string, string> = { Yeni: 'is-new', İyileştirme: 'is-better', Düzeltme: 'is-fixed' }
const place = (category: string) => (categoryOrder.indexOf(category) + 1) || categoryOrder.length + 1

const isText = (value: unknown): value is string => typeof value === 'string'
const isTexts = (value: unknown): value is string[] => Array.isArray(value) && value.every(isText)
function isNote(value: unknown): value is ReleaseHistoryNote {
  if (!value || typeof value !== 'object') return false
  const note = value as ReleaseHistoryNote
  return [note.id, note.date, note.category, note.kind, note.title].every(isText) && isTexts(note.lines) && isTexts(note.details)
    && (note.time === undefined || isText(note.time)) && (note.at === undefined || isText(note.at))
}

async function readHistory({ owner, after }: ReleaseNoteView) {
  const response = await fetchReleaseNotes(owner)
  if (!response.ok) throw new Error(`release notes: ${response.status}`)
  const list: unknown = await response.json()
  if (!Array.isArray(list)) throw new Error('release notes: not a list')
  return list.filter(isNote).filter(note => note.date > after)
}

const dayName = (date: string) => formatIstanbul(`${date}T12:00:00Z`, { day: 'numeric', month: 'long', year: 'numeric' }, date)

function groupBy(notes: readonly ReleaseHistoryNote[], key: (note: ReleaseHistoryNote) => string) {
  const groups = new Map<string, ReleaseHistoryNote[]>()
  for (const note of notes) groups.set(key(note), [...(groups.get(key(note)) ?? []), note])
  return [...groups]
}

/** The details as paragraphs and lists: "- " blocks that follow each other are one list. */
function Details({ blocks }: { blocks: readonly string[] }) {
  const parts: Array<string | string[]> = []
  for (const block of blocks) {
    const last = parts.at(-1)
    if (!block.startsWith('- ')) parts.push(block)
    else if (Array.isArray(last)) last.push(block.slice(2))
    else parts.push([block.slice(2)])
  }
  return <>{parts.map((part, index) => Array.isArray(part) ? <ul key={index}>{part.map(item => <li key={item}>{item}</li>)}</ul> : <p key={index}>{part}</p>)}</>
}

/** One change: its kind, title and, where there is room, its first short line; a press opens the details under it. */
function Note({ note, open, onToggle }: { note: ReleaseHistoryNote; open: boolean; onToggle: () => void }) {
  const details = useId()
  const title = useRef<HTMLSpanElement>(null)
  const [cut, setCut] = useState(false)
  // The row is one line at every width: a title that does not fit is read in full at the top of the opened part.
  useLayoutEffect(() => {
    const line = title.current
    if (!open || !line) return
    const measure = () => setCut(line.scrollWidth > line.clientWidth)
    measure()
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(measure)
    observer?.observe(line)
    return () => observer?.disconnect()
  }, [open])
  // A short note without a title of its own is titled with its first line: that line is not repeated beside it.
  const summary = note.lines.find(line => line !== note.title)
  return <article className="rn-note">
    <h4><button type="button" aria-expanded={open} aria-controls={open ? details : undefined} onClick={onToggle}>
      <span className={`rn-row${note.time ? ' has-time' : ''}`}>
        <span className={`rn-kind ${kindClass[note.kind] ?? ''}`}>{note.kind}</span>
        <span className="rn-row-text"><span ref={title} className="rn-title" title={note.title}>{note.title}</span>{summary && <em aria-hidden="true">{summary}</em>}</span>
        {note.time && <time className="rn-time" dateTime={note.at} title={note.at && `${formatIstanbul(note.at, { day: 'numeric', month: 'long' })} ${note.time}`}>{note.time}</time>}
        <UiIcon name="chevronDown" size={16} />
      </span>
    </button></h4>
    {open && <div id={details} className="rn-note-text">
      {cut && note.details[0] !== note.title && <p className="rn-full-title" aria-hidden="true">{note.title}</p>}
      <Details blocks={note.details} />
    </div>}
  </article>
}

/**
 * Which rows are open. A search opens the rows whose match a closed one would hide (in the details, not in the title); what is
 * pressed during a search counts for that search only, so clearing it brings back the rows as they were.
 */
function useOpenRows(words: readonly string[]) {
  const search = words.join(' ')
  const [opened, setOpened] = useState<readonly string[]>([])
  const [pressed, setPressed] = useState<{ search: string; ids: readonly string[] }>({ search: '', ids: [] })
  const flip = (ids: readonly string[], id: string) => ids.includes(id) ? ids.filter(entry => entry !== id) : [...ids, id]
  const during = pressed.search === search ? pressed.ids : []
  const hidesMatch = (note: ReleaseHistoryNote) => {
    const title = matchingKey(note.title)
    const details = matchingKey(note.details.join(' '))
    return words.some(word => !title.includes(word) && details.includes(word))
  }
  return {
    isOpen: (note: ReleaseHistoryNote) => (opened.includes(note.id) || hidesMatch(note)) !== during.includes(note.id),
    toggle: (id: string) => search ? setPressed({ search, ids: flip(during, id) }) : setOpened(flip(opened, id)),
  }
}

const everything = 'ALL'
/** The rows of a filter's menu with their counts over every release: all, then the ones with a match in the given order (the picked one stays). */
function filterOptions(all: string, notes: readonly ReleaseHistoryNote[], key: (note: ReleaseHistoryNote) => string, order: readonly string[], picked: string) {
  const counts = new Map(groupBy(notes, key).map(([name, list]) => [name, list.length]))
  if (picked && !counts.has(picked)) counts.set(picked, 0)
  const rank = (name: string) => (order.indexOf(name) + 1) || order.length + 1
  return [{ value: everything, label: `${all} (${notes.length})` }, ...[...counts].sort(([a], [b]) => rank(a) - rank(b)).map(([name, count]) => ({ value: name, label: `${name} (${count})` }))]
}

type Counts = Record<string, number>
type ReleaseListProps = { releases: readonly Release[]; shown: string | undefined; installed: string | undefined; unseen: readonly string[]; filtered: boolean; onPick: (date: string) => void }

function ReleaseLabel({ release, installed, unseen, filtered }: Pick<ReleaseListProps, 'installed' | 'unseen' | 'filtered'> & { release: Release }) {
  return <span className="rn-release">
    <span className="rn-release-day"><b>{dayName(release.date)}</b>{unseen.includes(release.date) && <i className="rn-dot" role="img" aria-label="Görülmedi" />}</span>
    <span className="rn-release-facts"><span>{release.notes.length} {filtered ? 'sonuç' : 'değişiklik'}</span>{release.date === installed && <em>Yüklü Sürüm</em>}</span>
  </span>
}

function ReleaseList({ releases, shown, installed, unseen, filtered, onPick }: ReleaseListProps) {
  return <nav className="rn-releases" aria-label="Sürümler">
    {releases.map(release => <button key={release.date} type="button" className={`rr-opt${release.date === shown ? ' rr-on' : ''}`} aria-current={release.date === shown || undefined} onClick={() => onPick(release.date)}>
      <ReleaseLabel release={release} installed={installed} unseen={unseen} filtered={filtered} />
    </button>)}
  </nav>
}

/** The notes of the server's build; null while they are read, 'failed' when they could not be. */
function useHistory(view: ReleaseNoteView) {
  const [notes, setNotes] = useState<ReleaseHistoryNote[] | 'failed' | null>(null)
  const [attempt, setAttempt] = useState(0)
  useEffect(() => {
    let live = true
    readHistory(view).then(list => { if (live) setNotes(list) }, () => { if (live) setNotes('failed') })
    return () => { live = false }
  }, [view, attempt])
  return { notes, retry: () => { setNotes(null); setAttempt(count => count + 1) } }
}

function useUnseen(counts: Counts) {
  const [unseen, setUnseen] = useState<string[]>([])
  useEffect(() => {
    const read = () => setUnseen(unseenReleases(counts))
    read()
    return onReleasesSeen(read)
  }, [counts])
  return unseen
}

function ReleaseBrowser({ notes, known }: { notes: readonly ReleaseHistoryNote[]; known: readonly string[] }) {
  const phone = useMediaQuery('(max-width: 760px)')
  const [picked, setPicked] = useState<string>()
  const [search, setSearch] = useState('')
  const [category, setCategory] = useState('')
  const [kind, setKind] = useState('')
  const pane = useRef<HTMLDivElement>(null)
  const counts = useMemo(() => countReleases(notes.map(note => note.id)), [notes])
  const unseen = useUnseen(counts)
  const texts = useMemo(() => new Map(notes.map(note => [note.id, matchingKey([note.title, ...note.lines, ...note.details].join(' '))])), [notes])
  const installed = [...known].sort().at(-1)

  const words = matchingKey(search).split(' ').filter(Boolean)
  const rows = useOpenRows(words)
  const found = words.length ? notes.filter(note => words.every(word => texts.get(note.id)?.includes(word))) : notes
  const ofCategory = (list: readonly ReleaseHistoryNote[]) => category ? list.filter(note => note.category === category) : list
  const ofKind = (list: readonly ReleaseHistoryNote[]) => kind ? list.filter(note => note.kind === kind) : list
  const releases = groupBy(ofKind(ofCategory(found)), note => note.date).map(([date, list]): Release => ({ date, notes: list }))
  const shown = releases.find(release => release.date === picked) ?? releases[0]
  const filtered = words.length > 0 || category !== '' || kind !== ''
  const newestDay = notes[0]?.date
  const openDay = shown?.date

  // A release counts as opened when the person looks at it: the newest one on opening, the others when picked; not one a search brought up.
  useEffect(() => { if (openDay && (openDay === picked || (!filtered && openDay === newestDay))) markReleasesSeen([openDay], counts) }, [openDay, picked, filtered, newestDay, counts])
  useEffect(() => { pane.current?.scrollTo?.({ top: 0 }) }, [openDay])

  const categories = filterOptions('Tüm Kategoriler', ofKind(found), note => note.category, categoryOrder, category)
  const kinds = filterOptions('Tüm Türler', ofCategory(found), note => note.kind, Object.keys(kindClass), kind)
  const clear = () => { setSearch(''); setCategory(''); setKind('') }
  const list: ReleaseListProps = { releases, shown: openDay, installed, unseen, filtered, onPick: setPicked }

  return <div className="rn-layout">
    {!phone && <div className="rn-side">
      {unseen.length > 1 && <button type="button" className="rr-btn rr-quiet rn-mark-all" onClick={() => markReleasesSeen(unseen, counts)}>Tümünü Görüldü Yap</button>}
      <ReleaseList {...list} />
    </div>}
    <div className="rn-main">
      <div className="rn-tools">
        {phone && releases.length > 0 && <PanelSelect ariaLabel="Sürüm" value={openDay ?? ''} triggerLabel={dayName(openDay ?? '')} onChange={setPicked}
          options={releases.map(release => ({ value: release.date, text: dayName(release.date), label: <ReleaseLabel {...list} release={release} /> }))} />}
        <SearchInput className="rr-in" nativeClear value={search} onChange={event => setSearch(event.target.value)} placeholder="Notlarda Ara" aria-label="Değişikliklerde Ara" />
        <PanelSelect ariaLabel="Kategori" value={category || everything} triggerLabel={category || 'Tüm Kategoriler'} onChange={next => setCategory(next === everything ? '' : next)} options={categories} />
        <PanelSelect ariaLabel="Tür" value={kind || everything} triggerLabel={kind || 'Tüm Türler'} onChange={next => setKind(next === everything ? '' : next)} options={kinds} />
      </div>
      <div ref={pane} className="rn-notes" role="region" aria-label="Değişiklikler">
        {shown ? <>
          <div className="rn-day"><h3>{dayName(shown.date)}</h3><span>{shown.notes.length} {filtered ? 'sonuç' : 'değişiklik'}</span></div>
          {groupBy(shown.notes, note => note.category).sort(([a], [b]) => place(a) - place(b)).map(([name, list]) => <section key={name} className="rn-category" aria-label={name}>
            <h3>{name}<span className="rr-count">{list.length}</span></h3>
            {list.map(note => <Note key={note.id} note={note} open={rows.isOpen(note)} onToggle={() => rows.toggle(note.id)} />)}
          </section>)}
        </> : <EmptyState title="Değişiklik Bulunamadı" icon="search" onClearFilters={clear}>Aramana ve süzgeçlere uyan bir sürüm notu yok.</EmptyState>}
      </div>
    </div>
  </div>
}

export function ReleaseNotesWindow({ onClose, built }: { onClose: () => void; built?: BuiltReleaseDays }) {
  const view = useReleaseNoteView()
  const known = useBuiltReleaseDays(view, built)
  const { notes, retry } = useHistory(view)
  const phone = useMediaQuery('(max-width: 760px)')
  // The same height whatever is found, so the window does not jump while typing. A phone's sheet is as tall as sheets get (phone-sheets.css caps it).
  return <RrModal title="Sürüm Notları" flush modalClass="rn-window" modalStyle={{ width: 'min(960px, 100%)', height: phone ? '100dvh' : '80dvh' }} onClose={onClose}>
    {notes === null ? <p className="rn-wait" role="status">Sürüm notları yükleniyor…</p>
      : notes === 'failed' ? <EmptyState title="Sürüm Notları Okunamadı" icon="alert" action={<button type="button" className="rr-btn" onClick={retry}>Tekrar Dene</button>}>Bağlantını kontrol edip yeniden dene.</EmptyState>
        : notes.length === 0 ? <EmptyState title="Henüz Sürüm Notu Yok" icon="invoice">Yeni bir sürüm yayınlanınca değişiklikler burada görünür.</EmptyState>
          : <ReleaseBrowser notes={notes} known={known} />}
  </RrModal>
}
