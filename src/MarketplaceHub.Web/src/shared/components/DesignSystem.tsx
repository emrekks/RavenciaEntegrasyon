import { createElement, useId, useRef, type ButtonHTMLAttributes, type ComponentPropsWithoutRef, type ReactNode } from 'react'
import { useRememberedTabCounts } from '../tab-counts'
import { useTabStripScroll } from '../tab-strip-scroll'
import { UiIcon } from './UiIcon'
import { TitleHint } from './TitleHint'
import { Pager, type PagerProps } from './Pager'
import { IconButton, useDialogSurface, type ButtonVariant, type ControlSize, type DialogSurfaceProps } from './dialog-surface'

export { Drawer, IconButton, useDialogSurface, type DialogSurfaceProps } from './dialog-surface'
export type StatusTone = 'neutral' | 'info' | 'success' | 'warning' | 'danger'

type DialogSurfaceElement = 'section' | 'div' | 'aside' | 'form'

/** A hand-built window element (its own backdrop and layout) with the behaviour of `useDialogSurface`. */
export function DialogSurface<T extends DialogSurfaceElement = 'section'>({ as, onClose, children, ...props }: Omit<ComponentPropsWithoutRef<T>, 'children'> & { as?: T; onClose: () => void; children?: ReactNode }) {
  const ref = useDialogSurface<HTMLElement>(true, onClose)
  return createElement(as ?? 'section', { role: 'dialog', 'aria-modal': true, tabIndex: -1, ...props, ref } as Record<string, unknown>, children)
}

export function Button({ variant = 'primary', size = 'md', loading = false, className, disabled, type = 'button', children, ...props }: ButtonHTMLAttributes<HTMLButtonElement> & { variant?: ButtonVariant; size?: ControlSize; loading?: boolean }) {
  // While busy the label keeps its place (hidden) under a centred spinner, so the button never changes width.
  return <button {...props} type={type} aria-busy={loading || undefined} className={['rv-button', `rv-button-${variant}`, `rv-button-${size}`, loading ? 'is-loading' : '', className].filter(Boolean).join(' ')} disabled={disabled || loading}>{loading ? <><span className="rv-button-hold">{children}</span><span className="rv-button-busy" aria-hidden="true"><UiIcon name="sync" className="rv-button-loading-icon" /></span><span className="sr-only">İşleniyor…</span></> : children}</button>
}

export function Tabs({ items: givenItems, value, onChange, ariaLabel = 'Sekmeler', className }: { items: Array<{ value: string; label: ReactNode; count?: ReactNode }>; value: string; onChange: (value: string) => void; ariaLabel?: string; className?: string }) {
  const items = useRememberedTabCounts(ariaLabel, givenItems)
  const strip = useRef<HTMLDivElement>(null)
  useTabStripScroll(strip, value)
  return <div ref={strip} className={['rv-tabs', className].filter(Boolean).join(' ')} role="tablist" aria-label={ariaLabel}>{items.map((item, index) => <button key={item.value} type="button" role="tab" tabIndex={item.value === value ? 0 : -1} aria-selected={item.value === value} className={item.value === value ? 'is-active' : ''} onClick={() => onChange(item.value)} onKeyDown={event => {
    const next = event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1 : event.key === 'ArrowRight' ? (index + 1) % items.length : event.key === 'ArrowLeft' ? (index - 1 + items.length) % items.length : -1
    if (next < 0) return
    event.preventDefault()
    onChange(items[next].value)
    event.currentTarget.parentElement?.querySelectorAll<HTMLButtonElement>('[role="tab"]')[next]?.focus()
  }}><span className="rv-tab-label">{item.label}</span>{item.count !== undefined ? <span className="rv-tab-count">{item.count}</span> : null}</button>)}</div>
}

type BadgeProps = { tone?: StatusTone; children: ReactNode; className?: string; title?: string; role?: 'status'; 'aria-label'?: string; icon?: ReactNode }
export function Badge({ tone = 'neutral', children, className, icon, ...props }: BadgeProps) { return <span {...props} className={['rv-badge', `rv-badge-${tone}`, icon ? 'has-icon' : '', className].filter(Boolean).join(' ')}>{icon ?? <i aria-hidden="true" />}{children}</span> }
export function StatusBadge({ tone, children, className, title, role, 'aria-label': ariaLabel, icon }: BadgeProps) { return <Badge tone={tone} className={className} title={title} role={role} aria-label={ariaLabel} icon={icon}>{children}</Badge> }

// The shared Pager under its older name.
export function Pagination(props: PagerProps) {
  return <Pager {...props} />
}

export function Modal({ open, title, onClose, children, footer, description, className, hint, keepOpenOnOutsideClick = false }: DialogSurfaceProps) {
  const dialogRef = useDialogSurface(open, onClose)
  const titleId = useId()
  const descriptionId = useId()
  if (!open) return null
  return <div className="rv-overlay" role="presentation" onMouseDown={event => { if (event.target === event.currentTarget && !keepOpenOnOutsideClick) onClose() }}><section ref={dialogRef} className={['rv-modal', className].filter(Boolean).join(' ')} role="dialog" aria-modal="true" aria-labelledby={titleId} aria-describedby={description ? descriptionId : undefined} tabIndex={-1}><header><div><h2 id={titleId}>{title}{hint ? <TitleHint label={typeof title === 'string' ? title : 'Pencere'}>{hint}</TitleHint> : null}</h2>{description ? <p id={descriptionId}>{description}</p> : null}</div><IconButton label="Kapat" variant="ghost" onClick={onClose}><UiIcon name="close" /></IconButton></header><div className="rv-modal-body">{children}</div>{footer ? <footer>{footer}</footer> : null}</section></div>
}


export function LoadingState({ children = 'Yükleniyor…' }: { children?: ReactNode }) { return <div className="rv-loading-state" role="status" aria-live="polite"><strong>{children}</strong><span className="rv-splash-loading-bar" aria-hidden="true"><span className="rv-splash-loading-progress" /></span></div> }
