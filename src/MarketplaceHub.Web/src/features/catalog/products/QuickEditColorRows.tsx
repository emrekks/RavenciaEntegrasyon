import { useEffect, useId, useRef, type CSSProperties, type ReactNode } from 'react'
import { variantGroupSelectionState } from '../variant-bulk-edit'
import './quick-edit-matrix.css'

// The variants of a product as one line per colour: the colour (with a round tick for the whole row) on the left, then its
// sizes side by side, each as a "size label + box" pair. A size a colour does not have is not drawn at all. A size label
// ticks that one variant (the pair turns purple); the chips above tick a size in every colour; the corner ticks all.
// Arrow keys, Tab and Enter move between the boxes (Enter and Down: the next colour, same size); Enter in a box never
// submits the window (no bulk Uygula from a cell). A cell may hold several boxes one above the other (both prices; each
// carries data-ms, its place in the cell): Up, Down and Enter then go through the cell's own boxes before leaving it,
// Left and Right keep the same place in the next cell. Each size label's tick is reachable with Tab and ticks with Space.
export type MatrixLine = { key: string; label: string }
export type MatrixPosition = { row: number; col: number }

// Cells are keyed by colour and size; a pair with several variants (another option tells them apart) keeps them all.
export function matrixCellKey(colorKey: string, size: string) { return `${colorKey}\u0000${size}` }

export function buildMatrix<T>(items: readonly T[], colorKeyOf: (item: T) => string, sizeOf: (item: T) => string, compareSizes: (left: string, right: string) => number, colors: readonly MatrixLine[]) {
  const cells = new Map<string, T[]>()
  const sizes = new Set<string>()
  const present = new Set<string>()
  for (const item of items) {
    const color = colorKeyOf(item); const size = sizeOf(item)
    sizes.add(size); present.add(color)
    const key = matrixCellKey(color, size)
    cells.set(key, [...(cells.get(key) ?? []), item])
  }
  return { rows: colors.filter(color => present.has(color.key)), sizes: [...sizes].sort(compareSizes), cells }
}

// The one grid every colour row shares: the colour column is as wide as the longest colour name (at most 168 px, at least the 104 px
// its heading "Tümünü Seç" takes on one line), the size
// label column as wide as the longest size label, then a box (88 px, the width of its price input); each size sits in the same column in every row. The
// window opens wide enough for all sizes on one line (up to the screen less 32 px); when they do not fit, the rows wrap at
// the same column everywhere.
export function colorRowsLayout(rows: readonly MatrixLine[], sizes: readonly string[], barcodeChars = 0) {
  const colorPx = Math.min(168, Math.max(104, Math.max(0, ...rows.map(row => row.label.length)) * 7.5 + 46))
  const labelPx = Math.max(24, Math.max(0, ...sizes.map(size => size.length)) * 8 + 6)
  // The barcode line under a pair (10 px monospace, about 6.2 px a character) is shown whole: a long one widens every cell.
  const cellPx = Math.max(labelPx + 22 + 6 + 88, Math.ceil(barcodeChars * 6.2) + 2)
  // colour column + 18 gap + cells with 12 gaps + the row, list, section and body paddings
  const windowPx = Math.ceil(colorPx + 18 + sizes.length * cellPx + Math.max(0, sizes.length - 1) * 16 + 140)
  return { colorPx, labelPx, cellPx, windowPx }
}

