// Ürünler › the selection bar's one Toplu İşlemler button and what it opens, drawn only from bulk-actions.ts (owner, 15 and 18 Dec 2026).
// Desktop: one button; its panel opens right above the bar, as wide as the bar, with a column per group (Düzenle | Pazaryeri |
// Durum | Etiket and Diğer under it), every action with its icon, name and one line of description (its reason when it is off).
// Phone: the bar's button goes to the dock's task bar (StickyActionBar), where one Toplu İşlemler button opens every group as a
// titled section in the panel's bottom sheet. The list head's Toplu İşlemler (ProductFilterBulk) opens the same panel and sheet over
// every product of the list's filter.
import { createPortal } from 'react-dom'
import { Fragment, Suspense, useCallback, useEffect, useId, useLayoutEffect, useRef, useState, type KeyboardEvent, type MouseEvent, type ReactNode, type RefObject } from 'react'
import { RrIcon } from '../../../shared/ui/rr-components'
import { useDismissable } from '../../../shared/hooks/useDismissable'
import { bulkActions, bulkGroups, bulkItemLabel, bulkItemState, bulkMegaColumns, bulkMenu, type BulkAction, type BulkContext, type BulkGroup, type BulkMenuGroup } from './bulk-actions'
import type { FilterBulkOptions } from './bulk-selection'
import { lazyPage } from '../../../shared/lazy-page'
import './selection-bar.css'

