// The Varyant cell of a products row: "7 seçenek / 33 varyant" and the stock table it opens (variant-tip.ts; touch-tips.ts on touch
// screens). The owner counts the shelf with that table (16 Dec 2026): a press on a number strikes it through as counted, a second press
// takes the mark off, and closing the table clears every mark. A press on a colour's name or on its total ("Top.", the last column)
// marks the whole row, or takes the whole row off when every number of it is marked already; the name and the total are one control
// (the name is the button, the total only repeats its press for the mouse and is hidden from a screen reader). The marks live here only: nothing is stored or sent and no stock changes.
// They are kept by variant id, so a refresh of the list leaves them where they are.
import { useEffect, useRef, useState, type CSSProperties, type KeyboardEvent, type MouseEvent } from 'react'
import { HELD_ATTR, TIP_CLOSE_EVENT } from '../../../shared/touch-tips'
import { compareOptionValues, type Variant } from '../shared'
import { productVariantDisplayGroups } from './variant-display-groups'
import { closeVariantTip, openVariantTipAnchor, pinVariantTip, variantCellActivate, variantTipBlur, variantTipEnter, variantTipFocus, variantTipLeave } from './variant-tip'

const none: ReadonlySet<string> = new Set()
const isPress = (event: KeyboardEvent) => event.key === 'Enter' || event.key === ' '

// The next number (or colour name) in the arrow's direction, over the sizes a colour does not have; the table is one Tab stop.
const steps: Record<string, [row: number, column: number]> = { ArrowUp: [-1, 0], ArrowDown: [1, 0], ArrowLeft: [0, -1], ArrowRight: [0, 1] }
function moveInTable(event: KeyboardEvent<HTMLElement>) {
  const step = steps[event.key]
  const cell = event.currentTarget.closest<HTMLTableCellElement>('td, th'); const row = cell?.closest('tr')
  if (!step || !cell || !row) return
  event.preventDefault()
  for (let rowIndex = row.sectionRowIndex + step[0], column = cell.cellIndex + step[1]; ; rowIndex += step[0], column += step[1]) {
    const next = (row.parentElement as HTMLTableSectionElement).rows[rowIndex]?.cells[column]
    if (!next) return
    const number = next.querySelector<HTMLElement>('.rr-vt-n, .rr-vt-r')
    if (number) { number.focus(); return }
  }
}

const sumOf = (group: { values: ReadonlyArray<{ quantity: number }> }) => group.values.reduce((total, value) => total + value.quantity, 0)

// The browser's own tooltip only for a name that is cut short: over a whole one it covered the row below for nothing (owner, 16 Dec 2026).
function titleWhenCut(event: MouseEvent<HTMLElement>, label: string) {
  const head = event.currentTarget; const name = head.querySelector('.rr-vt-r') ?? head
  if (name.scrollWidth > name.clientWidth) head.title = label
  else head.removeAttribute('title')
}

