// Which variants the quick edit window's colour × size list has ticked (QuickEditColorRows). Colours and sizes are two axes
// that narrow each other (owner, 16 Dec 2026: "renkleri seçtim, sonra L'yi seçtim: o renklerin sadece L'sini almak istiyorum"),
// in any order: colours alone take their whole rows, sizes alone their whole columns, both together only where they meet.
// Variants ticked one by one (or with Tümünü Seç) while no colour or size is ticked are `picks` and stay beside them; a variant
// toggled while one is ticked is an exception (`hand`) until the next tick of a colour or size.
import { useMemo, useRef, useState } from 'react'

export type Axis = 'color' | 'size'
export type SelectableCell = { id: string } & Record<Axis, string>
export type MatrixSelection = Record<Axis, readonly string[]> & { picks: readonly string[]; hand: Readonly<Record<string, boolean>> }
export type HeadState = 'on' | 'mixed' | 'off'

type Cells = readonly SelectableCell[]
const axes = ['color', 'size'] as const
export const emptySelection: MatrixSelection = { color: [], size: [], picks: [], hand: {} }

const hasAxis = (selection: MatrixSelection) => axes.some(axis => selection[axis].length)
// What the ticked colours and sizes take together.
const meets = (selection: MatrixSelection) => {
  const ticked = axes.filter(axis => selection[axis].length).map(axis => [axis, new Set(selection[axis])] as const)
  return (cell: SelectableCell) => ticked.length > 0 && ticked.every(([axis, keys]) => keys.has(cell[axis]))
}
const without = (list: readonly string[], gone: readonly string[]) => { const left = new Set(gone); return list.filter(item => !left.has(item)) }
const withAll = (list: readonly string[], more: readonly string[]) => [...without(list, more), ...more]
const inHead = (cells: Cells, axis: Axis, key: string) => cells.filter(cell => cell[axis] === key)
const idsOf = (cells: Cells) => cells.map(cell => cell.id)

export const selectedIds = (cells: Cells, selection: MatrixSelection) => {
  const picks = new Set(selection.picks); const taken = meets(selection)
  return idsOf(cells.filter(cell => selection.hand[cell.id] ?? (picks.has(cell.id) || taken(cell))))
}
// Colours and sizes are ticked but no variant is where they meet: the window then has no target (an untouched list means every variant).
export const selectsNothing = (cells: Cells, selection: MatrixSelection) => hasAxis(selection) && !selectedIds(cells, selection).length

// One or more variants on or off by hand.
export function pickVariants(cells: Cells, selection: MatrixSelection, ids: readonly string[], on: boolean): MatrixSelection {
  if (!hasAxis(selection)) return { ...selection, picks: (on ? withAll : without)(selection.picks, ids) }
  const next = { ...selection, hand: { ...selection.hand, ...Object.fromEntries(ids.map(id => [id, on])) } }
  const left = selectedIds(cells, next)
  if (!left.length) return emptySelection
  // A ticked colour or size whose last variant was taken out is no longer ticked, unless it is the only one (its axis would then narrow nothing).
  const stays = new Set(left)
  for (const axis of axes) {
    const taken = meets(next)
    const kept = next[axis].filter(key => { const own = inHead(cells, axis, key); return !own.some(taken) || own.some(cell => stays.has(cell.id)) })
    if (kept.length) next[axis] = kept
  }
  return next
}

// A colour's or a size's box ticked or unticked. One that is full although it was not ticked (Tümünü Seç, or completed by hand) is
// emptied by hand; a ticked one takes the variants picked in it along when it goes.
export function tickHead(cells: Cells, selection: MatrixSelection, axis: Axis, key: string, on: boolean): MatrixSelection {
  const own = idsOf(inHead(cells, axis, key))
  if (on) return { ...selection, [axis]: withAll(selection[axis], [key]), hand: {} }
  if (!selection[axis].includes(key)) return pickVariants(cells, selection, own, false)
  return { ...selection, [axis]: without(selection[axis], [key]), picks: without(selection.picks, own), hand: {} }
}
// "Tümü" of a row of chips: every colour (or size) ticked, or none; a row with nothing ticked narrows nothing, so both rows full is every variant.
export const tickAll = (cells: Cells, on: boolean): MatrixSelection => on ? { ...emptySelection, picks: idsOf(cells) } : emptySelection

