import { Children, Fragment, isValidElement, useRef, useState, type CSSProperties, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { useDialogSurface } from '../components/dialog-surface'
import { TitleHint } from '../components/TitleHint'
import { uiIconBody, type UiIconName } from '../components/UiIcon'
// The stylesheets rr-components.tsx brought into the first load, in its order: row-tip.css (its invoice glyph's tip), then the
// building blocks' own sheet. The shell's windows need the latter; both stay where they were, so the built CSS is unchanged.
import '../components/row-tip.css'
import '../../styles/components/rr-components.css'

// The window (RrModal) and the icon set it draws with, apart from the other building blocks (rr-components.tsx, which re-exports
// both): the shell opens windows from the first load (the session-expired window, the new-build notice, the shell's own), and
// the rest of the building blocks (rings, badges, logos, popovers, thumbnails, the invoice glyphs) is page code.

export type IconName = 'search' | 'chev' | 'left' | 'right' | 'cal' | 'down' | 'up' | 'filter' | 'copy' | 'open' | 'close' | 'doc' | 'check' | 'box'
  | 'refresh' | 'upload' | 'alert' | 'info' | 'print' | 'arrowR' | 'image' | 'clock' | 'truck' | 'play' | 'edit' | 'ban' | 'export' | 'import'
  | 'download' | 'plus' | 'trash' | 'dup' | 'price' | 'stock' | 'on' | 'off' | 'sortv' | 'menu' | 'dots' | 'settings'

const iconPaths: Record<IconName, [ReactNode, number]> = {
  search: [<><circle cx="7" cy="7" r="4.5" /><path d="m10.5 10.5 3 3" /></>, 16],
  chev: [<path d="m4.5 6 3.5 3.5L11.5 6" />, 16],
  left: [<path d="M10 3.5 5.5 8l4.5 4.5" />, 16],
  right: [<path d="m6 3.5 4.5 4.5L6 12.5" />, 16],
  cal: [<><rect x="2.5" y="3.5" width="11" height="10" rx="1.5" /><path d="M2.5 6.5h11M5.5 2v3M10.5 2v3" /></>, 16],
  down: [<path d="M8 3v10M4.5 9.5 8 13l3.5-3.5" />, 16],
  up: [<path d="M8 13V3M4.5 6.5 8 3l3.5 3.5" />, 16],
  filter: [<path d="M2.5 3.5h11l-4.3 5v4l-2.4 1v-5z" />, 14],
  copy: [<><rect x="5" y="5" width="8.5" height="8.5" rx="1.5" /><path d="M11 5V3.5a1 1 0 0 0-1-1H3.5a1 1 0 0 0-1 1V10a1 1 0 0 0 1 1H5" /></>, 14],
  open: [<path d="M9.5 2.5h4v4M13.5 2.5 8 8M11.5 9.5v3a1 1 0 0 1-1 1h-7a1 1 0 0 1-1-1v-7a1 1 0 0 1 1-1h3" />, 14],
  close: [<path d="m4 4 8 8M12 4l-8 8" />, 16],
  doc: [<><path d="M4 1.8h5.5L12.5 5v9.2H4z" /><path d="M9.5 1.8V5h3M6 8.5h4.5M6 11h4.5" /></>, 16],
  check: [<path d="m3.5 8.3 2.9 2.9 6.1-6.4" />, 16],
  box: [<><path d="M2.5 5 8 2.2 13.5 5v6L8 13.8 2.5 11z" /><path d="M2.5 5 8 7.8 13.5 5M8 7.8v6" /></>, 16],
  refresh: [<><path d="M13 8a5 5 0 1 1-1.5-3.5" /><path d="M13 2.5v3h-3" /></>, 16],
  upload: [<><path d="M8 10.5V2.5M4.8 5.5 8 2.5l3.2 3" /><path d="M2.5 10.5v2.5h11v-2.5" /></>, 16],
  alert: [<><path d="M8 2.5 14 13H2z" /><path d="M8 6.5v3M8 11.5h.01" /></>, 16],
  info: [<><circle cx="8" cy="8" r="6.2" /><path d="M8 7.2v3.6M8 5h.01" /></>, 16],
  print: [<><path d="M4.5 6V2.5h7V6" /><rect x="2" y="6" width="12" height="5.5" rx="1.2" /><path d="M4.5 9.5h7v4h-7z" /></>, 16],
  arrowR: [<path d="M3 8h10M9 4l4 4-4 4" />, 14],
  image: [<><rect x="2" y="3" width="12" height="10" rx="1.5" /><circle cx="6" cy="6.5" r="1.2" /><path d="m2.5 12 4-4 3 3 2-2 2.5 2.5" /></>, 28],
  clock: [<><circle cx="8" cy="8" r="6" /><path d="M8 4.8V8l2 1.3" /></>, 14],
  truck: [<><path d="M1.8 4h7.7v7H1.8zM9.5 6.5h2.8l2 2.3V11H9.5" /><circle cx="4.5" cy="11.8" r="1.2" /><circle cx="11.8" cy="11.8" r="1.2" /></>, 16],
  play: [<path d="M5 3.5v9l7-4.5z" />, 16],
  edit: [<path d="M10.5 2.8 13.2 5.5 6 12.7l-3.2.5.5-3.2z" />, 16],
  ban: [<><circle cx="8" cy="8" r="5.8" /><path d="m4 12 8-8" /></>, 16],
  export: [<><path d="M8 10.5V2.5M4.8 5.5 8 2.5l3.2 3" /><path d="M2.5 10.5v3h11v-3" /></>, 16],
  import: [<><path d="M8 2.5v8M4.8 7.5 8 10.7l3.2-3.2" /><path d="M2.5 10.5v3h11v-3" /></>, 16],
  download: [<><path d="M8 2.5v8M4.8 7.5 8 10.7l3.2-3.2" /><path d="M2.5 10.5v3h11v-3" /></>, 16],
  plus: [<path d="M8 3v10M3 8h10" />, 16],
  trash: [<path d="M3 4.5h10M6.5 4.5V3h3v1.5M4.5 4.5l.6 9h5.8l.6-9" />, 16],
  dup: [<><rect x="5" y="5" width="8.5" height="8.5" rx="1.5" /><path d="M11 5V3.5a1 1 0 0 0-1-1H3.5a1 1 0 0 0-1 1V10a1 1 0 0 0 1 1H5" /></>, 16],
  price: [<><path d="M2.5 8.6V2.5h6.1l5 5-6.1 6.1z" /><circle cx="5.6" cy="5.6" r="1" /></>, 16],
  stock: [<><path d="M2.5 5 8 2.2 13.5 5v6L8 13.8 2.5 11z" /><path d="M2.5 5 8 7.8 13.5 5M8 7.8v6" /></>, 16],
  on: [<><circle cx="8" cy="8" r="5.8" /><path d="m5.5 8.2 1.7 1.7 3.4-3.6" /></>, 16],
  off: [<><circle cx="8" cy="8" r="5.8" /><path d="M6.6 5.8v4.4M9.4 5.8v4.4" /></>, 16],
  sortv: [<path d="M5 3v10M2.8 10.8 5 13l2.2-2.2M11 13V3M8.8 5.2 11 3l2.2 2.2" />, 14],
  menu: [<path d="M2.5 4.5h11M2.5 8h11M2.5 11.5h11" />, 16],
  dots: [<><circle cx="3.5" cy="8" r="1" /><circle cx="8" cy="8" r="1" /><circle cx="12.5" cy="8" r="1" /></>, 16],
  // Drawn from the main set (sharedGlyphs).
  settings: [null, 16],
}

// The glyphs this set shares with the panel's main icon set (UiIcon: the sidebar's and the buttons'), drawn from that
// set's geometry (24 box) scaled into this set's 16 box, so a concept is one glyph everywhere; the rest stay as drawn here.
const sharedGlyphs: Partial<Record<IconName, UiIconName>> = {
  search: 'search', check: 'check', close: 'close', alert: 'alert', refresh: 'refresh', upload: 'upload', copy: 'copy', dup: 'copy', edit: 'edit',
  trash: 'trash', plus: 'plus', truck: 'truck', clock: 'clock', cal: 'calendar', box: 'orders', stock: 'stock', export: 'export', import: 'import', download: 'download',
  ban: 'cancel', chev: 'chevronDown', left: 'chevronLeft', right: 'chevronRight', arrowR: 'arrowRight', open: 'externalLink', image: 'image',
  play: 'play', on: 'circleCheck', price: 'tag', settings: 'settings'
}

export function RrIcon({ name, size, className, style }: { name: IconName; size?: number; className?: string; style?: CSSProperties }) {
  const [paths, base] = iconPaths[name]
  const s = size ?? base
  const shared = sharedGlyphs[name]
  if (shared) return <svg className={['rr-ico', className].filter(Boolean).join(' ')} style={style} width={s} height={s} viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth={2.4} strokeLinecap="round" strokeLinejoin="round"
    aria-hidden="true"><g transform="scale(.6667)">{uiIconBody(shared)}</g></svg>
  return <svg className={['rr-ico', className].filter(Boolean).join(' ')} style={style} width={s} height={s} viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth={1.6} strokeLinecap="round" strokeLinejoin="round"
    aria-hidden="true">{paths}</svg>
}

// Popups: overlay, framed window with head, body and footer. The shared dialog surface traps focus, lets only the top
// window answer Escape, holds the page still and gives focus back on close.
// A window footer that holds nothing but a Kapat button (and an empty note): on a phone the header's × closes the window,
// so this footer is hidden there (owner, 5 Nov 2026).
function closeOnlyFoot(foot: ReactNode): boolean {
  const flat: ReactNode[] = []
  const walk = (node: ReactNode) => Children.forEach(node, child => {
    if (isValidElement<{ children?: ReactNode }>(child) && child.type === Fragment) walk(child.props.children)
    else if (child !== null && child !== undefined && child !== false && child !== '') flat.push(child)
  })
  walk(foot)
  const filled = flat.filter(child => !(isValidElement<{ children?: ReactNode }>(child) && child.type === 'span' && !child.props.children))
  return filled.length === 1 && isValidElement<{ children?: ReactNode }>(filled[0]) && filled[0].props.children === 'Kapat'
}

// `role="alertdialog"` for a confirmation that asks before something is lost; `describedBy` names the element whose text
// a screen reader reads after the title (the confirmation's question). `container`: where the window is drawn (the
// body by default); a page whose window content is styled under its own scope (Sistem Ayarları' `main .ss-page`) draws
// it in main and names that scope with `layerClass`.
export function RrModal({
  crumb, title, desc, hint, size, flush, head, foot, onClose, children, label, layerClass, modalClass, testId, locked = false,
  closeButton = true, onBeforeClose, modalStyle, role = 'dialog', describedBy, container, overlayCloses = true }: {
  crumb?: ReactNode; title: ReactNode; desc?: ReactNode; hint?: ReactNode; size?: 'sm' | 'md' | 'lg' | 'xl' | 'img'; flush?: boolean; head?: ReactNode; foot?: ReactNode; onClose: () => void
  children: ReactNode; label?: string; layerClass?: string; modalClass?: string; testId?: string; locked?: boolean
  /** false: no cross in the head (a window only its own buttons close). */ closeButton?: boolean; onBeforeClose?: () => boolean | void; modalStyle?: CSSProperties; role?: 'dialog' | 'alertdialog'
  describedBy?: string; container?: Element | null; /** false: a click outside the window does nothing (Esc and the cross still close). */ overlayCloses?: boolean
}) {
  const onCloseRef = useRef(onClose)
  onCloseRef.current = onClose
  // Closing from the window itself (the cross, a tap outside, Escape) first plays the closing motion, then closes.
  const [closing, setClosing] = useState(false)
  const closingRef = useRef(false)
  const close = useRef(onClose)
  close.current = () => {
    if (locked || closingRef.current) return
    if (onBeforeClose && onBeforeClose() === false) return
    closingRef.current = true
    const still = typeof window.matchMedia !== 'function' || window.matchMedia('(prefers-reduced-motion: reduce)').matches
    if (still) { onCloseRef.current(); return }
    setClosing(true)
    window.setTimeout(() => onCloseRef.current(), 180)
  }
  const dialog = useDialogSurface<HTMLDivElement>(true, () => close.current())
  return createPortal(<div className={['rr-layer', layerClass, closing ? 'rr-closing' : ''].filter(Boolean).join(' ')}>
    <div className="rr-overlay" role="presentation" onMouseDown={event => { if (overlayCloses && event.target === event.currentTarget) close.current() }}>
      <div ref={dialog} tabIndex={-1} style={modalStyle} className={['rr-modal', size ? `rr-${size}` : '', modalClass].filter(Boolean).join(' ')} role={role} aria-modal="true"
        aria-label={label ?? (typeof title === 'string' ? title : undefined)} aria-describedby={describedBy} data-testid={testId}>
        <header className="rr-m-head"><div>{head ?? <>{crumb && <div className="rr-crumb">{crumb}</div>}<h2 title={typeof title === 'string' && !hint ? title : undefined}>{title}{hint ? <TitleHint
          label={typeof title === 'string' ? title : (label ?? 'Pencere')}>{hint}</TitleHint> : null}</h2>{desc && <p>{desc}</p>}</>}</div>{closeButton && <button type="button" className="rr-icon-btn" onClick={() => close.current()}
          aria-label="Pencereyi Kapat"><RrIcon name="close" /></button>}</header>
        <div className={`rr-m-body${flush ? ' rr-flush' : ''}`}>{children}</div>
        {foot && <footer className={closeOnlyFoot(foot) ? 'rr-m-foot rr-m-foot-close-only' : 'rr-m-foot'}>{foot}</footer>}
      </div>
    </div>
  </div>, container ?? document.body)
}
