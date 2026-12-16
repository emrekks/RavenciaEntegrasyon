// The Varyant cell of a products row: "7 seçenek / 33 varyant" and the stock table it opens (variant-tip.ts; touch-tips.ts on touch
// screens). The owner counts the shelf with that table (16 Dec 2026): a press on a number strikes it through as counted, a second press
// takes the mark off, and closing the table clears every mark. The marks live here only: nothing is stored or sent and no stock changes.
// They are kept by variant id, so a refresh of the list leaves them where they are.
import { useEffect, useRef, useState, type KeyboardEvent } from 'react'
import { HELD_ATTR, TIP_CLOSE_EVENT } from '../../../shared/touch-tips'
import { compareOptionValues, type Variant } from '../shared'
import { productVariantDisplayGroups } from './variant-display-groups'
import { closeVariantTip, openVariantTipAnchor, pinVariantTip, variantCellActivate, variantTipBlur, variantTipEnter, variantTipFocus, variantTipLeave } from './variant-tip'

const none: ReadonlySet<string> = new Set()
const isPress = (event: KeyboardEvent) => event.key === 'Enter' || event.key === ' '

// The next number in the arrow's direction, over the sizes a colour does not have; the table is one Tab stop.
const steps: Record<string, [row: number, column: number]> = { ArrowUp: [-1, 0], ArrowDown: [1, 0], ArrowLeft: [0, -1], ArrowRight: [0, 1] }
function moveInTable(event: KeyboardEvent<HTMLElement>) {
  const step = steps[event.key]
  const cell = event.currentTarget.closest('td'); const row = cell?.closest('tr')
  if (!step || !cell || !row) return
  event.preventDefault()
  for (let rowIndex = row.sectionRowIndex + step[0], column = cell.cellIndex + step[1]; ; rowIndex += step[0], column += step[1]) {
    const next = (row.parentElement as HTMLTableSectionElement).rows[rowIndex]?.cells[column]
    if (!next) return
    const number = next.querySelector<HTMLElement>('.rr-vt-n')
    if (number) { number.focus(); return }
  }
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

  return <span ref={anchor} className={groups.length ? 'rr-vhover' : 'rr-vhover rr-vhover-none'} onFocus={event => variantTipFocus(event.currentTarget)}
    onBlur={event => { if (!event.currentTarget.contains(event.relatedTarget)) variantTipBlur(event.currentTarget) }}>
    <span className="rr-varcell" role="button" tabIndex={0} aria-expanded="false" aria-label={`${title}: varyantları aç`} onMouseEnter={variantTipEnter} onMouseLeave={variantTipLeave}
      onPointerDown={event => { event.currentTarget.dataset.wasOpen = document.activeElement === event.currentTarget ? '1' : '' }}
      onClick={event => variantCellActivate(event.currentTarget)}
      onKeyDown={event => { if (isPress(event)) { event.preventDefault(); variantCellActivate(event.currentTarget) } }}><b>{productCount} seçenek</b><small>{variants.length} varyant</small></span>
    {groups.length > 0 && <span className="rr-tip rr-vtip" role="group" aria-label={`${title}: varyant stokları`} {...{ [HELD_ATTR]: counted.size ? '' : undefined }} onMouseEnter={variantTipEnter} onMouseLeave={variantTipLeave}>
      {modelCode !== '—' && <span className="rr-vt-model">Model Kodu: <b>{modelCode}</b></span>}
      <table className="rr-vtab">
        <thead><tr><th scope="col" />{sizes.map(size => <th scope="col" key={size}>{size}</th>)}</tr></thead>
        <tbody>{groups.map((group, row) => <tr key={group.label}><th title={group.label}>{group.label}</th>{sizes.map(size => {
          const value = group.values.find(entry => entry.label === size)
          if (!value) return <td key={size} className="rr-none">—</td>
          const on = value.ids.some(id => counted.has(id))
          return <td key={size} className={value.quantity === 0 ? 'rr-empty' : value.quantity < 5 ? 'rr-low' : undefined}>
            <span className="rr-vt-n" role="button" tabIndex={row === 0 && value === group.values[0] ? 0 : -1} aria-pressed={on} aria-label={`${group.label} ${size}, ${value.quantity} adet${on ? ', sayıldı' : ''}`}
              onClick={event => { event.stopPropagation(); mark(value.ids) }}
              onKeyDown={event => { if (isPress(event)) { event.preventDefault(); mark(value.ids) } else moveInTable(event) }}>{value.quantity}</span>
          </td>
        })}</tr>)}</tbody>
      </table>
    </span>}
  </span>
}
