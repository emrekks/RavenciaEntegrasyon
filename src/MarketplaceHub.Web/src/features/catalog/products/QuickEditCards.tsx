import { useEffect, useRef, type CSSProperties, type ReactNode } from 'react'
import { onPhoneScreen } from '../../../shared/focus'
import type { HeadState, MatrixSelectionControl } from './quick-edit-selection'

// The variants of a product for every quick edit value (Stok, Maliyet, Fiyat; the list, the stock window, the bulk bar and the product
// editor's window): the value picker, one line of pills (Tümünü Seç and the sizes), then one card a colour. A card's head ticks the whole colour
// and names the value's columns ("Satış" and "Liste", "Stok", "Maliyet", "Fiyat"); each size is one row: its tick, size and barcode on the
// left, its box or boxes on the right. A row ticks its variant (a press anywhere but on a box). The cards sit side by side as far as they fit
// (a phone: one, or two when the cards are narrow), every card the same width.
// Tab goes sale, list, then the next size; Down, Up and Enter go to the same box of the next or previous size (after the last size of a card, the
// next colour's first), Left and Right at the text's edge between the two boxes of a row. Enter in a box never submits the window.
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

// What a card needs at least (px): its widest row (tick, size or barcode, the boxes) and its head (tick, the colour's name, the columns). The cards
// share one width, so a long barcode, size or colour name makes every card of the model wider, never one card only. A phone's cards are
// narrower (8 px sides, a smaller barcode).
export function cardLayout(rows: readonly MatrixLine[], sizes: readonly string[], barcodeChars: number, columns: number, boxPx: number) {
  const phone = onPhoneScreen()
  const gap = phone ? 4 : 6
  const side = phone ? 6 : 10
  const box = phone ? (boxPx <= 64 ? 54 : boxPx - 4) : boxPx
  const nameChars = Math.max(0, ...rows.map(row => row.label.length)); const sizeChars = Math.max(0, ...sizes.map(size => size.length))
  const boxes = columns * box + (columns - 1) * gap
  const tick = phone ? 23 : 25
  const info = tick + Math.max(sizeChars * 7.6, barcodeChars * (phone ? 5.7 : 6.2))
  const head = tick + Math.min(nameChars * 7.2, 200)
  const first = Math.ceil(Math.max(info, head))
  const min = 2 * side + first + gap + boxes
  // How many cards a row holds at most: a price card (two boxes) two, three with five colours or more; a narrow card (one box) up to four.
  const max = columns > 1 ? (rows.length >= 5 ? 3 : 2) : 4
  return { min, max, first, box }
}

