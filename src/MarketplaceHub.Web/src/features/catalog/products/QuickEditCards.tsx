import { useEffect, useLayoutEffect, useMemo, useRef, useState, type CSSProperties, type ReactNode } from 'react'
import { onPhoneScreen } from '../../../shared/focus'
import type { Axis, HeadState, MatrixSelectionControl } from './quick-edit-selection'
import { useNearBlocks } from './use-near-blocks'

// The variants of a product for every quick edit value (Stok, Maliyet, Fiyat; the list, the stock window, the bulk bar and the product
// editor's window): the value picker, one line of pills (Tümü and the sizes), then one card a colour. A card's head ticks the whole colour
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

// A list of more rows than this draws only the blocks near the screen (use-near-blocks.ts); a single model (the largest has 104) is drawn whole.
export const drawnWholeUpTo = 120
export const blockRows = 12
type CardRow<T> = { item: T; size: string; row: number }
// The cards with their rows in order, each numbered over all cards (data-mr), cut into blocks of blockRows; blocks are numbered over all cards too.
export function cardsOf<T>(rows: readonly MatrixLine[], sizes: readonly string[], cells: ReadonlyMap<string, T[]>) {
  let count = 0; let blocks = 0
  const cards = rows.map(line => {
    const own: Array<CardRow<T>> = sizes.flatMap(size => (cells.get(matrixCellKey(line.key, size)) ?? []).map(item => ({ item, size, row: count++ })))
    return { line, blocks: Array.from({ length: Math.ceil(own.length / blockRows) }, (_, index) => ({ at: blocks++, rows: own.slice(index * blockRows, (index + 1) * blockRows) })) }
  })
  return { cards, count }
}

// What a phone measured on screen (px): the widest text of each value column in its own font (as shown or as typed), the widest colour name and
// the first column title. A computer's cards measure only the title (the colour's name may run to it); its boxes are wide enough for every number the window can hold.
export type Measured = { values: readonly number[]; name: number; title: number }

// What a card needs at least (px): its widest row (tick, size or barcode, the boxes) and its head (tick, the colour's name, the columns). The cards
// share one width, so a long barcode, size or colour name makes every card of the model wider, never one card only. A phone's cards are
// narrower (6 px sides, a smaller barcode); there a box is never narrower than its longest value plus its 6 px sides (a number is never cut): a longer
// value (5 digits, 999.999,99, a longer text typed) widens every box and so every card, and the cards that no longer fit drop a column. The colour's
// name may run to where the column title starts, so the head asks only for what the row below does not give it.
export function cardLayout(rows: readonly MatrixLine[], sizes: readonly string[], barcodeChars: number, columns: number, boxPx: number, measured?: Measured) {
  const phone = onPhoneScreen()
  const gap = phone ? 4 : 6
  const side = phone ? 6 : 10
  const base = phone ? (boxPx <= 64 ? 54 : boxPx - 4) : boxPx
  const boxes = Array.from({ length: columns }, (_, column) => phone && measured?.values[column] ? Math.max(base, Math.ceil(measured.values[column]) + 15) : base)
  const nameChars = Math.max(0, ...rows.map(row => row.label.length)); const sizeChars = Math.max(0, ...sizes.map(size => size.length))
  const boxesPx = boxes.reduce((sum, box) => sum + box, 0) + (columns - 1) * gap
  const tick = phone ? 22 : 25
  const info = tick + Math.max(sizeChars * 7.6, barcodeChars * (phone ? 7.6 : 6.2))
  const name = Math.min(phone && measured?.name ? Math.ceil(measured.name) + 1 : nameChars * 7.2, 200)
  const head = tick + name - (phone ? Math.max(0, gap + boxes[0] - (measured?.title || 47)) : 0)
  const first = Math.ceil(Math.max(info, head))
  const min = 2 * side + first + gap + boxesPx
  // How many cards a row holds at most: a price card (two boxes) two, three with five colours or more; a narrow card (one box) up to four.
  const max = columns > 1 ? (rows.length >= 5 ? 3 : 2) : 4
  // The row's grid: the name and size first (on a phone it gives way when the card is narrower than the window), then the boxes.
  const tracks = boxes.map(box => `minmax(${box}px, ${Math.round(box * 1.8)}px)`).join(' ')
  const cols = phone ? `minmax(max(0px, min(${first}px, calc(100% - ${gap + boxesPx}px))), 1fr) ${tracks}` : `minmax(${first}px, 1fr) ${tracks}`
  return { min, max, cols }
}

