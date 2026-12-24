// The Varyant cell of a products row: "7 seçenek / 33 varyant" (seçenek counts the colours, the table's rows, not the product cards) and the stock table it opens (variant-tip.ts; touch-tips.ts on touch
// screens). A press on a colour's name marks its whole row, a second press takes the mark off; the numbers and "Toplam" mark nothing. Marks live on screen only and go with the table.
// A stock is edited in place, as in the list's quick edit (QuickStockInput: the old count stays faded and typing writes over it): a mouse click or Enter opens a number, on a touch screen
// a long press does (a tap does nothing). Kaydet writes the changed counts through the quick edit's own write (saveVariantStockSets, compare-and-set) and leaves the table open;
// a refused count keeps what was typed and says why. A number that adds up several variants is not edited here. With a count not saved, every way out asks first.
import { useCallback, useEffect, useLayoutEffect, useRef, useState, type KeyboardEvent, type MouseEvent, type PointerEvent } from 'react'
import { flushSync } from 'react-dom'
import { UiIcon } from '../../../shared/components/UiIcon'
import { useSubmitLock } from '../../../shared/hooks/useSubmitLock'
import type { NotificationContext } from '../../../shared/notifications'
import { GUARD_ATTR, HELD_ATTR, TIP_CLOSE_EVENT, TIP_GUARD_EVENT, closeTouchTip } from '../../../shared/touch-tips'
import { compareOptionValues, type Variant } from '../shared'
import { parseStockInput, saveVariantStockSets, type VariantStockSet } from '../variant-stock-set'
import { quickStockCellValue, type SavedStock } from './quick-edit-products'
import { QuickStockInput } from './quick-edit-price-parts'
import { amountAskedAgain, useStockDrafts } from './quick-edit-stock-drafts'
import { productVariantDisplayGroups } from './variant-display-groups'
import { closeVariantTip, openVariantTipAnchor, variantCellActivate } from './variant-tip'

const LONG_PRESS_MS = 450
const PRESS_SLOP = 8
const invalidStock = 'Stok 0 veya daha büyük bir tam sayı olmalı.'
const isPress = (event: KeyboardEvent) => event.key === 'Enter' || event.key === ' '
const isFinger = (type: string | undefined) => type === 'touch' || type === 'pen'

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

// The browser's own tooltip only for a name that is cut short: over a whole one it covered the row below for nothing (owner, 16 Dec 2026).
function titleWhenCut(event: MouseEvent<HTMLElement>, label: string) {
  const head = event.currentTarget; const name = head.querySelector('.rr-vt-r') ?? head
  if (name.scrollWidth > name.clientWidth) head.title = label
  else head.removeAttribute('title')
}

type Props = {
  title: string; productId: string; variants: Variant[]; modelCode: string
  onSaved: () => Promise<unknown>
  onResult?: (title: string, message: string, kind: 'success' | 'error', context?: NotificationContext) => void
}

