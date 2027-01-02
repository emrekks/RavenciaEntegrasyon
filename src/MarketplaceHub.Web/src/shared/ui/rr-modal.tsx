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

// The glyphs drawn here only; the others come from the main set (sharedGlyphs). Both are drawn in a 16 box.
const ownGlyphs: Record<Exclude<IconName, keyof typeof sharedGlyphs>, ReactNode> = {
  down: <path d="M8 3v10M4.5 9.5 8 13l3.5-3.5" />,
  up: <path d="M8 13V3M4.5 6.5 8 3l3.5 3.5" />,
  filter: <path d="M2.5 3.5h11l-4.3 5v4l-2.4 1v-5z" />,
  doc: <><path d="M4 1.8h5.5L12.5 5v9.2H4z" /><path d="M9.5 1.8V5h3M6 8.5h4.5M6 11h4.5" /></>,
  info: <><circle cx="8" cy="8" r="6.2" /><path d="M8 7.2v3.6M8 5h.01" /></>,
  print: <><path d="M4.5 6V2.5h7V6" /><rect x="2" y="6" width="12" height="5.5" rx="1.2" /><path d="M4.5 9.5h7v4h-7z" /></>,
  off: <><circle cx="8" cy="8" r="5.8" /><path d="M6.6 5.8v4.4M9.4 5.8v4.4" /></>,
  sortv: <path d="M5 3v10M2.8 10.8 5 13l2.2-2.2M11 13V3M8.8 5.2 11 3l2.2 2.2" />,
  menu: <path d="M2.5 4.5h11M2.5 8h11M2.5 11.5h11" />,
  dots: <><circle cx="3.5" cy="8" r="1" /><circle cx="8" cy="8" r="1" /><circle cx="12.5" cy="8" r="1" /></>,
}
// The size a glyph has when none is asked for; 16 where it is not named.
const glyphSizes: Partial<Record<IconName, number>> = { filter: 14, copy: 14, open: 14, arrowR: 14, image: 28, clock: 14, sortv: 14 }

// The glyphs this set shares with the panel's main icon set (UiIcon: the sidebar's and the buttons'), drawn from that
// set's geometry (24 box) scaled into this set's 16 box, so a concept is one glyph everywhere; the rest stay as drawn here.
const sharedGlyphs = {
  search: 'search', check: 'check', close: 'close', alert: 'alert', refresh: 'refresh', upload: 'upload', copy: 'copy', dup: 'copy', edit: 'edit',
  trash: 'trash', plus: 'plus', truck: 'truck', clock: 'clock', cal: 'calendar', box: 'orders', stock: 'stock', export: 'export', import: 'import', download: 'download',
  ban: 'cancel', chev: 'chevronDown', left: 'chevronLeft', right: 'chevronRight', arrowR: 'arrowRight', open: 'externalLink', image: 'image',
  play: 'play', on: 'circleCheck', price: 'tag', settings: 'settings'
} satisfies Partial<Record<IconName, UiIconName>>

export function RrIcon({ name, size, className, style }: { name: IconName; size?: number; className?: string; style?: CSSProperties }) {
  const s = size ?? glyphSizes[name] ?? 16
  const shared = (sharedGlyphs as Partial<Record<IconName, UiIconName>>)[name]
  if (shared) return <svg className={['rr-ico', className].filter(Boolean).join(' ')} style={style} width={s} height={s} viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth={2.4} strokeLinecap="round" strokeLinejoin="round"
    aria-hidden="true"><g transform="scale(.6667)">{uiIconBody(shared)}</g></svg>
  return <svg className={['rr-ico', className].filter(Boolean).join(' ')} style={style} width={s} height={s} viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth={1.6} strokeLinecap="round" strokeLinejoin="round"
    aria-hidden="true">{(ownGlyphs as Partial<Record<IconName, ReactNode>>)[name]}</svg>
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
