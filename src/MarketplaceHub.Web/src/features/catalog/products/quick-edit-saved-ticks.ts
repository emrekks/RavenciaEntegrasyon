import { axes, emptySelection, hasAxis, idsOf, inHead, meets, selectedIds, type Cells, type MatrixSelection, type SelectableCell } from './quick-edit-selection'

// What a Kaydet takes the ticks off: the variants it wrote and those already at the applied value. One with anything not saved keeps its tick beside
// its draft, and so does one whose draft was taken back or that was ticked since.
// Row keys are "p:<variant>|<store>", "s:<variant>", "c:<variant>"; "f:" is a store's switch, no variant.
export function dropSavedTicks(written: readonly string[], failedRows: readonly string[]) {
  const failed = new Set(failedRows.filter(key => !key.startsWith('f:')).map(key => key.slice(2).split('|')[0]))
  const saved = new Set(written.filter(id => !failed.has(id)))
  return (cells: Cells, selection: MatrixSelection) => dropSaved(cells, selection, saved)
}

// The ticks of the variants a Kaydet has written go (owner, 2 Jan 2027: thirty variants priced and saved had to be unticked one by one before the
// next ones). A colour or size ticked for the next ones stays ticked as such, so the size ticked after it narrows it as always; it goes when
// everything it takes was saved. What the ticked colours and sizes cannot say exactly any more (a part of a colour was not saved) is kept as single
// ticks: a head must never take a saved variant back.
export function dropSaved(cells: Cells, selection: MatrixSelection, saved: ReadonlySet<string>): MatrixSelection {
  const selected = selectedIds(cells, selection); const left = new Set(selected.filter(id => !saved.has(id)))
  if (left.size === selected.length) return selection
  if (!left.size) return emptySelection
  const stays = (cell: SelectableCell) => left.has(cell.id)
  // What a head may go on taking: a variant left, and one taken out of it by hand (it stays out, as an exception) that was not saved.
  const mayTake = (cell: SelectableCell) => stays(cell) || (selection.hand[cell.id] === false && !saved.has(cell.id))
  const taken = cells.filter(meets(selection))
  // The ticked heads with a variant left: of all axes, or for one axis only those with nothing saved in them.
  for (const whole of [undefined, ...axes]) {
    const heads = { ...emptySelection }
    for (const axis of axes) heads[axis] = selection[axis].filter(key => { const own = inHead(taken, axis, key); return own.some(stays) && (axis !== whole || own.every(mayTake)) })
    const inHeads = cells.filter(meets(heads))
    if (!hasAxis(heads) || !inHeads.every(mayTake)) continue
    // Beside them: what was ticked singly stays so, and a variant added by hand stays an exception until the next tick of a colour or size.
    const own = new Set(idsOf(inHeads)); const { hand } = selection
    return { ...heads, picks: [...left].filter(id => !hand[id] && (!own.has(id) || selection.picks.includes(id))), hand: Object.fromEntries(Object.entries(hand).filter(([id, on]) => on ? left.has(id) && !own.has(id) : own.has(id))) }
  }
  return { ...emptySelection, picks: [...left] }
}