export function ProductVariantCell({ title, productId, variants, modelCode, onSaved, onResult }: Props) {
  const anchor = useRef<HTMLSpanElement>(null)
  const [marked, setMarked] = useState<ReadonlySet<string>>(() => new Set())
  const [editing, setEditing] = useState<string | null>(null)
  const [armed, setArmed] = useState<string | null>(null)
  const [asking, setAsking] = useState(false)
  const [saving, setSaving] = useState(false)
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [message, setMessage] = useState<{ text: string; bad?: boolean } | null>(null)
  const saveOnce = useSubmitLock()
  // The box takes the focus as it is drawn: inside the press that opened it.
  const focusBox = useCallback((box: HTMLInputElement | null) => box?.focus(), [])
  const byId = new Map(variants.map(variant => [variant.id, variant]))
  const savedStocks = useRef(new Map<string, SavedStock>())
  // The stock a number shows: the one the list read last, or the one saved here until the list is read again.
  const shownOf = (id: string) => quickStockCellValue(byId.get(id)?.onHand ?? 0, savedStocks.current.get(id) ?? null).value
  const stock = useStockDrafts(shownOf)
  const { revertAll } = stock
  const groups = productVariantDisplayGroups(variants)
  // Sizes across all colours, small to large (L, XL, 2XL, 3XL), not in the order the first colour happens to list them.
  const sizes = [...new Set(groups.flatMap(item => item.values.map(value => value.label)))].sort((left, right) => compareOptionValues('Beden', left, right))
  const invalid = [...stock.entries.values()].some(entry => parseStockInput(entry.value).kind !== 'value')

  const reset = useCallback(() => { setMarked(new Set()); setEditing(null); setArmed(null); setAsking(false); setErrors({}); setMessage(null); revertAll() }, [revertAll])
  useEffect(() => {
    const host = anchor.current
    if (!host) return
    const ask = (event: Event) => { event.preventDefault(); setAsking(true) }
    host.addEventListener(TIP_CLOSE_EVENT, reset)
    host.addEventListener(TIP_GUARD_EVENT, ask)
    return () => { host.removeEventListener(TIP_CLOSE_EVENT, reset); host.removeEventListener(TIP_GUARD_EVENT, ask) }
  }, [reset])
  // A row that leaves the list takes its open table along.
  useEffect(() => {
    const host = anchor.current
    return () => { if (openVariantTipAnchor() === host) closeVariantTip(true) }
  }, [])

  // After Enter or Escape the focus is back on the number the keyboard was on.
  const refocus = useRef<string | null>(null)
  useLayoutEffect(() => {
    if (editing !== null || refocus.current === null) return
    anchor.current?.querySelector<HTMLElement>(`[data-vt="${refocus.current}"]`)?.focus()
    refocus.current = null
  }, [editing])

  const close = (fromKeyboard: boolean) => {
    if (fromKeyboard) anchor.current?.querySelector<HTMLElement>('.rr-varcell')?.focus({ preventScroll: true })
    closeTouchTip(true)
    closeVariantTip(true)
  }
  const edit = (ids: readonly string[]) => {
    if (ids.length === 1) { setMessage(null); setEditing(ids[0]) }
    else setMessage({ text: `Bu sayı ${ids.length} varyantın toplamı; stoklarını Ürünü Düzenle ekranından değiştirin.` })
  }

  // A finger opens a number only after it has rested on it: armed by the timer (or the browser's own long-press menu), opened as it lifts,
  // inside the gesture, so the phone brings its keyboard up.
  const press = useRef<{ type?: string; x: number; y: number; timer?: number; armed?: boolean }>({ x: 0, y: 0 })
  const letGo = () => { window.clearTimeout(press.current.timer); press.current.armed = false; setArmed(null) }
  const arm = (id: string) => { window.clearTimeout(press.current.timer); press.current.armed = true; setArmed(id) }
  const pressProps = (ids: readonly string[]) => ({
    onPointerDown: (event: PointerEvent) => {
      letGo()
      press.current = { type: event.pointerType, x: event.clientX, y: event.clientY }
      if (isFinger(event.pointerType)) press.current.timer = window.setTimeout(() => arm(ids[0]), LONG_PRESS_MS)
    },
    onPointerMove: (event: PointerEvent) => { if (Math.hypot(event.clientX - press.current.x, event.clientY - press.current.y) > PRESS_SLOP) letGo() },
    onPointerUp: () => { const open = press.current.armed; letGo(); if (open) flushSync(() => edit(ids)) },
    onPointerCancel: letGo,
    onContextMenu: (event: MouseEvent) => { event.preventDefault(); if (isFinger(press.current.type)) arm(ids[0]) },
    onClick: () => { if (!isFinger(press.current.type)) edit(ids) }
  })

  const placeOf = (id: string) => {
    for (const group of groups) for (const value of group.values) if (value.ids.includes(id)) return { color: group.label, size: value.label }
    return { color: '', size: '' }
  }
  async function save() {
    if (invalid || !stock.count || !saveOnce.take()) return
    setSaving(true); setErrors({}); setMessage(null); setAsking(false)
    try {
      const updates: VariantStockSet[] = []; const same: string[] = []
      for (const [id, entry] of stock.entries) {
        const variant = byId.get(id); const parsed = parseStockInput(entry.value)
        if (!variant || parsed.kind !== 'value') continue
        // "05" over 5 changes nothing: that draft leaves.
        if (parsed.value === Number(entry.original)) same.push(id)
        else updates.push({ variantId: id, sku: variant.sku, onHand: parsed.value, expectedOnHand: Number(entry.original), ...(stock.isAmount(id) ? { relative: true } : {}) })
      }
      const result = await saveVariantStockSets(updates, 'Hızlı varyant stok düzenleme')
      for (const saved of result.saved) savedStocks.current.set(saved.variantId, { value: saved.onHand, previousOnHand: byId.get(saved.variantId)?.onHand ?? saved.expectedOnHand })
      stock.remove([...same, ...result.saved.map(saved => saved.variantId)])
      const askedAgain = stock.keepFailed(result.failed, stock.entries)
      const refused: Record<string, string> = {}
      for (const failed of result.failed) {
        refused[failed.variantId] = askedAgain.has(failed.variantId) ? amountAskedAgain : failed.message
        if (failed.stale) savedStocks.current.delete(failed.variantId)
      }
      setErrors(refused)
      if (result.failed.length) {
        const reasons = result.failed.slice(0, 3).map(failed => `${placeOf(failed.variantId).color} ${placeOf(failed.variantId).size}: ${refused[failed.variantId]}`).join('; ')
        const text = `${result.saved.length ? `${result.saved.length} kaydedildi, ` : ''}${result.failed.length} stok kaydedilemedi. ${reasons}`
        setMessage({ text, bad: true })
        onResult?.('Hızlı Düzenleme Tamamlanamadı', text, 'error')
      } else if (result.saved.length) {
        setMessage({ text: `${result.saved.length} varyantın stoğu kaydedildi.` })
        const report = (await import('./quick-edit-report')).quickEditSaveReport({ product: { id: productId, modelCode: modelCode === '—' ? '' : modelCode, title },
          stock: result.saved.map(saved => ({ id: saved.variantId, before: saved.expectedOnHand, after: saved.onHand })), price: [],
          info: id => ({ ...placeOf(id), barcode: byId.get(id)?.barcode ?? null, sku: byId.get(id)?.sku ?? '' }),
          order: groups.flatMap(group => group.values.flatMap(value => value.ids)), id: `${Date.now()}-${Math.random().toString(36).slice(2, 8)}` })
        onResult?.('Stok Kaydedildi', report.message, 'success', { operation: 'Hızlı Düzenleme', changes: report.changes, target: report.target, groupKey: report.groupKey })
      }
    } finally {
      await onSaved().catch(() => undefined)
      saveOnce.release(); setSaving(false)
    }
  }

  const held = marked.size > 0 || stock.count > 0 || editing !== null
  const note = saving ? { text: 'Kaydediliyor…', bad: false } : invalid ? { text: invalidStock, bad: true } : message

  return <span ref={anchor} className={groups.length ? 'rr-vhover' : 'rr-vhover rr-vhover-none'}>
    {/* No focus from a mouse or a finger (preventDefault), so no ring is left around the pill; the keyboard keeps its ring. */}
    <span className="rr-varcell" role="button" tabIndex={0} aria-expanded="false" aria-label={`${title}: varyantları aç`}
      onMouseDown={event => event.preventDefault()}
      onClick={event => variantCellActivate(event.currentTarget)}
      onKeyDown={event => { if (isPress(event)) { event.preventDefault(); variantCellActivate(event.currentTarget) } }}><b>{groups.length} seçenek</b><small>{variants.length} varyant</small></span>
    {groups.length > 0 && <span className="rr-tip rr-vtip" role="group" aria-label={`${title}: varyant stokları`} {...{ [HELD_ATTR]: held ? '' : undefined, [GUARD_ATTR]: stock.count ? '' : undefined }}>
      <div className="rr-vt-head">
        <div className="rr-vt-bar">
          {modelCode !== '—' && <span className="rr-vt-model">Model Kodu: <b>{modelCode}</b></span>}
          <button type="button" className="rr-btn rr-primary rr-vt-save" disabled={saving || invalid || !stock.count} onClick={() => void save()}>Kaydet</button>
          <button type="button" className="rr-btn rr-vt-close" aria-label="Kapat" title="Kapat" onClick={event => { if (stock.count) setAsking(true); else close(event.detail === 0) }}><UiIcon name="close" /></button>
        </div>
        {asking && stock.count > 0 ? <div className="rr-vt-ask" role="alert"><span>Kapatırsanız {stock.count} değişiklik silinir.</span>
          <button type="button" className="rr-btn" onClick={() => setAsking(false)}>Düzenlemeye Dön</button>
          <button type="button" className="rr-btn rr-danger" onClick={event => close(event.detail === 0)}>Sil ve Kapat</button></div>
          : note && <span className={note.bad ? 'rr-vt-msg rr-bad' : 'rr-vt-msg'} role="status">{note.text}</span>}
      </div>
      <div className="rr-vt-scroll">
        <table className="rr-vtab">
          <thead><tr><th scope="col" />{sizes.map(size => <th scope="col" key={size}>{size}</th>)}<th scope="col" className="rr-vt-sum"><span>Toplam</span></th></tr></thead>
          <tbody>{groups.map((group, row) => {
            const on = marked.has(group.label)
            // The count shown for each size: a single variant's carries a save of this window.
            const quantityOf = (value: { ids: string[]; quantity: number }) => value.ids.length === 1 ? shownOf(value.ids[0]) : value.quantity
            const sum = group.values.reduce((total, value) => total + quantityOf(value), 0)
            const toggle = () => setMarked(current => new Set(current.has(group.label) ? [...current].filter(label => label !== group.label) : [...current, group.label]))
            return <tr key={group.label} className={on ? 'rr-vt-on' : undefined}><th onMouseEnter={event => titleWhenCut(event, group.label)}>{group.values.length ? <span className="rr-vt-r" role="button" tabIndex={-1} aria-pressed={on}
              aria-label={`${group.label}, toplam ${sum} adet, ${on ? 'işaretli, işareti kaldır' : 'satırı işaretle'}`}
              onClick={toggle}
              onKeyDown={event => { if (isPress(event)) { event.preventDefault(); toggle() } else moveInTable(event) }}>{group.label}</span> : group.label}</th>{sizes.map(size => {
              const value = group.values.find(entry => entry.label === size)
              if (!value) return <td key={size} className="rr-none"><span className="rr-vt-x">—</span></td>
              const id = value.ids[0]
              const quantity = quantityOf(value)
              const draft = value.ids.length === 1 ? stock.get(id)?.value : undefined
              const error = draft !== undefined && parseStockInput(draft).kind !== 'value' ? invalidStock : errors[id]
              const name = `${group.label} ${size}`
              const revert = () => { stock.revert(id); setErrors(current => ({ ...current, [id]: '' })) }
              return <td key={size} className={quantity === 0 ? 'rr-empty' : quantity < 5 ? 'rr-low' : undefined}>
                {editing === id ? <QuickStockInput className="rr-in rr-num rr-vt-in" ref={focusBox} size={3} aria-label={`${name} stok`} aria-invalid={error ? true : undefined} title={error || undefined} value={draft ?? String(quantity)}
                  onValue={text => { setMessage(null); setErrors(current => ({ ...current, [id]: '' })); stock.set(id, text, quantity) }}
                  onBlur={() => { if (draft?.trim() === '') revert(); setEditing(null) }}
                  onKeyDown={event => {
                    if (event.key === 'Enter') { event.preventDefault(); refocus.current = id; event.currentTarget.blur() }
                    // Escape takes back this count only; the table stays.
                    else if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); revert(); refocus.current = id; setEditing(null) }
                  }} />
                  : <span className={`rr-vt-n${draft !== undefined ? ' rr-draft' : ''}${armed === id ? ' rr-armed' : ''}${error ? ' rr-bad' : ''}`} role="button" data-vt={id} tabIndex={row === 0 && value === group.values[0] ? 0 : -1}
                    aria-label={`${name}, ${draft ?? quantity} adet${draft !== undefined ? ', kaydedilmedi' : ''}`}
                    title={error || (value.ids.length > 1 ? `${value.ids.length} varyantın toplamı` : draft !== undefined ? `Kaydedilmedi, kayıtlı stok: ${quantity}` : undefined)}
                    {...pressProps(value.ids)}
                    onKeyDown={event => { if (isPress(event)) { event.preventDefault(); edit(value.ids) } else moveInTable(event) }}>{draft ?? quantity}</span>}
              </td>
            })}<td className={sum === 0 ? 'rr-vt-sum rr-empty' : 'rr-vt-sum'}><span className="rr-vt-tot">{sum}</span></td></tr>
          })}</tbody>
        </table>
      </div>
    </span>}
  </span>
}