// A text's width in the font of the element it sits in; measured in a shadow tree so that no style of the page changes it (a phone page enlarges text of its own accord).
function textWidth(host: HTMLElement, probe: HTMLElement, element: HTMLElement, text: string) {
  const style = getComputedStyle(element)
  probe.style.cssText = `white-space:pre;font-family:${style.fontFamily};font-size:${style.fontSize};font-weight:${style.fontWeight};font-style:${style.fontStyle};font-variant-numeric:${style.fontVariantNumeric};letter-spacing:${style.letterSpacing}`
  probe.textContent = text
  return host.getBoundingClientRect().width
}

export function QuickEditCards<T>({ rows, sizes, cells, idOf, labelOf, barcodeOf, barcodeChars = 0, selection, renderCell, caption, head, heads, boxPx, texts }: {
  rows: readonly MatrixLine[]
  sizes: readonly string[]
  cells: ReadonlyMap<string, T[]>
  idOf: (item: T) => string
  labelOf: (item: T) => string
  // The longest barcode's length over every row; a list without barcodes leaves it out with barcodeOf.
  barcodeChars?: number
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
  // The values a column can show, for the rows a long list has not drawn: a phone's boxes are as wide from the start as they will have to be.
  texts?: ReadonlyArray<readonly string[]>
}) {
  const list = useRef<HTMLDivElement>(null)
  const root = useRef<HTMLDivElement>(null)
  const [measured, setMeasured] = useState<Measured>({ values: [], name: 0, title: 0 })
  const plan = useMemo(() => cardsOf(rows, sizes, cells), [rows, sizes, cells])
  const near = useNearBlocks(list, plan.count > drawnWholeUpTo, plan, renderCell)
  useLayoutEffect(() => {
    if (!root.current) return
    const phone = onPhoneScreen()
    const host = document.createElement('span'); host.style.cssText = 'position:absolute;left:-9999px;top:0;visibility:hidden'
    const probe = document.createElement('span'); host.attachShadow({ mode: 'open' }).appendChild(probe); document.body.appendChild(host)
    const values: number[] = []
    // Each text is measured once a column and box kind, its digits as zeros (the boxes' digits all have one width): a measure lays the page out,
    // and one for each of 3.960 boxes at every render was most of a phone's freeze.
    const seen = new Set<string>()
    for (const element of phone ? root.current.querySelectorAll<HTMLElement>('.rr-mx-in, .rr-mx-follow') : []) {
      const typed = element instanceof HTMLInputElement
      const column = typed ? Number(element.dataset.ms ?? 0) : Math.max(0, [...(element.parentElement?.classList.contains('rr-mx-pair') ? element.parentElement.children : [element])].indexOf(element))
      const fresh = (text: string) => { const shape = text.replace(/\d/g, '0'); const key = `${column}|${typed}|${shape}`; if (seen.has(key)) return ''; seen.add(key); return shape }
      for (const text of [typed ? element.value : element.textContent ?? '', ...(seen.has(`${column}|${typed}`) ? [] : texts?.[column] ?? [])].map(fresh)) if (text) values[column] = Math.max(values[column] ?? 0, textWidth(host, probe, element, text))
      seen.add(`${column}|${typed}`)
    }
    host.remove()
    const name = !phone ? 0 : Math.max(0, ...[...root.current.querySelectorAll<HTMLElement>('.rr-pc-color > b')].map(element => element.scrollWidth))
    const title = root.current.querySelector<HTMLElement>('.rr-pc-col')?.offsetWidth ?? 0
    const next = { values: values.map(value => Math.ceil(value)), name, title }
    if (JSON.stringify(next) !== JSON.stringify(measured)) setMeasured(next)
    // renderCell is new at every render of the window, so a value typed (or a page of values read) is measured again.
  }, [measured, renderCell, texts])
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
  const layout = cardLayout(rows, sizes, barcodeChars, heads.length, boxPx, measured)
  const all = (axis: Axis, keys: readonly string[]) => <Pill state={selection.axis(axis, keys.length)}
    label={`Tüm ${axis === 'color' ? 'renkleri' : 'bedenleri'} seç`} onChange={checked => selection.tickAxis(axis, checked ? keys : [])} command>Tümü</Pill>
  return <div className="rr-pc" ref={root} style={{
    '--pc-min': `${layout.min}px`, '--pc-max': layout.max, '--pc-cols': layout.cols, '--pc-t': `${measured.title}px`
  } as CSSProperties}>
    <div className="rr-pc-picker">{head}</div>
    <div className="rr-pc-pills">
      {rows.length > 1 && <div className="rr-pc-chips rr-pc-chips-color">
        {all('color', rows.map(row => row.key))}
        {rows.map(row => <Pill key={row.key} state={selection.head('color', row.key)} label={`${row.label} rengindeki tüm varyantları seç`} onChange={checked => selection.tickHead('color', row.key, checked)}>{row.label}</Pill>)}
      </div>}
      <div className="rr-pc-chips">
        {all('size', sizes)}
        {sizes.map(size => <Pill key={size} state={selection.head('size', size)} label={`${size} bedenindeki tüm varyantları seç`} onChange={checked => selection.tickHead('size', size, checked)}>{size}</Pill>)}
      </div>
    </div>
    <div className="rr-pc-grid" ref={list} role="region" aria-label={caption}>
      {plan.cards.map(({ line: row, blocks }) => <div className="rr-pc-card" key={row.key} role="group" aria-label={row.label}>
        <div className="rr-pc-head">
          <label className="rr-pc-color">
            <Tick state={selection.head('color', row.key, true)} label={`${row.label} rengindeki tüm varyantları seç`} onChange={checked => selection.tickHead('color', row.key, checked)} />
            <b title={row.label}>{row.label}</b>
          </label>
          {heads.map((title, index) => <span key={title} className="rr-pc-col" style={{ gridColumn: index + 2 }}>{title}</span>)}
        </div>
        {blocks.map(block => <div key={block.at} data-block={block.at} style={near.drawn(block.at) ? undefined : { height: near.heightOf(block.rows.length) }}>
          {near.drawn(block.at) && block.rows.map(({ item, size, row: number }) => {
            const on = selection.selected.has(idOf(item))
            return <label className={`rr-pc-row${on ? ' rr-on' : ''}`} key={idOf(item)}>
              <span className="rr-pc-size">
                <input type="checkbox" className="rr-cb rr-pc-tick" checked={on} aria-label={`${labelOf(item)} varyantını seç`} onChange={event => selection.pick(idOf(item), event.currentTarget.checked)} />
                <b>{size}</b>
                {barcodeOf && <BarcodeLine value={barcodeOf(item)} />}
              </span>
              {renderCell(item, { row: number, col: 0 })}
            </label>
          })}
        </div>)}
      </div>)}
    </div>
  </div>
}