export function QuickEditCards<T>({ rows, sizes, cells, idOf, labelOf, barcodeOf, selection, renderCell, caption, head, heads, boxPx }: {
  rows: readonly MatrixLine[]
  sizes: readonly string[]
  cells: ReadonlyMap<string, T[]>
  idOf: (item: T) => string
  labelOf: (item: T) => string
  barcodeOf?: (item: T) => string | null | undefined
  selection: MatrixSelectionControl
  // The box or boxes of one row; each carries data-mr (the row's number over all cards) and, with two, data-ms (0 sale, 1 list).
  renderCell: (item: T, position: MatrixPosition) => ReactNode
  caption: string
  // Shown above the pills: the value picker.
  head?: ReactNode
  // The value's column titles over the boxes: ["Stok"], ["Satış", "Liste"].
  heads: readonly string[]
  boxPx: number
}) {
  const list = useRef<HTMLDivElement>(null)
  useEffect(() => {
    const element = list.current
    if (!element) return
    const move = (event: globalThis.KeyboardEvent) => {
      const input = event.target as HTMLInputElement
      if (!(input instanceof HTMLInputElement) || input.dataset.mr === undefined) return
      const key = event.key
      if (key !== 'ArrowUp' && key !== 'ArrowDown' && key !== 'ArrowLeft' && key !== 'ArrowRight' && key !== 'Enter') return
      // Left and right move the caret first; only at an edge of the text they pass to the other box of the row.
      const atStart = input.selectionStart == null || input.selectionStart === 0
      const atEnd = input.selectionEnd == null || input.selectionEnd === input.value.length
      if ((key === 'ArrowLeft' && !atStart) || (key === 'ArrowRight' && !atEnd)) return
      event.preventDefault()
      const row = Number(input.dataset.mr); const box = input.dataset.ms === undefined ? null : Number(input.dataset.ms)
      const at = (r: number, b: number | null) => element.querySelector<HTMLInputElement>(`input[data-mr="${r}"]${b === null ? '' : `[data-ms="${b}"]`}`)
      const next = key === 'ArrowLeft' || key === 'ArrowRight' ? (box === null ? null : at(row, box + (key === 'ArrowRight' ? 1 : -1))) : at(row + (key === 'ArrowUp' ? -1 : 1), box)
      if (next) { next.focus(); next.select?.() }
    }
    // On a phone the keyboard covers the lower half: the box in focus is brought to the middle of the visible area.
    const reveal = (event: FocusEvent) => {
      const target = event.target
      if (target instanceof HTMLInputElement && target.dataset.mr !== undefined && onPhoneScreen()) window.setTimeout(() => target.scrollIntoView({ block: 'center', behavior: 'smooth' }), 250)
    }
    element.addEventListener('keydown', move)
    element.addEventListener('focusin', reveal)
    return () => { element.removeEventListener('keydown', move); element.removeEventListener('focusin', reveal) }
  }, [])
  const barcodeChars = barcodeOf ? Math.max(0, ...[...cells.values()].flat().map(item => (barcodeOf(item) ?? '').length)) : 0
  const layout = cardLayout(rows, sizes, barcodeChars, heads.length, boxPx)
  let sequence = 0
  return <div className="rr-pc" style={{
    '--pc-min': `${layout.min}px`, '--pc-max': layout.max, '--pc-k': heads.length, '--pc-box': `${layout.box}px`, '--pc-bmax': `${Math.round(layout.box * 1.8)}px`, '--pc-info': `${layout.first}px`
  } as CSSProperties}>
    <div className="rr-pc-picker">{head}</div>
    <div className="rr-pc-chips">
      <Pill state={selection.all} label="Tüm varyantları seç" onChange={selection.tickAll}>Tümünü Seç</Pill>
      {sizes.map(size => <Pill key={size} state={selection.head('size', size)} label={`${size} bedenindeki tüm varyantları seç`} onChange={checked => selection.tickHead('size', size, checked)}>{size}</Pill>)}
    </div>
    <div className="rr-pc-grid" ref={list} role="region" aria-label={caption}>
      {rows.map(row => <div className="rr-pc-card" key={row.key} role="group" aria-label={row.label}>
        <div className="rr-pc-head">
          <label className="rr-pc-color">
            <Tick state={selection.head('color', row.key)} label={`${row.label} rengindeki tüm varyantları seç`} onChange={checked => selection.tickHead('color', row.key, checked)} />
            <b title={row.label}>{row.label}</b>
          </label>
          {heads.map(title => <span key={title} className="rr-pc-col">{title}</span>)}
        </div>
        {sizes.flatMap(size => (cells.get(matrixCellKey(row.key, size)) ?? []).map(item => {
          const on = selection.selected.has(idOf(item)); const position = { row: sequence, col: 0 }; sequence += 1
          return <label className={`rr-pc-row${on ? ' rr-on' : ''}`} key={idOf(item)}>
            <span className="rr-pc-size">
              <input type="checkbox" className="rr-cb rr-pc-tick" checked={on} aria-label={`${labelOf(item)} varyantını seç`} onChange={event => selection.pick(idOf(item), event.currentTarget.checked)} />
              <b>{size}</b>
              {barcodeOf && <BarcodeLine value={barcodeOf(item)} />}
            </span>
            {renderCell(item, position)}
          </label>
        }))}
      </div>)}
    </div>
  </div>
}

function BarcodeLine({ value }: { value: string | null | undefined }) {
  return <small className={`rr-pc-bc${value ? '' : ' rr-pc-bc-none'}`} title={value ? `Barkod: ${value}` : undefined}>{value || 'Barkod Yok'}</small>
}

// A pill of the one line under the picker: ticks (or, half ticked, ticks the rest of) a size's variants in every colour.
function Pill({ state, label, onChange, children }: { state: HeadState; label: string; onChange: (checked: boolean) => void; children: ReactNode }) {
  return <label className="rr-pc-chip">
    <input ref={element => { if (element) element.indeterminate = state === 'mixed' }} type="checkbox" checked={state === 'on'} aria-label={label} onChange={event => onChange(event.currentTarget.checked)} />
    {children}
  </label>
}

function Tick({ state, label, onChange }: { state: HeadState; label: string; onChange: (checked: boolean) => void }) {
  return <input ref={element => { if (element) element.indeterminate = state === 'mixed' }} type="checkbox" className="rr-cb rr-pc-tick" checked={state === 'on'} aria-label={label} onChange={event => onChange(event.currentTarget.checked)} />
}
