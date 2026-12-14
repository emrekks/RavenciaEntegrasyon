// Ürünler › the selection bar's group buttons and menus, drawn only from bulk-actions.ts (owner, 15 Dec 2026).
// Wide bar: one button per group (Düzenle, Pazaryeri, Durum, Diğer), each a short menu. Medium-wide bar (selection-bar.css,
// a container query on the bar): the first two groups keep their buttons and the rest move into Diğer as titled sections.
// Phone: the bar's buttons go to the dock's task bar (StickyActionBar), where one İşlemler button opens every group as a
// titled section in the panel's bottom sheet (drawn in the page, so the page's sheet styles apply).
import { Fragment, useLayoutEffect, useRef, useState, type KeyboardEvent, type MouseEvent, type RefObject } from 'react'
import { RrAnchor, RrIcon } from '../../../shared/ui/rr-components'
import { useDismissable } from '../../../shared/hooks/useDismissable'
import { bulkActions, bulkGroups, bulkItemState, bulkMediumButtons, bulkMenu, bulkOverflowGroup, type BulkAction, type BulkContext, type BulkGroup, type BulkMenuGroup } from './bulk-actions'
import './selection-bar.css'

const shown = (element: HTMLElement) => typeof element.checkVisibility === 'function' ? element.checkVisibility() : true
const menuItems = (menu: HTMLElement) => [...menu.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')].filter(item => !item.disabled && shown(item))

// Up/Down walk the enabled items (round), Home/End jump; Escape and a press outside are the popover's own (useDismissable).
function moveMenuFocus(event: KeyboardEvent<HTMLElement>) {
  if (!['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key)) return
  const items = menuItems(event.currentTarget)
  if (!items.length) return
  event.preventDefault()
  const index = items.indexOf(document.activeElement as HTMLButtonElement)
  const next = event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1 : event.key === 'ArrowDown' ? (index + 1) % items.length : (index <= 0 ? items.length - 1 : index - 1)
  items[next].focus({ preventScroll: true })
}

// One menu: the groups' items under their titles (titled: the phone sheet and Diğer on a medium bar), groups apart by a
// line. An item with a panel shows the panel in place of the list.
function BulkMenuBody({ context, sections, titled, label, close, menuRef }: { context: BulkContext; sections: readonly BulkMenuGroup[]; titled: boolean; label: string; close: (event?: MouseEvent) => void; menuRef?: RefObject<HTMLDivElement | null> }) {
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
    {sections.map((section, index) => <Fragment key={section.group.id}>
      {index > 0 && <hr />}
      {titled && <span className="pbulk-title" role="presentation">{section.group.label}</span>}
      {section.actions.map(action => {
        const state = bulkItemState(action, context)
        return <Fragment key={action.id}>
          {action.separated && <hr />}
          <button type="button" role="menuitem" data-action={action.id} className={action.tone === 'danger' ? 'rr-two rr-danger' : 'rr-two'} disabled={!state.enabled} aria-haspopup={action.panel ? 'dialog' : undefined} data-keep-open={action.panel ? '' : undefined}
            onClick={event => { if (action.panel) { setPanel(action); return } close(event); action.run(context) }}>
            <RrIcon name={action.icon} /><span><b>{action.label}</b><small>{state.text}</small></span>
          </button>
        </Fragment>
      })}
    </Fragment>)}
  </div>
}

function BulkGroupMenu({ context, label, sections, titled = false, className }: { context: BulkContext; label: string; sections: readonly BulkMenuGroup[]; titled?: boolean; className?: string }) {
  // A group whose one action is a panel (a tag picker) opens that panel straight from its button.
  const only = sections.length === 1 && sections[0].actions.length === 1 ? sections[0].actions[0] : null
  return <RrAnchor className={['pbulk-anchor', className].filter(Boolean).join(' ')} trigger={(open, toggle) => <button type="button" className="rr-btn pbulk-trigger" aria-haspopup={only?.panel ? 'dialog' : 'menu'} aria-expanded={open} onClick={toggle} onKeyDown={event => { if (!open && (event.key === 'ArrowDown' || event.key === 'ArrowUp')) { event.preventDefault(); toggle() } }}><span>{label}</span><RrIcon name="chev" /></button>}>
    {close => <div className="rr-bulk-menu">{only?.panel ? <OnlyPanel context={context} action={only} close={close} /> : <BulkMenuBody context={context} sections={sections} titled={titled} label={`${label} işlemleri`} close={close} />}</div>}
  </RrAnchor>
}

function OnlyPanel({ context, action, close }: { context: BulkContext; action: BulkAction; close: () => void }) {
  const Panel = action.panel
  return Panel ? <div className="rr-menu pbulk-panel" role="dialog" aria-label={action.label}><Panel context={context} close={close} back={close} /></div> : null
}

// The group buttons of a wide or medium bar. Every group after the first two is drawn twice: as its own button (wide)
// and as a titled section of the second Diğer (medium); the stylesheet shows one of the two by the bar's width.
// actions, groups: the registry (a test may hand in its own).
export function ProductSelectionGroups({ context, actions = bulkActions, groups = bulkGroups }: { context: BulkContext; actions?: readonly BulkAction[]; groups?: readonly BulkGroup[] }) {
  const menu = bulkMenu(actions, groups)
  const own = menu.filter(entry => entry.group.id !== bulkOverflowGroup)
  const overflow = menu.find(entry => entry.group.id === bulkOverflowGroup)
  const rest = own.slice(bulkMediumButtons)
  const overflowLabel = overflow?.group.label ?? 'Diğer'
  return <div className="pbulk-groups">
    {own.map((entry, index) => <BulkGroupMenu key={entry.group.id} context={context} label={entry.group.label} sections={[entry]} className={index >= bulkMediumButtons ? 'pbulk-wide' : undefined} />)}
    {overflow && <BulkGroupMenu context={context} label={overflow.group.label} sections={[overflow]} className={rest.length ? 'pbulk-wide' : undefined} />}
    {rest.length > 0 && <BulkGroupMenu context={context} label={overflowLabel} sections={overflow ? [...rest, overflow] : rest} titled className="pbulk-medium" />}
  </div>
}

// Phone: the İşlemler button lives in the dock's task bar, its sheet in the page; both share this state.
export type BulkSheet = { open: boolean; setOpen: (open: boolean) => void; trigger: RefObject<HTMLButtonElement | null>; menu: RefObject<HTMLDivElement | null> }
// active false (the selection was emptied): the sheet closes, and does not come back open with the next selection.
export function useBulkSheet(active: boolean): BulkSheet {
  const [open, setOpen] = useState(false)
  if (!active && open) setOpen(false)
  const trigger = useRef<HTMLButtonElement>(null)
  const menu = useRef<HTMLDivElement>(null)
  return { open, setOpen, trigger, menu }
}

export function ProductSelectionPhoneButton({ sheet }: { sheet: BulkSheet }) {
  return <button ref={sheet.trigger} type="button" className="rr-btn rr-primary" aria-haspopup="menu" aria-expanded={sheet.open} onClick={() => sheet.setOpen(!sheet.open)}>İşlemler</button>
}

export function ProductSelectionPhoneSheet({ sheet, context, actions = bulkActions, groups = bulkGroups }: { sheet: BulkSheet; context: BulkContext; actions?: readonly BulkAction[]; groups?: readonly BulkGroup[] }) {
  const { open, setOpen, trigger, menu } = sheet
  const scrim = useRef<HTMLSpanElement>(null)
  useDismissable(open, [trigger, menu], () => setOpen(false), { triggerRef: trigger })
  // The sheet and its scrim open in the top layer, over the dock and every window, as the page's other sheets do (RrAnchor).
  useLayoutEffect(() => {
    const pop = menu.current
    if (!open || !pop || typeof pop.showPopover !== 'function' || getComputedStyle(pop).position !== 'fixed') return
    const shade = scrim.current
    if (shade && getComputedStyle(shade).display !== 'none') { shade.setAttribute('popover', 'manual'); shade.showPopover() }
    pop.style.setProperty('margin', '0', 'important')
    pop.setAttribute('popover', 'manual')
    pop.showPopover()
  }, [open, menu])
  if (!open) return null
  const close = (event?: MouseEvent) => { setOpen(false); if (event?.detail === 0) trigger.current?.focus() }
  return <span className="rr-anchor pbulk-sheet">
    <span ref={scrim} className="rr-anchor-scrim" aria-hidden="true" onClick={event => { event.preventDefault(); event.stopPropagation(); setOpen(false) }} />
    <BulkMenuBody context={context} sections={bulkMenu(actions, groups)} titled label="Seçili ürünlerde işlemler" close={close} menuRef={menu} />
  </span>
}