export function QuickEditColorRows<T>({ rows, sizes, cells, idOf, labelOf, barcodeOf, selected, onSelect, renderCell, caption, head, band, bandKey }: {
  rows: readonly MatrixLine[]
  sizes: readonly string[]
  cells: ReadonlyMap<string, T[]>
  idOf: (item: T) => string
  labelOf: (item: T) => string
  // The barcode shown under each variant (marketplaces match on it); empty reads "Barkod Yok".
  barcodeOf?: (item: T) => string | null | undefined
  selected: ReadonlySet<string>
  onSelect: (ids: string[], checked: boolean) => void
  renderCell: (item: T, position: MatrixPosition) => ReactNode
  caption: string
  // Shown above the ticks, in the sticky row (the value picker).
  head?: ReactNode
  // The heading of the value shown in the boxes ("Liste Fiyatı (₺)"), above the size columns; the rows fade in when it changes.
  band?: ReactNode
  bandKey?: string
}) {
  const idsIn = (predicate: (colorKey: string, size: string) => boolean) => rows.flatMap(row => sizes.flatMap(size => predicate(row.key, size) ? (cells.get(matrixCellKey(row.key, size)) ?? []).map(idOf) : []))
  const allIds = idsIn(() => true)
  const state = (ids: string[]) => variantGroupSelectionState(ids, selected)
  const all = state(allIds)
  const allId = useId()
  const list = useRef<HTMLDivElement>(null)
  // Native listener: the list is not a control, so a React handler on it would only be a lint error.
  // One column per size, and as many sub-columns for a size as the widest colour holds variants of it (a colour with two variants
  // of one size): every row then has the same columns, a cell sits under its own size heading, a missing one leaves an empty slot.
  const spans = sizes.map(size => Math.max(1, ...rows.map(row => (cells.get(matrixCellKey(row.key, size)) ?? []).length)))
  const columnCount = spans.reduce((sum, span) => sum + span, 0)
  const firstColumn = spans.map((_, index) => spans.slice(0, index).reduce((sum, span) => sum + span, 0))
  const rowCount = rows.length; const sizeCount = columnCount
  useEffect(() => {
    const element = list.current
    if (!element) return
    const move = (event: globalThis.KeyboardEvent) => {
      const input = event.target as HTMLInputElement
      if (!(input instanceof HTMLInputElement) || input.dataset.mr === undefined) return
      const key = event.key
      if (key !== 'ArrowUp' && key !== 'ArrowDown' && key !== 'ArrowLeft' && key !== 'ArrowRight' && key !== 'Enter') return
      // Left and right move the caret first; only at an edge of the text (or in a number box) they leave the box.
      const atStart = input.selectionStart == null || input.selectionStart === 0
      const atEnd = input.selectionEnd == null || input.selectionEnd === input.value.length
      if ((key === 'ArrowLeft' && !atStart) || (key === 'ArrowRight' && !atEnd)) return
      let row = Number(input.dataset.mr); let col = Number(input.dataset.mc)
      const boxesAt = (r: number, c: number) => [...element.querySelectorAll<HTMLInputElement>(`input[data-mr="${r}"][data-mc="${c}"]`)]
      const go = (next: HTMLInputElement) => { next.focus(); next.select?.() }
      const [stepRow, stepCol] = key === 'ArrowUp' ? [-1, 0] : key === 'ArrowLeft' ? [0, -1] : key === 'ArrowRight' ? [0, 1] : [1, 0]
      event.preventDefault()
      const own = boxesAt(row, col); const inside = stepRow ? own[own.indexOf(input) + stepRow] : undefined
      if (inside) { go(inside); return }
      // The next box in that direction, skipping sizes the colour does not have.
      for (;;) {
        row += stepRow; col += stepCol
        if (row < 0 || col < 0 || row >= rowCount || col >= sizeCount) return
        const boxes = boxesAt(row, col)
        const next = stepCol ? boxes.find(box => box.dataset.ms === input.dataset.ms) ?? boxes[0] : stepRow < 0 ? boxes.at(-1) : boxes[0]
        if (next) { go(next); return }
      }
    }
    // On a phone the keyboard covers the lower half: the box in focus is brought to the middle of the visible area.
    const reveal = (event: FocusEvent) => {
      const target = event.target;
      if (target instanceof HTMLInputElement && target.dataset.mr !== undefined && window.matchMedia?.('(max-width: 760px)').matches) window.setTimeout(() => target.scrollIntoView({ block: 'center', behavior: 'smooth' }), 250)
    }
    element.addEventListener('keydown', move)
    element.addEventListener('focusin', reveal)
    return () => { element.removeEventListener('keydown', move); element.removeEventListener('focusin', reveal) }
  }, [rowCount, sizeCount])
  const barcodeChars = barcodeOf ? Math.max(0, ...[...cells.values()].flat().map(item => (barcodeOf(item) ?? '').length)) : 0
  const layout = colorRowsLayout(rows, sizes, barcodeChars)
  // The full width of a row (colour column + all size columns + gaps + paddings): the list scrolls sideways when the window is narrower.
  const totalPx = layout.colorPx + 12 + 16 + columnCount * layout.cellPx + Math.max(0, columnCount - 1) * 16 + 14
  return <div className="rr-cr" style={{ '--cr-color': `${layout.colorPx}px`, '--cr-label': `${layout.labelPx}px`, '--cr-cell': `${layout.cellPx}px`, '--cr-n': columnCount, '--cr-total': `${totalPx}px` } as CSSProperties}>
    <div className="rr-cr-picker">
    {head}
    </div>
    <div className="rr-cr-list" ref={list} role="region" aria-label={caption}>
      {/* The header row of the list: the corner ticks everything, each size head ticks its column; it uses the rows' own grid, so
          the colour column and every size column line up with the ticks below. */}
      {band != null && <div className="rr-cr-row rr-cr-band" aria-live="polite"><span aria-hidden="true" /><b>{band}</b></div>}
      <div className="rr-cr-row rr-cr-hrow">
        <div className="rr-cr-color rr-cr-hcolor">
          <Tick id={allId} checked={all.checked} mixed={all.indeterminate} round label="Tüm varyantları seç" disabled={!allIds.length} onChange={checked => onSelect(allIds, checked)} />
          <label htmlFor={allId}>Tümünü Seç</label>
        </div>
        <div className="rr-cr-sizes">{sizes.flatMap((size, sizeIndex) => {
          const ids = idsIn((_, candidate) => candidate === size)
          const head = state(ids)
          return Array.from({ length: spans[sizeIndex] }, (_, copy) => <div className={`rr-cr-pair rr-cr-hpair${copy ? ' rr-cr-dup' : ''}`}
            key={
            `${size}-${copy}`
          }>
            <label className="rr-cr-size">
              <Tick checked={head.checked} mixed={head.indeterminate} round tick label={`${size} bedenindeki tüm varyantları seç`} disabled={!ids.length} onChange={checked => onSelect(ids, checked)} />
              <span>{size}</span>
            </label>
            <span aria-hidden="true" />
          </div>)
        })}</div>
      </div>
      <div className="rr-cr-body" key={bandKey}>
      {rows.map((row, rowIndex) => {
        const rowIds = idsIn(color => color === row.key)
        const rowState = state(rowIds)
        return <div className="rr-cr-row" key={row.key} role="group" aria-label={row.label}>
          <label className="rr-cr-color">
            <Tick checked={rowState.checked} mixed={rowState.indeterminate} round label={`${row.label} rengindeki tüm varyantları seç`} onChange={checked => onSelect(rowIds, checked)} />
            <b title={row.label}>{row.label}</b>
          </label>
          <div className="rr-cr-sizes">{sizes.flatMap((size, sizeIndex) => { const here = cells.get(matrixCellKey(row.key, size)) ?? []; const colIndex = firstColumn[sizeIndex]; return [...here.map((item, copy) => {
            const on = selected.has(idOf(item))
            return <div className={`rr-cr-pair${on ? ' rr-on' : ''}`} key={idOf(item)}>
              <label className="rr-cr-size"
                title={
                `${labelOf(item)} varyantını seç`
              }>
                <input type="checkbox" className="rr-cb rr-cr-tick" checked={on} aria-label={`${labelOf(item)} varyantını seç`} onChange={event => onSelect([idOf(item)], event.currentTarget.checked)} />
                <span>{size}</span>
              </label>
              {renderCell(item, { row: rowIndex, col: colIndex + copy })}
              {barcodeOf && <BarcodeLine value={barcodeOf(item)} />}
            </div>
          }), ...Array.from({ length: spans[sizeIndex] - here.length }, (_, hole) => <span className="rr-cr-gap" key={`gap-${size}-${hole}`} aria-hidden="true" />)] })}</div>
        </div>
      })}
      </div>
    </div>
  </div>
}

function BarcodeLine({ value }: { value: string | null | undefined }) {
  return value ? <small className="rr-cr-bc" title={`Barkod: ${value}`}>{value}</small> : <small className="rr-cr-bc rr-cr-bc-none">Barkod Yok</small>
}

function Tick({
  id,
  checked,
  mixed = false,
  round = false,
  tick = false,
  label,
  disabled = false,
  onChange
}: {
  id?: string;
  checked: boolean;
  mixed?: boolean;
  round?: boolean;
  tick?: boolean;
  label: string;
  disabled?: boolean;
  onChange: (checked: boolean) => void
}) {
  const ref = useRef<HTMLInputElement>(null)
  useEffect(() => { if (ref.current) ref.current.indeterminate = mixed }, [mixed])
  return <input ref={
    ref
  }
    id={
    id
  }
    type="checkbox"
    className={
    `rr-cb${round ? ' rr-cr-round' : ''}${tick ? ' rr-cr-tick' : ''}`
  }
    checked={
    checked
  }
    data-mixed={
    mixed ? '' : undefined
  }
    disabled={
    disabled
  }
    aria-label={
    label
  }
    onChange={
    event => onChange(event.currentTarget.checked)
  } />
}
