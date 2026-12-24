import { useEffect, useMemo, useRef, useState } from 'react'
import { fetchReleaseNotes } from '../shared/api/client'
import { EmptyState } from '../shared/components/EmptyState'
import { SearchInput } from '../shared/components/SearchInput'
import { formatIstanbul } from '../shared/format-date'
import { useMediaQuery } from '../shared/hooks/useMediaQuery'
import { PanelSelect } from '../shared/PanelSelect'
import { knownReleaseNoteIds } from '../shared/release-notes'
import { countReleases, markReleasesSeen, onReleasesSeen, unseenReleases } from '../shared/release-notes-seen'
import { RrModal } from '../shared/ui/rr-modal'
import { matchingKey } from '../shared/value-matching'
import './release-notes-window.css'

// Sürüm Notları: every release (one day's notes) at the left, the chosen one's changes by category at the right. The search and the
// category look through every release: the list keeps the ones with a match. On a phone the list and the categories are two menus.

/** As scripts/release-notes.mjs writes release-notes-all.json. */
export type ReleaseHistoryNote = { id: string; date: string; category: string; kind: string; title: string; lines: string[]; details: string[] }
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
}

async function readHistory() {
  const response = await fetchReleaseNotes('-all')
  if (!response.ok) throw new Error(`release notes: ${response.status}`)
  const list: unknown = await response.json()
  if (!Array.isArray(list)) throw new Error('release notes: not a list')
  return list.filter(isNote)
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

function Note({ note }: { note: ReleaseHistoryNote }) {
  return <article className="rn-note">
    <div className="rn-note-head"><span className={`rn-kind ${kindClass[note.kind] ?? ''}`}>{note.kind}</span><h4>{note.title}</h4></div>
    <div className="rn-note-text"><Details blocks={note.details} /></div>
  </article>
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
function useHistory() {
  const [notes, setNotes] = useState<ReleaseHistoryNote[] | 'failed' | null>(null)
  const [attempt, setAttempt] = useState(0)
  useEffect(() => {
    let live = true
    readHistory().then(list => { if (live) setNotes(list) }, () => { if (live) setNotes('failed') })
    return () => { live = false }
  }, [attempt])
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
  const pane = useRef<HTMLDivElement>(null)
  const counts = useMemo(() => countReleases(notes.map(note => note.id)), [notes])
  const unseen = useUnseen(counts)
  const texts = useMemo(() => new Map(notes.map(note => [note.id, matchingKey([note.title, ...note.lines, ...note.details].join(' '))])), [notes])
  const installed = known.map(id => id.slice(0, 10)).sort().at(-1)

  const words = matchingKey(search).split(' ').filter(Boolean)
  const found = words.length ? notes.filter(note => words.every(word => texts.get(note.id)?.includes(word))) : notes
  const releases = groupBy(category ? found.filter(note => note.category === category) : found, note => note.date).map(([date, list]): Release => ({ date, notes: list }))
  const shown = releases.find(release => release.date === picked) ?? releases[0]
  const filtered = words.length > 0 || category !== ''
  const newestDay = notes[0]?.date
  const openDay = shown?.date

  // A release counts as opened when the person looks at it: the newest one on opening, the others when picked; not one a search brought up.
  useEffect(() => { if (openDay && (openDay === picked || (!filtered && openDay === newestDay))) markReleasesSeen([openDay], counts) }, [openDay, picked, filtered, newestDay, counts])
  useEffect(() => { pane.current?.scrollTo?.({ top: 0 }) }, [openDay])

  // The categories of every release with a match, so a chip never leads to an empty window.
  const categories = groupBy(found, note => note.category).map(([name, list]) => ({ name, count: list.length })).sort((a, b) => place(a.name) - place(b.name))
  if (category && !categories.some(entry => entry.name === category)) categories.push({ name: category, count: 0 })
  const clear = () => { setSearch(''); setCategory('') }
  const list: ReleaseListProps = { releases, shown: openDay, installed, unseen, filtered, onPick: setPicked }

  return <div className="rn-layout">
    {!phone && <div className="rn-side">
      {unseen.length > 1 && <button type="button" className="rr-btn rr-quiet rn-mark-all" onClick={() => markReleasesSeen(unseen, counts)}>Tümünü Görüldü Yap</button>}
      <ReleaseList {...list} />
    </div>}
    <div className="rn-main">
      <div className="rn-tools">
        <SearchInput className="rr-in" nativeClear value={search} onChange={event => setSearch(event.target.value)} placeholder="Değişikliklerde Ara" aria-label="Değişikliklerde Ara" />
        {phone ? <div className="rn-menus">
          {releases.length > 0 && <PanelSelect ariaLabel="Sürüm" value={openDay ?? ''} triggerLabel={dayName(openDay ?? '')} onChange={setPicked}
            options={releases.map(release => ({ value: release.date, text: dayName(release.date), label: <ReleaseLabel {...list} release={release} /> }))} />}
          <PanelSelect ariaLabel="Kategori" value={category || 'ALL'} onChange={next => setCategory(next === 'ALL' ? '' : next)}
            options={[{ value: 'ALL', label: 'Tüm Kategoriler' }, ...categories.map(entry => ({ value: entry.name, label: entry.name }))]} />
        </div> : <div className="rn-chips" role="group" aria-label="Kategori">
          <button type="button" className="rr-btn" aria-pressed={!category} onClick={() => setCategory('')}>Tümü</button>
          {categories.map(entry => <button key={entry.name} type="button" className="rr-btn" aria-pressed={entry.name === category}
            onClick={() => setCategory(entry.name === category ? '' : entry.name)}>{entry.name}<span className="rr-count">{entry.count}</span></button>)}
        </div>}
      </div>
      <div ref={pane} className="rn-notes" role="region" aria-label="Değişiklikler">
        {shown ? <>
          <div className="rn-day"><h3>{dayName(shown.date)}</h3><span>{shown.notes.length} {filtered ? 'sonuç' : 'değişiklik'}</span></div>
          {groupBy(shown.notes, note => note.category).sort(([a], [b]) => place(a) - place(b)).map(([name, list]) => <section key={name} className="rn-category" aria-label={name}>
            <h3>{name}<span className="rr-count">{list.length}</span></h3>
            {list.map(note => <Note key={note.id} note={note} />)}
          </section>)}
        </> : <EmptyState title="Değişiklik Bulunamadı" icon="search" onClearFilters={clear}>Aramana ve seçtiğin kategoriye uyan bir sürüm notu yok.</EmptyState>}
      </div>
    </div>
  </div>
}

export function ReleaseNotesWindow({ onClose, known = knownReleaseNoteIds }: { onClose: () => void; known?: readonly string[] }) {
  const { notes, retry } = useHistory()
  const phone = useMediaQuery('(max-width: 760px)')
  // The same height whatever is found, so the window does not jump while typing. A phone's sheet is as tall as sheets get (phone-sheets.css caps it).
  return <RrModal title="Sürüm Notları" flush modalClass="rn-window" modalStyle={{ width: 'min(960px, 100%)', height: phone ? '100dvh' : '80dvh' }} onClose={onClose}>
    {notes === null ? <p className="rn-wait" role="status">Sürüm notları yükleniyor…</p>
      : notes === 'failed' ? <EmptyState title="Sürüm Notları Okunamadı" icon="alert" action={<button type="button" className="rr-btn" onClick={retry}>Tekrar Dene</button>}>Bağlantını kontrol edip yeniden dene.</EmptyState>
        : notes.length === 0 ? <EmptyState title="Henüz Sürüm Notu Yok" icon="fileText">Yeni bir sürüm yayınlanınca değişiklikler burada görünür.</EmptyState>
          : <ReleaseBrowser notes={notes} known={known} />}
  </RrModal>
}