// What a colour's or a size's box shows. Ticked: full while everything it takes is selected (with L ticked, Bordo is full with its L alone),
// a dash when some of it was taken out by hand. Not ticked: a dash when the other axis or a hand tick took some of its variants, full
// only when a hand tick or Tümünü Seç completed it.
export function headState(cells: Cells, selection: MatrixSelection, axis: Axis, key: string, whole = false): HeadState {
  return headOf(inHead(cells, axis, key), selection[axis].includes(key), new Set(selectedIds(cells, selection)), meets(selection), whole)
}
function headOf(own: Cells, ticked: boolean, selected: ReadonlySet<string>, taken: (cell: SelectableCell) => boolean, whole: boolean): HeadState {
  const takes = own.filter(taken)
  const target = ticked && !whole ? takes : own; const on = target.filter(cell => selected.has(cell.id)).length
  return on === target.length && (whole || ticked || takes.length < own.length) ? 'on' : on ? 'mixed' : 'off'
}

// The ticks of the variants a Kaydet has written go (owner, 2 Jan 2027: thirty variants priced and saved had to be unticked one by one before the
// next ones). What is left ticked stays ticked as single variants: a colour or size still ticked beside hand-made exceptions would take the saved
// ones back with the next tick of a colour or size.
export function dropSaved(cells: Cells, selection: MatrixSelection, saved: ReadonlySet<string>): MatrixSelection {
  const selected = selectedIds(cells, selection); const left = selected.filter(id => !saved.has(id))
  return left.length === selected.length ? selection : { ...emptySelection, picks: left }
}

export function useMatrixSelection(cells: Cells) {
  const [state, setState] = useState(emptySelection)
  const byHead = useMemo(() => {
    const heads = { color: new Map<string, SelectableCell[]>(), size: new Map<string, SelectableCell[]>() }
    for (const cell of cells) for (const axis of axes) { const own = heads[axis].get(cell[axis]); if (own) own.push(cell); else heads[axis].set(cell[axis], [cell]) }
    return heads
  }, [cells])
  // Worked out once per tick, not at every key of the window.
  const now = useMemo(() => { const ids = selectedIds(cells, state); return { ids, selected: new Set(ids), taken: meets(state) } }, [cells, state])
  return {
    ids: now.ids, selected: now.selected, nothing: hasAxis(state) && !now.ids.length,
    head: (axis: Axis, key: string, whole = false) => headOf(byHead[axis].get(key) ?? [], state[axis].includes(key), now.selected, now.taken, whole),
    clear: () => setState(emptySelection),
    axis: (axis: Axis, total: number): HeadState => !state[axis].length ? 'off' : state[axis].length === total ? 'on' : 'mixed',
    tickAxis: (axis: Axis, keys: readonly string[]) => setState(current => ({ ...current, [axis]: keys, hand: {} })),
    tickHead: (axis: Axis, key: string, on: boolean) => setState(current => tickHead(cells, current, axis, key, on)),
    pick: (id: string, on: boolean) => setState(current => pickVariants(cells, current, [id], on)),
    dropSaved: (saved: ReadonlySet<string>) => setState(current => dropSaved(cells, current, saved))
  }
}
export type MatrixSelectionControl = ReturnType<typeof useMatrixSelection>

// The ticks a Kaydet takes off: the variants it wrote and those whose typed value Uygula has put in since the last one (a variant that had that price
// already has no draft, but it is done with the others). One with anything not saved keeps its tick beside its draft, and so does one ticked since,
// whose value was never applied. Row keys are "p:<variant>|<store>", "s:<variant>", "c:<variant>"; "f:" is a store's switch, no variant.
export function useSavedTicks({ dropSaved: drop }: MatrixSelectionControl) {
  const applied = useRef(new Set<string>())
  return {
    apply: (ids: readonly string[]) => { for (const id of ids) applied.current.add(id) },
    forget: () => applied.current.clear(),
    saved: (ids: readonly string[], failedRows: readonly string[]) => {
      const failed = new Set(failedRows.filter(key => !key.startsWith('f:')).map(key => key.slice(2).split('|')[0]))
      drop(new Set([...ids, ...applied.current].filter(id => !failed.has(id))))
      applied.current.clear()
    }
  }
}