const shown = (element: HTMLElement) => typeof element.checkVisibility === 'function' ? element.checkVisibility() : true
const menuItems = (menu: HTMLElement) => [...menu.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')].filter(item => !item.disabled && shown(item))

// Up/Down walk the enabled items (round), Home/End jump; Escape and a press outside are the popover's own (useDismissable).
function moveMenuFocus(event: KeyboardEvent<HTMLElement>) {
  if (!['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key) || (event.target as Element).closest('.pbulk-filters')) return
  const items = menuItems(event.currentTarget)
  if (!items.length) return
  event.preventDefault()
  const index = items.indexOf(document.activeElement as HTMLButtonElement)
  const next = event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1 : event.key === 'ArrowDown' ? (index + 1) % items.length : (index <= 0 ? items.length - 1 : index - 1)
  items[next].focus({ preventScroll: true })
}

// One menu: the groups' items under their titles (titled: the phone sheet and Diğer on a medium bar), groups apart by a
// line. An item with a panel shows the panel in place of the list.
// head: what the list head's sheet shows above the groups (its filter line).
type MenuBodyProps = { context: BulkContext; sections: readonly BulkMenuGroup[]; titled: boolean; label: string; close: (event?: MouseEvent) => void; menuRef?: RefObject<HTMLDivElement | null>; head?: ReactNode }
function BulkMenuBody({ context, sections, titled, label, close, menuRef, head }: MenuBodyProps) {
  const ownRef = useRef<HTMLDivElement>(null)
  const ref = menuRef ?? ownRef
  const [panel, setPanel] = useState<BulkAction | null>(null)
  // Opened (or back from a panel): the first enabled item takes the focus, so the arrows and Enter work at once.
  useLayoutEffect(() => { if (!panel && ref.current) menuItems(ref.current)[0]?.focus({ preventScroll: true }) }, [panel, ref])
  if (panel?.panel) {
    const Panel = panel.panel
    return <div ref={ref} className="rr-menu pbulk-panel" role="dialog" aria-label={panel.label}><Panel context={context} close={() => close()} back={() => setPanel(null)} /></div>
  }
  return <div ref={ref} className="rr-menu pbulk-menu" role="menu" tabIndex={-1} aria-label={label} onKeyDown={moveMenuFocus}>
    {head}
    {sections.map((section, index) => <Fragment key={section.group.id}>
      {index > 0 && <hr />}
      {titled && <span className="pbulk-title" role="presentation">{section.group.label}</span>}
      {section.actions.map(action => {
        const state = bulkItemState(action, context)
        return <Fragment key={action.id}>
          {action.separated && <hr />}
          <button type="button" role="menuitem" data-action={action.id} className={action.tone === 'danger' ? 'rr-two rr-danger' : 'rr-two'} disabled={!state.enabled}
            aria-haspopup={action.panel ? 'dialog' : undefined} data-keep-open={action.panel ? '' : undefined}
            onClick={event => { if (action.panel) { setPanel(action); return } close(event); action.run(context) }}>
            <RrIcon name={action.icon} /><span><b>{bulkItemLabel(action, context)}</b><small>{state.text}</small></span>
          </button>
        </Fragment>
      })}
    </Fragment>)}
  </div>
}

// The desktop panel. Its items are the panel's own (not the phone sheet's rr-menu rows): [role="menuitem"] buttons in
// [role="group"] columns. Esc, a press outside, a chosen action and a cleared selection close it; the page behind keeps scrolling.
const itemsOf = (root: HTMLElement) => [...root.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')].filter(item => !item.disabled)

// Up/Down walk the enabled items in reading order (round), Home/End jump, Left/Right go to the same row of the next column.
function moveMegaFocus(event: KeyboardEvent<HTMLElement>) {
  if (!['ArrowDown', 'ArrowUp', 'ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return
  const items = itemsOf(event.currentTarget)
  if (!items.length) return
  event.preventDefault()
  const current = items.indexOf(document.activeElement as HTMLButtonElement)
  let target: HTMLButtonElement | undefined
  if (event.key === 'ArrowLeft' || event.key === 'ArrowRight') {
    const columns = [...event.currentTarget.querySelectorAll<HTMLElement>('.pbulk-col')]
    const from = columns.findIndex(column => column.contains(document.activeElement))
    const next = columns.map((_, index) => index).filter(index => itemsOf(columns[index]).length)
    const position = next.indexOf(from)
    if (position < 0) { target = items[0] } else {
      const column = columns[next[(position + (event.key === 'ArrowRight' ? 1 : next.length - 1)) % next.length]]
      const row = itemsOf(columns[from]).indexOf(document.activeElement as HTMLButtonElement)
      const list = itemsOf(column)
      target = list[Math.min(row, list.length - 1)]
    }
  } else {
    const index = event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1 : event.key === 'ArrowDown' ? (current + 1) % items.length : (current <= 0 ? items.length - 1 : current - 1)
    target = items[index]
  }
  target?.focus({ preventScroll: true })
}

// The groups as the panel's columns (bulkMegaColumns): groups the layout does not name go under the last column.
function megaColumns(sections: readonly BulkMenuGroup[]) {
  const named = new Set(bulkMegaColumns.flat())
  const columns = bulkMegaColumns.map(ids => ids.map(id => sections.find(entry => entry.group.id === id)).filter((entry): entry is BulkMenuGroup => Boolean(entry))).filter(column => column.length)
  const extra = sections.filter(entry => !named.has(entry.group.id))
  if (extra.length) { if (columns.length) columns[columns.length - 1] = [...columns[columns.length - 1], ...extra]; else columns.push(extra) }
  return columns
}

// The foot's line: what the panel works on and how many actions it lists (the list head's phone sheet says it under its filter).
export function megaFootText(context: BulkContext, total: number) {
  const count = context.cardCount.toLocaleString('tr-TR')
  return context.scope === 'filter' ? `Filtredeki ${count} ürün için ${total} işlem` : `${count} ürün kartı için ${total} işlem`
}

// The selection bar's panel state: Esc, a press outside, a chosen action and an emptied selection close it.
function useMegaState(empty: boolean) {
  const [open, setOpen] = useState(false)
  const [panel, setPanel] = useState<BulkAction | null>(null)
  const wrap = useRef<HTMLSpanElement>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  const menu = useRef<HTMLDivElement>(null)
  const close = () => { setOpen(false); setPanel(null) }
  useDismissable(open, [wrap], close, { triggerRef: trigger })
  useEffect(() => { if (empty) { setOpen(false); setPanel(null) } }, [empty])
  // Opened (or back from a panel): the first enabled item takes the focus, so the arrows and Enter work at once.
  useLayoutEffect(() => { if (open && !panel && menu.current) focusFirstBulkItem(menu.current) }, [open, panel])
  return { open, setOpen, panel, setPanel, wrap, trigger, menu, close }
}
export const focusFirstBulkItem = (menu: HTMLElement) => itemsOf(menu)[0]?.focus({ preventScroll: true })

// The panel itself, the selection bar's and the list head's (FilterBulkPanel.tsx): the groups' columns and the foot, or an item's
// own panel in their place.
// head: the list head's filter line above the columns; note: what its foot says in place of the count (no filter yet, reading).
type MegaPanelProps = {
  id: string; context: BulkContext; sections: readonly BulkMenuGroup[]; panel: BulkAction | null; setPanel: (action: BulkAction | null) => void
  menu: RefObject<HTMLDivElement | null>; trigger: RefObject<HTMLButtonElement | null>; close: () => void; head?: ReactNode; note?: string
}
export function MegaPanel({ id, context, sections, panel, setPanel, menu, trigger, close, head, note }: MegaPanelProps) {
  const total = sections.reduce((sum, entry) => sum + entry.actions.length, 0)
  const choose = (action: BulkAction, event: MouseEvent) => {
    if (action.panel) { setPanel(action); return }
    close()
    if (event.detail === 0) trigger.current?.focus()
    action.run(context)
  }
  const Panel = panel?.panel
  return <div ref={menu} id={id} className={panel ? 'pbulk-mega is-panel' : 'pbulk-mega'}>
    {Panel && panel
      ? <div className="pbulk-panel" role="dialog" aria-label={panel.label}><Panel context={context} close={close} back={() => setPanel(null)} /></div>
      : <>
        {head}
        <div className="pbulk-cols" role="menu" aria-label="Toplu işlemler" tabIndex={-1} onKeyDown={moveMegaFocus}>
          {megaColumns(sections).map((column, index) => <div key={index} className="pbulk-col">
            {column.map(({ group, actions: list }) => <div key={group.id} className="pbulk-cat" role="group" aria-labelledby={`${id}-${group.id}`}>
              <div className="pbulk-cat-head" id={`${id}-${group.id}`}><span className="pbulk-cat-ico"><RrIcon name={group.icon ?? 'box'} /></span><b>{group.label}</b><em>{list.length} İşlem</em></div>
              {list.map(action => {
                const item = bulkItemState(action, context)
                return <button key={action.id} type="button" role="menuitem" data-action={action.id} className={['pbulk-item', action.tone === 'danger' ? 'is-danger' : '', item.enabled ? '' : 'is-off'].filter(Boolean).join(' ')}
                  disabled={!item.enabled} aria-haspopup={action.panel ? 'dialog' : undefined} onClick={event => choose(action, event)}>
                  <span className="pbulk-item-ico"><RrIcon name={action.icon} /></span><span className="pbulk-item-text"><b>{bulkItemLabel(action, context)}</b><small>{item.text}</small></span>
                </button>
              })}
            </div>)}
          </div>)}
        </div>
        <div className="pbulk-foot"><span role="status">{note ?? megaFootText(context, total)}</span><span className="pbulk-foot-end"><kbd>Esc</kbd> Kapat</span></div>
      </>}
  </div>
}

type MegaProps = { context: BulkContext; actions?: readonly BulkAction[]; groups?: readonly BulkGroup[] }
export function ProductSelectionMega({ context, actions = bulkActions, groups = bulkGroups }: MegaProps) {
  const id = useId()
  // An emptied selection takes the panel with it.
  const state = useMegaState(context.ids.length === 0)
  const { open, setOpen, wrap, trigger, close } = state
  return <span ref={wrap} className="pbulk-mega-wrap">
    <button ref={trigger} type="button" className="rr-btn rr-primary pbulk-open" aria-haspopup="menu" aria-expanded={open} aria-controls={id} onClick={() => open ? close() : setOpen(true)}
      onKeyDown={event => { if (!open && (event.key === 'ArrowDown' || event.key === 'ArrowUp')) { event.preventDefault(); setOpen(true) } }}>
      <RrIcon name="menu" /><span>Toplu İşlemler ({context.cardCount.toLocaleString('tr-TR')})</span><RrIcon name="chev" />
    </button>
    {open && <MegaPanel id={id} context={context} sections={bulkMenu(actions, groups)} {...state} />}
  </span>
}

// Ürünler › the list head's Toplu İşlemler (owner, 19 Dec 2026): the same panel over every product of the list's filter. A press loads
// the panel (FilterBulkPanel.tsx, with its stylesheet), whose top line sets the filter; it reads the filter's products and works on them.
// On a phone the button is its icon and the count, and the groups open as a sheet.
const FilterBulkPanel = lazyPage(() => import('./FilterBulkPanel').then(module => ({ default: module.FilterBulkPanel })))
type FilterProps = { count: number; active: boolean; phone?: boolean; filterKey: string; onOpen?: (open: boolean) => void; panel: FilterBulkOptions }
export function ProductFilterBulk({ count, active, phone = false, filterKey, onOpen, panel }: FilterProps) {
  const id = useId()
  const [open, setOpen] = useState(false)
  // The panel's code is loading or it reads the filter's products.
  const [busy, setBusy] = useState(false)
  const wrap = useRef<HTMLSpanElement>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  useEffect(() => { onOpen?.(open && !phone) }, [onOpen, open, phone])
  const close = useCallback(() => { setOpen(false); setBusy(false) }, [])
  const press = () => { if (open) close(); else { setBusy(true); setOpen(true) } }
  const label = `Toplu İşlemler (${count.toLocaleString('tr-TR')})`
  return <span ref={wrap} className="pbulk-mega-wrap" style={{ display: 'contents' }}>
    <button ref={trigger} type="button" className="rr-btn pbulk-open" aria-haspopup="menu" aria-expanded={open} aria-controls={open && !phone ? id : undefined}
      aria-busy={busy || undefined} aria-label={phone ? label : undefined} onClick={press}
      onKeyDown={event => { if (!open && (event.key === 'ArrowDown' || event.key === 'ArrowUp')) { event.preventDefault(); press() } }}>
      <RrIcon name={busy ? 'refresh' : 'menu'} className={busy ? 'pbulk-spin' : undefined} />{phone ? <span>{count.toLocaleString('tr-TR')}</span> : <><span>{label}</span><RrIcon name="chev" /></>}
    </button>
    {open && <Suspense fallback={null}><FilterBulkPanel id={id} active={active} filterKey={filterKey} phone={phone} wrap={wrap} trigger={trigger} onBusy={setBusy} onClose={close} {...panel} /></Suspense>}
  </span>
}

// Phone: the İşlemler button sits in the dock's task bar (StickyActionBar puts the bar's buttons there); its sheet is drawn
// on the page body inside an rr-layer, so the panel's bottom-sheet styles apply (in the task bar every button is a dock
// pill). The button goes with the selection, and the sheet with it.
type PhoneProps = { context: BulkContext; actions?: readonly BulkAction[]; groups?: readonly BulkGroup[] }
export function ProductSelectionPhone({ context, actions = bulkActions, groups = bulkGroups }: PhoneProps) {
  const [open, setOpen] = useState(false)
  const trigger = useRef<HTMLButtonElement>(null)
  return <>
    <button ref={trigger} type="button" className="rr-btn rr-primary" aria-haspopup="menu" aria-expanded={open} onClick={() => setOpen(!open)}>Toplu İşlemler ({context.cardCount.toLocaleString('tr-TR')})</button>
    {open && createPortal(<PhoneSheet context={context} sections={bulkMenu(actions, groups)} trigger={trigger} close={() => setOpen(false)} />, document.body)}
  </>
}

const sheetLabel = (context: BulkContext) => context.scope !== 'filter' ? 'Toplu işlemler'
  : context.ids.length ? `Filtredeki ${context.cardCount.toLocaleString('tr-TR')} ürün için toplu işlemler` : 'Filtredeki ürünler için toplu işlemler'
export function PhoneSheet({ context, sections, trigger, close, head }: { context: BulkContext; sections: readonly BulkMenuGroup[]; trigger: RefObject<HTMLButtonElement | null>; close: () => void; head?: ReactNode }) {
  const menu = useRef<HTMLDivElement>(null)
  const scrim = useRef<HTMLSpanElement>(null)
  useDismissable(true, [trigger, menu], close, { triggerRef: trigger })
  // The sheet and its scrim open in the top layer, over the dock and every window, as the page's other sheets do (RrAnchor).
  useLayoutEffect(() => {
    const pop = menu.current
    if (!pop || typeof pop.showPopover !== 'function' || getComputedStyle(pop).position !== 'fixed') return
    const shade = scrim.current
    if (shade && getComputedStyle(shade).display !== 'none') { shade.setAttribute('popover', 'manual'); shade.showPopover() }
    pop.style.setProperty('margin', '0', 'important')
    pop.setAttribute('popover', 'manual')
    pop.showPopover()
  }, [])
  const closeItem = (event?: MouseEvent) => { close(); if (event?.detail === 0) trigger.current?.focus() }
  return <div className="rr-layer pbulk-layer"><span className="rr-anchor pbulk-sheet">
    <span ref={scrim} className="rr-anchor-scrim" aria-hidden="true" onClick={event => { event.preventDefault(); event.stopPropagation(); close() }} />
    <BulkMenuBody context={context} sections={sections} titled label={sheetLabel(context)} close={closeItem} menuRef={menu} head={head} />
  </span></div>
}