function BarcodeLine({ value }: { value: string | null | undefined }) {
  return <small className={`rr-pc-bc${value ? '' : ' rr-pc-bc-none'}`} title={value ? `Barkod: ${value}` : undefined}>{value || 'Barkod Yok'}</small>
}

// A pill of the lines under the picker (colours above, sizes below; one line when the model has one colour):
// ticks (or, half ticked, ticks the rest of) a colour's variants in every size, or a size's in every colour, exactly as the box in a card's head does.
// `command`: "Tümü", the select-all command chip: neutral (no fill, muted text, a small icon, a thin line after it), a subtle tick when the whole row is selected.
function Pill({ state, label, onChange, children, command = false }: { state: HeadState; label: string; onChange: (checked: boolean) => void; children: ReactNode; command?: boolean }) {
  return <label className={`rr-pc-chip${command ? ' rr-pc-chip-all' : ''}`}>
    <input ref={element => { if (element) element.indeterminate = state === 'mixed' }} type="checkbox" checked={state === 'on'} aria-label={label} onChange={event => onChange(event.currentTarget.checked)} />
    {command && <svg className="rr-pc-chip-ic" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d={state === 'on' ? 'M3 8.5l3.2 3L13 4.8' : 'M5.5 5.5h8v8h-8zM10.5 3H3v7.5'} />
    </svg>}
    {children}
  </label>
}

function Tick({ state, label, onChange }: { state: HeadState; label: string; onChange: (checked: boolean) => void }) {
  return <input ref={element => { if (element) element.indeterminate = state === 'mixed' }} type="checkbox" className="rr-cb rr-pc-tick" checked={state === 'on'} aria-label={label} onChange={event => onChange(event.currentTarget.checked)} />
}
