import { useCallback, useRef, useState } from 'react'
import { chosenFirst, showChosenRow } from '../../../shared/chosen-row'
import { SearchInput } from '../../../shared/components'
import { focusOnMount, onTouchScreen } from '../../../shared/focus'
import { moveListboxFocus } from '../../../shared/listbox-keys'
import { RrAnchor, RrIcon } from '../../../shared/ui/rr-components'
import { matchingKey } from '../../../shared/value-matching'

export type ValueOption = { value: string; label: string }
// A list this long is searched; a shorter one is read at a glance.
const searchedFrom = 8
const shownLimit = 200

// The panel's single choice list (PanelSelect's look and behaviour: as wide as its bar, round dots, a sheet on a phone) with
// a search line, for the attribute values and brands of the missing field window.
export function ValueSelect({ label, value, options, onChange, disabled = false }: { label: string; value: string; options: readonly ValueOption[]; onChange: (value: string) => void; disabled?: boolean }) {
  const trigger = useRef<HTMLButtonElement>(null)
  const current = options.find(option => option.value === value)
  return <div className="rr-layer pm-select">
    <RrAnchor className="pm-anchor" trigger={(open, toggle) => <button ref={trigger} type="button" className={`rr-trigger pm-trigger${open ? ' rr-on' : ''}`} disabled={disabled}
      aria-haspopup="listbox" aria-expanded={open} aria-label={`${label}: ${current?.label ?? 'Seçin'}`} onClick={toggle}>
      <span>{current?.label ?? <span className="rr-muted">Seçin</span>}</span><RrIcon name="chev" />
    </button>}>{close => <ValueList label={label} value={value} options={options} onPick={next => { close(); trigger.current?.focus(); onChange(next) }} />}</RrAnchor>
  </div>
}

function ValueList({ label, value, options, onPick }: { label: string; value: string; options: readonly ValueOption[]; onPick: (value: string) => void }) {
  const [search, setSearch] = useState('')
  const folded = matchingKey(search)
  const matches = folded ? options.filter(option => matchingKey(option.label).includes(folded)) : options
  const searched = options.length >= searchedFrom
  const { shown, pinned } = chosenFirst(matches, shownLimit, folded ? undefined : options.find(option => option.value === value))
  const more = matches.length - shownLimit - (pinned ? 1 : 0)
  // Run once, as the list opens: a short list takes the focus, a searched one shows its chosen row.
  const openList = useCallback((list: HTMLDivElement | null) => {
    if (searched) showChosenRow(list)
    else list?.querySelector<HTMLElement>('[role="option"]')?.focus({ preventScroll: true })
  }, [searched])
  return <div className="rr-pop pm-pop mf-pop" role="presentation" onKeyDown={moveListboxFocus}>
    {searched && <SearchInput ref={onTouchScreen() ? undefined : focusOnMount} className="rr-in" aria-label={`${label}: ara`} placeholder={`${options.length.toLocaleString('tr-TR')} değer içinde ara`} value={search}
      onChange={event => setSearch(event.target.value)}
      onKeyDown={event => { if (event.key !== 'Enter') return; event.preventDefault(); if (folded && shown[0]) onPick(shown[0].value) }} />}
    <div ref={openList} className="mf-list" role="listbox" aria-label={label}>
      {shown.map(option => <button key={option.value} type="button" role="option" aria-selected={option.value === value} className={`rr-opt${option.value === value ? ' rr-on' : ''}`} onClick={() => onPick(option.value)}>
        <span className="rr-radio" aria-hidden="true" /><span className="rr-grow">{option.label}</span>
      </button>)}
      {!shown.length && <p className="rr-muted">Aramaya uyan değer yok.</p>}
      {more > 0 && <p className="rr-muted">{more.toLocaleString('tr-TR')} değer daha var; daha fazla harf yazın.</p>}
    </div>
  </div>
}
