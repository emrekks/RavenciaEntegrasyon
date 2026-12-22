import { Fragment, useEffect, useEffectEvent, useId, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { focusOnMount } from '../../../shared/focus'
import { chosenFirst } from '../../../shared/chosen-row'
import { matchingKey } from '../../../shared/value-matching'
import { useDismissable } from '../../../shared/hooks/useDismissable'
import './value-picker.css'
import { SearchInput } from '../../../shared/components/SearchInput'

// One marketplace value: its id, its name and the folded name the search compares (matchingKey, worked out once). `short`: what the
// closed cell shows when the name is a long path (the category itself; the path is its tooltip). `hint`: a quiet second line that tells apart values of one name.
export type PickerOption = { value: string; label: string; key: string; short?: string; hint?: string }

// The whole list is shown when the picker opens (owner, 18 Dec: "değerleri bilmeden yazamam"); past this many rows it asks for letters.
const shownLimit = 300
const none: readonly PickerOption[] = []
// The list's own texts name what it holds (`noun`), in the words' own places.
const titled = (noun: string) => noun.split(' ').map(word => word.charAt(0).toLocaleUpperCase('tr') + word.slice(1)).join(' ')
const plural = (noun: string) => `${titled(noun)}${/[aıou][^aeıioöuü]*$/.test(noun) ? 'lar' : 'ler'}`
const byName = new Intl.Collator('tr-TR', { numeric: true, sensitivity: 'base' })
const sortedLists = new WeakMap<readonly PickerOption[], readonly PickerOption[]>()
// A–Z by name (2XL before 3XL), worked out once per list.
export function alphabetical(options: readonly PickerOption[]) {
  let sorted = sortedLists.get(options)
  if (!sorted) { sorted = [...options].sort((left, right) => byName.compare(left.label, right.label)); sortedLists.set(options, sorted) }
  return sorted
}

export function pickerOptions(items: readonly { externalId: string; name: string }[]): PickerOption[] {
  const listed = new Map<string, number>()
  const options = items.map(item => ({ value: item.externalId, label: item.name, key: matchingKey(item.name) }))
  for (const { key } of options) listed.set(key, (listed.get(key) ?? 0) + 1)
  return options.map(option => { const hint = listed.get(option.key)! > 1 ? twinHint(option) : undefined; return hint ? { ...option, hint } : option })
}

// What tells a value from another of the same name: its marketplace id; where the id is the name itself (Hepsiburada), its
// stray spaces.
function twinHint({ value, label }: { value: string; label: string }) {
  if (value.trim() !== label.trim()) return `Kimlik ${value}`
  return label !== label.trim() || /\s{2,}/.test(label) ? 'Fazla Boşluklu Yazım' : undefined
}

// The search hits, most fitting first: the value itself ("Sarı"), then values starting with it ("Sarı - Beyaz"), then
// values with it as a word ("Açık Mavi - Sarı"), then the rest that only contain it ("01S-Sarı"), then those that hold its words
// apart ("kadın bluz" in "Kadın > Giyim > Bluz"); A–Z inside each.
// Plain A–Z left the exact value behind hundreds of codes that contain it (26 Oct 2026, Hepsiburada Renk).
export function rankPickerMatches(options: readonly PickerOption[], folded: string) {
  const words = folded.split(' ').filter(Boolean)
  const rank = (key: string) => key === folded ? 0 : key.startsWith(folded) ? 1 : ` ${key}`.includes(` ${folded}`) ? 2 : key.includes(folded) ? 3 : 4
  return options.flatMap((option, index) => option.key.includes(folded) || (words.length > 1 && words.every(word => option.key.includes(word))) ? [{ option, index, rank: rank(option.key) }] : [])
    .sort((left, right) => left.rank - right.rank || left.index - right.index)
    .map(entry => entry.option)
}

// The width the longest name needs on one line (14 px text, the row's and the list's padding): the owner's rule for a field's list.
function optionsWidth(options: readonly PickerOption[]) {
  let longest = ''
  for (const option of options) for (const text of [option.label, option.hint ?? '']) if (text.length > longest.length) longest = text
  return Math.min(560, Math.ceil(longest.length * 7.4) + 48)
}

// A value cell of the mapping table. Closed it is only a button, so a table of hundreds of rows over a list of
// thousands of marketplace values (Hepsiburada Renk: 17,254) stays light; open it shows the whole list A–Z, nothing chosen, and
// narrows it as the user types (Turkish letters and punctuation folded). Arrow keys open it and move through it, Enter chooses.
// The publish window's "Eksikleri Gider" adds: `onOpen` (the list is read when the cell is opened first) with `notice` in the
// list's place until it is here; `valueLabel`, the choice's name while the list is not; `suggest`, the likely values listed
// first under `suggestTitle` (never chosen for the user); `fitOptions`, a list as wide as the cell unless an option needs more.
export function ValuePicker({ value, options, label, onChange, placeholder, valueLabel, noun = 'değer', onOpen, notice, suggest, suggestTitle, fitOptions = false, disabled = false }: {
  value: string
  options: readonly PickerOption[]
  label: string
  onChange: (value: string) => void
  placeholder?: string
  valueLabel?: string
  noun?: string
  onOpen?: () => void
  notice?: ReactNode
  suggest?: () => readonly PickerOption[]
  suggestTitle?: string
  fitOptions?: boolean
  disabled?: boolean
}) {
  const [open, setOpen] = useState(false)
  const listId = useId()
  const [query, setQuery] = useState('')
  // The row the pointer rests on; null until it is moved: the chosen value then, or the first row.
  const [moved, setActive] = useState<number | null>(null)
  const [box, setBox] = useState<{ left: number; top: number; width: number; up: boolean; maxHeight: number } | null>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  const menu = useRef<HTMLDivElement>(null)
  // Looked up only when the value or the list changes (the list can hold 17,254 values, the table hundreds of rows).
  const selected = useMemo(() => value ? options.find(option => option.value === value) : undefined, [options, value])
  const folded = matchingKey(query)
  // Worked out for the open list only: a table can hold hundreds of cells over thousands of values.
  // eslint-disable-next-line react-hooks/exhaustive-deps -- a new `suggest` closure over the same list changes nothing
  const suggested = useMemo(() => open && suggest ? suggest() : none, [open, options])
  const first = folded ? none : suggested
  const sorted = useMemo(() => open ? alphabetical(options) : none, [open, options])
  const matches = useMemo(() => folded ? rankPickerMatches(sorted, folded) : first.length ? sorted.filter(option => !first.includes(option)) : sorted, [first, folded, sorted])
  // The chosen value is always in the list: one that the first 300 rows leave out stands on its own at the top.
  const listed = open ? [...first, ...matches.slice(0, shownLimit)] : none
  const { shown, pinned } = chosenFirst(listed, listed.length, open && !folded ? selected : undefined)
  const lead = pinned ? 1 : 0
  const active = moved ?? Math.max(0, shown.findIndex(option => option.value === value))
  const more = matches.length - shownLimit - lead
  // What the closed cell reads: the choice (its tooltip in full), else the name given for it, else the ask.
  const tooltip = selected?.short ? selected.label : selected?.hint ? `${selected.label} (${selected.hint})` : undefined
  const shownValue = selected?.short ?? selected?.label ?? (value ? valueLabel ?? `Listede olmayan ${noun}` : placeholder ?? `${titled(noun)} Seçin`)

  const place = useEffectEvent(() => {
    const rect = trigger.current?.getBoundingClientRect()
    if (!rect) return
    // The list opens where it fits whole (up to 360 px); otherwise toward the larger space, cut to that space so its
    // bottom edge never falls below the window (it did when 320-360 px were left below).
    const below = window.innerHeight - rect.bottom - 12
    const above = rect.top - 12
    const up = below < 360 && above > below
    const maxHeight = Math.max(160, Math.min(360, up ? above : below))
    const width = fitOptions ? Math.min(Math.max(rect.width, optionsWidth(options)), window.innerWidth - 24) : Math.max(rect.width, 280)
    const left = fitOptions ? Math.max(12, Math.min(rect.left, window.innerWidth - 12 - width)) : rect.left
    setBox({ left, top: up ? rect.top - 4 : rect.bottom + 4, width, up, maxHeight })
  })
  useLayoutEffect(() => { if (open) place() }, [open, options])
  useEffect(() => {
    if (!open) return
    const scrolled = (event: Event) => { if (!menu.current?.contains(event.target as Node)) setOpen(false) }
    const resized = () => place()
    window.addEventListener('scroll', scrolled, true)
    window.addEventListener('resize', resized)
    return () => { window.removeEventListener('scroll', scrolled, true); window.removeEventListener('resize', resized) }
  }, [open])
  // Escape closes only the list (the hook catches it first), so the mapping window around it stays open.
  useDismissable(open, [trigger, menu], () => setOpen(false), { triggerRef: trigger })
  // The list is drawn one render after opening, once its place is measured: on the first open there is nothing to scroll to
  // before that.
  const placed = box !== null
  useEffect(() => { menu.current?.querySelector<HTMLElement>('[data-active="true"]')?.scrollIntoView?.({ block: 'nearest' }) }, [active, open, placed])

  // The pointer rests on the chosen value (or the first row); nothing is chosen by opening.
  function openMenu() { setQuery(''); setActive(null); setOpen(true); onOpen?.() }
  function triggerKeyDown(event: KeyboardEvent<HTMLButtonElement>) {
    if (!open && (event.key === 'ArrowDown' || event.key === 'ArrowUp')) { event.preventDefault(); openMenu() }
  }
  function choose(next: string) { onChange(next); setOpen(false); trigger.current?.focus() }
  function keyDown(event: KeyboardEvent<HTMLInputElement>) {
    if (event.key === 'ArrowDown') { event.preventDefault(); setActive(Math.min(active + 1, shown.length - 1)) }
    else if (event.key === 'ArrowUp') { event.preventDefault(); setActive(Math.max(active - 1, 0)) }
    else if (event.key === 'Enter') { event.preventDefault(); if (shown[active]) choose(shown[active].value) }
  }

  return <>
    <button ref={trigger} type="button" className={`vp-trigger${value ? '' : ' is-empty'}${open ? ' is-open' : ''}`} aria-label={label} aria-haspopup="listbox" aria-expanded={open} disabled={disabled}
      onClick={() => open ? setOpen(false) : openMenu()} onKeyDown={triggerKeyDown}>
      <span title={tooltip}>{shownValue}</span>
      <svg viewBox="0 0 16 16" aria-hidden="true"><path d="m4.5 6.5 3.5 3.5 3.5-3.5" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" /></svg>
    </button>
    {open && box && createPortal(<div ref={menu} className={`vp-menu${box.up ? ' is-up' : ''}`} style={{ left: box.left, top: box.top, width: box.width, maxHeight: box.maxHeight }}>
      <SearchInput ref={
        focusOnMount
      }
        className="vp-search"
        nativeClear
        role="combobox"
        aria-expanded
        aria-controls={listId}
        aria-activedescendant={!notice && shown[active] ? `${listId}-${active}` : undefined}
        value={
        query
      }
        placeholder={
        options.length ? `${options.length.toLocaleString('tr-TR')} ${noun} içinde ara` : 'Ara'
      }
        aria-label={
        `${label}: ara`
      }
        onChange={
        event => { setQuery(event.target.value); setActive(0) }
      }
        onKeyDown={
        keyDown
      } />
      <div className="vp-list" id={listId} role="listbox" aria-label={label}>
        {value && <button type="button" className="vp-clear" onClick={() => choose('')}>Seçimi Kaldır</button>}
        {!notice && pinned && <p className="vp-group" role="presentation">Seçili {titled(noun)}</p>}
        {!folded && first.length > 0 && !pinned && <p className="vp-group" role="presentation">{suggestTitle ?? `Benzer ${plural(noun)}`}</p>}
        {
          notice ?? (shown.length ? shown.map((
            option,
            index
          ) => <Fragment key={option.value}>
          {pinned && index === lead && first.length > 0 && <p className="vp-group" role="presentation">{suggestTitle ?? `Benzer ${plural(noun)}`}</p>}
          <button type="button"
            id={`${listId}-${index}`}
            role="option"
            aria-selected={
            option.value === value
          }
            data-active={
            index === active
          }
            className={
            `${index === active ? 'is-active' : ''}${(first.length || lead) && index === lead + first.length ? ' is-after-group' : ''}`.trim() || undefined
          }
            onMouseEnter={
            () => setActive(index)
          }
            onClick={
            () => choose(option.value)
          }>
            {option.label}{option.hint && <> <small className="vp-hint">{option.hint}</small></>}
          </button></Fragment>)
          : <p className="vp-none">Aramaya uyan {noun} yok.</p>)}
        {!notice && more > 0 && <p className="vp-none">{more.toLocaleString('tr-TR')} {noun} daha var; daha fazlası için yazın.</p>}
      </div>
    </div>, document.body)}
  </>
}