export function ProductVariantCell({ title, productCount, variants, modelCode }: { title: string; productCount: number; variants: Variant[]; modelCode: string }) {
  const anchor = useRef<HTMLSpanElement>(null)
  const [counted, setCounted] = useState(none)
  const groups = productVariantDisplayGroups(variants)
  // Sizes across all colours, small to large (L, XL, 2XL, 3XL), not in the order the first colour happens to list them.
  const sizes = [...new Set(groups.flatMap(item => item.values.map(value => value.label)))].sort((left, right) => compareOptionValues('Beden', left, right))
  useEffect(() => {
    const host = anchor.current
    if (!host) return
    const clear = () => setCounted(none)
    host.addEventListener(TIP_CLOSE_EVENT, clear)
    // A row that leaves the list takes its open table along: a pinned one would keep every other row's shut.
    return () => { host.removeEventListener(TIP_CLOSE_EVENT, clear); if (openVariantTipAnchor() === host) closeVariantTip() }
  }, [])
  const mark = (ids: readonly string[]) => {
    setCounted(current => new Set(ids.some(id => current.has(id)) ? [...current].filter(id => !ids.includes(id)) : [...current, ...ids]))
    if (anchor.current) pinVariantTip(anchor.current)
  }

  const markRow = (ids: readonly string[], all: boolean) => {
    if (!ids.length) return
    setCounted(current => new Set(all ? [...current].filter(id => !ids.includes(id)) : [...current, ...ids]))
    if (anchor.current) pinVariantTip(anchor.current)
  }

  return <span ref={anchor} className={groups.length ? 'rr-vhover' : 'rr-vhover rr-vhover-none'} onFocus={event => variantTipFocus(event.currentTarget)}
    onBlur={event => { if (!event.currentTarget.contains(event.relatedTarget)) variantTipBlur(event.currentTarget) }}>
    <span className="rr-varcell" role="button" tabIndex={0} aria-expanded="false" aria-label={`${title}: varyantları aç`} onMouseEnter={variantTipEnter} onMouseLeave={variantTipLeave}
      onPointerDown={event => { event.currentTarget.dataset.wasOpen = document.activeElement === event.currentTarget ? '1' : '' }}
      onClick={event => variantCellActivate(event.currentTarget)}
      onKeyDown={event => { if (isPress(event)) { event.preventDefault(); variantCellActivate(event.currentTarget) } }}><b>{productCount} seçenek</b><small>{variants.length} varyant</small></span>
    {groups.length > 0 && <span className="rr-tip rr-vtip" role="group" aria-label={`${title}: varyant stokları`} {...{ [HELD_ATTR]: counted.size ? '' : undefined }} onMouseEnter={variantTipEnter} onMouseLeave={variantTipLeave}>
      {modelCode !== '—' && <span className="rr-vt-model">Model Kodu: <b>{modelCode}</b></span>}
      <table className="rr-vtab" style={{ '--vt-digits': Math.max(...groups.map(group => String(sumOf(group)).length)) } as CSSProperties}>
        <thead><tr><th scope="col" />{sizes.map(size => <th scope="col" key={size}>{size}</th>)}<th scope="col" className="rr-vt-sum" aria-label="Toplam" title="Toplam"><span>Top.</span></th></tr></thead>
        <tbody>{groups.map((group, row) => {
          const ids = group.values.flatMap(value => value.ids)
          const marked = ids.filter(id => counted.has(id)).length
          const state = marked === 0 ? 'false' : marked === ids.length ? 'true' : 'mixed'
          const sum = sumOf(group)
          const press = () => markRow(ids, state === 'true')
          return <tr key={group.label}><th onMouseEnter={event => titleWhenCut(event, group.label)}>{ids.length ? <span className="rr-vt-r" role="button" tabIndex={-1} aria-pressed={state === 'mixed' ? 'mixed' : state === 'true'} data-counted={state}
            aria-label={`${group.label}, toplam ${sum} adet, ${state === 'true' ? 'sayıldı, işareti kaldır' : 'satırı sayıldı işaretle'}`}
            onClick={event => { event.stopPropagation(); press() }}
            onKeyDown={event => { if (isPress(event)) { event.preventDefault(); press() } else moveInTable(event) }}>{group.label}</span> : group.label}</th>{sizes.map(size => {
          const value = group.values.find(entry => entry.label === size)
          if (!value) return <td key={size} className="rr-none"><span className="rr-vt-x">—</span></td>
          const on = value.ids.some(id => counted.has(id))
          return <td key={size} className={value.quantity === 0 ? 'rr-empty' : value.quantity < 5 ? 'rr-low' : undefined}>
            <span className="rr-vt-n" role="button" tabIndex={row === 0 && value === group.values[0] ? 0 : -1} aria-pressed={on} aria-label={`${group.label} ${size}, ${value.quantity} adet${on ? ', sayıldı' : ''}`}
              onClick={event => { event.stopPropagation(); mark(value.ids) }}
              onKeyDown={event => { if (isPress(event)) { event.preventDefault(); mark(value.ids) } else moveInTable(event) }}>{value.quantity}</span>
          </td>
        })}<td className={sum === 0 ? 'rr-vt-sum rr-empty' : 'rr-vt-sum'}>
            <span className="rr-vt-tot" aria-hidden="true" data-counted={state} onClick={event => { event.stopPropagation(); press() }}><span>{sum}</span></span>
          </td></tr>
        })}</tbody>
      </table>
    </span>}
  </span>
}
