import { useEffect, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { useRememberedTabCounts } from './tab-counts'
import { useTabStripScroll } from './tab-strip-scroll'
import { useDismissable } from './hooks/useDismissable'
import { createPortal } from 'react-dom'
import { uiGlyph16, type UiIconName } from './components/UiIcon'
import './view-tabs.css'

// View tabs across the panel (docs/tasarim-onerileri/faturalar-sekmeler-2.html, option 12): unframed tabs with an icon,
// the label and a boxed count, a violet underline on the active one. Tabs that mean the same thing share one icon,
// whichever page they are on ("all", "waiting", "done", "cancelled", "paused"...).
export type ViewTabIconName =
  | 'all' | 'delivered' | 'new' | 'processing' | 'shipping' | 'done' | 'cancelled' | 'partial' | 'resend' | 'paused'
  | 'waiting' | 'unread' | 'due' | 'attention' | 'review' | 'disputed' | 'hidden' | 'connected'
  | 'order' | 'product' | 'price' | 'invoice' | 'invoiceMissing' | 'invoiceDone' | 'return' | 'category' | 'brand' | 'attribute' | 'log' | 'more'

const line = (d: string) => <path d={d} fill="none" stroke="currentColor" strokeWidth={1.4} strokeLinecap="round" strokeLinejoin="round" />
const circle = <circle cx="8" cy="8" r="5.8" fill="none" stroke="currentColor" strokeWidth={1.4} />
const page = <>{line('M4 2h5l3 3v9H4z')}{line('M9 2v3h3')}</>

const icons: Record<ViewTabIconName, ReactNode> = {
  all: <>{line('M2.5 3.5h11v9h-11z')}{line('M2.5 6.5h11')}</>,
  delivered: <>{circle}{line('m5.5 8.2 1.7 1.7 3.4-3.6')}</>,
  new: <>{circle}{line('M8 5.4v5.2M5.4 8h5.2')}</>,
  processing: <>{line('M2.5 5.2 8 2.5l5.5 2.7v5.6L8 13.5l-5.5-2.7z')}{line('M2.5 5.2 8 8l5.5-2.8M8 8v5.5')}</>,
  shipping: <>{line('M1.8 4h7.7v7H1.8zM9.5 6.5h2.8l2 2.3V11H9.5')}<circle cx="4.5" cy="11.8" r="1.2" fill="none" stroke="currentColor" strokeWidth={1.3} /><circle cx="11.8" cy="11.8" r="1.2" fill="none" stroke="currentColor" strokeWidth={1.3} /></>,
  done: <>{circle}{line('m5.5 8.2 1.7 1.7 3.4-3.6')}</>,
  cancelled: <>{circle}{line('m6 6 4 4M10 6l-4 4')}</>,
  partial: <>{circle}{line('M5.4 8h5.2')}</>,
  resend: <>{line('M13 8a5 5 0 1 1-1.5-3.6')}{line('M13 2.5V5h-2.5')}</>,
  paused: <>{circle}{line('M6.6 5.8v4.4M9.4 5.8v4.4')}</>,
  waiting: <>{circle}{line('M8 5v3.2l2 1.3')}</>,
  unread: <>{line('M2.5 8.5V12a1.5 1.5 0 0 0 1.5 1.5h8a1.5 1.5 0 0 0 1.5-1.5V8.5')}{line('M2.5 8.5h3l1 1.5h3l1-1.5h3L11.5 3h-7z')}</>,
  due: <>{line('M13.6 9.3A5.8 5.8 0 1 1 9.3 2.4')}{line('M8 5v3.2l2 1.3')}{line('M12.6 2.6v2.6M12.6 7.1v.1')}</>,
  attention: <>{line('M8 2 14.5 13.5h-13z')}{line('M8 6.5v3M8 11.6v.1')}</>,
  review: <><circle cx="7" cy="7" r="4.5" fill="none" stroke="currentColor" strokeWidth={1.4} />{line('m10.5 10.5 3 3')}</>,
  disputed: <>{line('M3.5 14V2.5')}{line('M3.5 3h8l-1.6 2.8L11.5 8.6h-8')}</>,
  hidden: <>{line('M2 8s2.2-4 6-4 6 4 6 4-2.2 4-6 4-6-4-6-4z')}{line('m3 13 10-10')}</>,
  connected: <>{line('M6.8 9.2a2.6 2.6 0 0 0 3.7 0l2-2a2.6 2.6 0 0 0-3.7-3.7l-.6.6')}{line('M9.2 6.8a2.6 2.6 0 0 0-3.7 0l-2 2a2.6 2.6 0 0 0 3.7 3.7l.6-.6')}</>,
  order: <>{line('M2.5 3h2l1.6 7.4a1 1 0 0 0 1 .8h5.6a1 1 0 0 0 1-.8L14.5 6H5.2')}<circle cx="7" cy="13.5" r=".9" fill="currentColor" /><circle cx="12.5" cy="13.5" r=".9" fill="currentColor" /></>,
  product: <>{line('M5.5 2.5 2.5 4.5l1.3 2.6 1.2-.5V13.5h6V6.6l1.2.5 1.3-2.6-3-2')}{line('M5.5 2.5a2.5 2.5 0 0 0 5 0')}</>,
  price: <>{line('M2.5 8.6V2.5h6.1l5 5-6.1 6.1z')}<circle cx="5.6" cy="5.6" r="1" fill="currentColor" /></>,
  invoice: <>{page}{line('M6 8.5h4M6 11h3')}</>,
  invoiceMissing: <>{page}{line('M8 8v3M8 12.6v.1')}</>,
  invoiceDone: <>{page}{line('m6.2 10 1.4 1.4 2.4-2.6')}</>,
  return: <>{line('M5.5 4 2.5 7l3 3')}{line('M2.5 7h7a4 4 0 0 1 0 8H7')}</>,
  category: <>{line('M2.5 2.5h4.5v4.5H2.5zM9 2.5h4.5v4.5H9zM2.5 9h4.5v4.5H2.5zM9 9h4.5v4.5H9z')}</>,
  // A log: timestamped lines, one under the other (İşlem Takibi › Loglar).
  log: <>{line('M2.5 3.5h1.2M2.5 8h1.2M2.5 12.5h1.2')}{line('M6 3.5h7.5M6 8h7.5M6 12.5h5')}</>,
  more: <><circle cx="3.8" cy="8" r="1" fill="currentColor" /><circle cx="8" cy="8" r="1" fill="currentColor" /><circle cx="12.2" cy="8" r="1" fill="currentColor" /></>,
  brand: <>{line('M8 2.2 9.7 5.7l3.8.5-2.8 2.7.7 3.8L8 10.9l-3.4 1.8.7-3.8-2.8-2.7 3.8-.5z')}</>,
  // An attribute: three named values on sliders (Özellik tabs).
  attribute: <>
    {line('M2.5 4h11M2.5 8h11M2.5 12h11')}
    <circle cx="5.5" cy="4" r="1.3" fill="var(--rv-color-surface)" stroke="currentColor" strokeWidth={1.4} />
    <circle cx="10.5" cy="8" r="1.3" fill="var(--rv-color-surface)" stroke="currentColor" strokeWidth={1.4} />
    <circle cx="7" cy="12" r="1.3" fill="var(--rv-color-surface)" stroke="currentColor" strokeWidth={1.4} />
  </>,
}

// A tab that means what a glyph of the panel's main icon set means draws that glyph (the sidebar's, the buttons').
const sharedGlyphs: Partial<Record<ViewTabIconName, UiIconName>> = {
  all: 'list', new: 'package', processing: 'packagePen', shipping: 'truck', delivered: 'packageCheck', done: 'circleCheck', cancelled: 'packageX', resend: 'refresh', attention: 'alert', order: 'orders',
  product: 'products', price: 'tag', invoice: 'invoice', invoiceMissing: 'invoicePending', invoiceDone: 'fileCheck', due: 'calendarClock', return: 'returns', hidden: 'eyeOff', connected: 'link', waiting: 'clock', review: 'search', category: 'grid'
}

export function ViewTabIcon({ name }: { name: ViewTabIconName }) {
  const shared = sharedGlyphs[name]
  return <svg className="rv-view-tab-icon" viewBox="0 0 16 16" aria-hidden="true">{shared ? uiGlyph16(shared, 1.4) : icons[name]}</svg>
}

// Shorthand for a Tabs item: the label with its icon in front. A text label keeps the width of its selected (heavier)
// weight, so picking a tab does not nudge the tabs after it.
// A tab may carry a shorter label: the row shows it only in its last look (is-short-labels), before the last tabs go to Diğer.
export function viewTabLabel(name: ViewTabIconName, label: ReactNode, short?: string) {
  if (typeof label !== 'string') return <><ViewTabIcon name={name} />{label}</>
  return <><ViewTabIcon name={name} /><span className={short ? 'rv-tab-text rv-tab-full' : 'rv-tab-text'} data-text={label}>{label}</span>{short && <span className="rv-tab-text rv-tab-short" data-text={short}>{short}</span>}</>
}

type ViewTabItem = { value: string; label: ReactNode; count?: ReactNode; countTone?: 'warn' }

// Tabs with a "Diğer" menu: every tab sits in the row whenever the row has room for all of them. Only when they do not fit,
// the tabs that do not leave the row for the menu at its end, last first (never the first tab; the selected tab swaps into
// the row, so it is always visible). Nothing is moved by configuration. The decision is made from measured widths in one
// pass: the row renders every tab and the Diğer button, the layout effect reads their widths before paint and keeps the
// longest prefix (plus the selected tab) that fits beside the Diğer button. It measures again when the row's width changes
// (window, sidebar), when a tab's text or count changes, and when web fonts finish loading.
export function ViewTabsWithMore({ items: givenItems, value, onChange, ariaLabel, className }: { items: ViewTabItem[]; value: string; onChange: (value: string) => void; ariaLabel: string; className?: string }) {
  const items = useRememberedTabCounts(ariaLabel, givenItems)
  const [open, setOpen] = useState(false)
  const [position, setPosition] = useState<{ top: number; right: number } | null>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  const menu = useRef<HTMLDivElement>(null)
  const [moved, setMoved] = useState<string[]>([])
  // true while the row shows every tab (and the Diğer button) so the layout effect can read their widths.
  const [measuring, setMeasuring] = useState(true)
  // 0 normal, 1 compact, 2 compact without icons, 3 shorter labels where a tab has one (see the measuring pass).
  const [look, setLook] = useState(0)
  const row = useRef<HTMLDivElement>(null)
  // On phones every tab stays in one strip that scrolls sideways; the Diğer menu is for wider screens.
  const [phone, setPhone] = useState(() => typeof window !== 'undefined' && window.matchMedia('(max-width: 760px)').matches)
  useEffect(() => {
    const list = window.matchMedia('(max-width: 760px)')
    const update = () => setPhone(list.matches)
    list.addEventListener('change', update); window.addEventListener('resize', update)
    return () => { list.removeEventListener('change', update); window.removeEventListener('resize', update) }
  }, [])
  const hidden = phone || measuring ? [] : moved
  const main = items.filter(item => !hidden.includes(item.value))
  const extra = items.filter(item => hidden.includes(item.value))
  // What the widths depend on: the tabs, their counts and labels, the selected tab.
  const itemsKey = `${value}|${items.map(item => `${item.value}:${item.count ?? ''}:${typeof item.label === 'string' ? item.label : ''}`).join(',')}`
  const shownKey = useRef<string | null>(null)
  useLayoutEffect(() => {
    if (phone) { shownKey.current = null; return }
    const element = row.current
    if (!element) return
    if (!measuring) {
      // The tabs or the text on them changed since the last reading: read the widths again.
      const key = `${itemsKey}#${element.textContent}`
      if (shownKey.current === null) shownKey.current = key
      else if (shownKey.current !== key) { shownKey.current = null; setMeasuring(true) }
      return
    }
    shownKey.current = null
    const style = getComputedStyle(element)
    const padding = (Number.parseFloat(style.paddingLeft) || 0) + (Number.parseFloat(style.paddingRight) || 0)
    const available = element.clientWidth - padding
    // Three looks, tried in this order, all tabs always in the same one: normal, compact (tighter padding), compact without
    // the tab icons. The classes are set by hand while reading, so nothing is painted in between; the last one set is the
    // chosen one, and the render that follows carries the same classes.
    const read = (stage: number) => {
      element.classList.toggle('is-compact', stage >= 1)
      element.classList.toggle('is-no-icons', stage >= 2)
      element.classList.toggle('is-short-labels', stage >= 3)
      const buttons = Array.from(element.children).filter(child => child.getAttribute('role') === 'tab') as HTMLElement[]
      const moreButton = buttons.find(button => button.classList.contains('rv-view-tabs-more'))
      const widths = buttons.filter(button => button !== moreButton).map(button => button.getBoundingClientRect().width)
      const gap = Number.parseFloat(getComputedStyle(element).columnGap) || 0
      const total = widths.reduce((sum, width) => sum + width, 0) + gap * Math.max(0, widths.length - 1)
      return { widths, gap, total, triggerWidth: (moreButton?.getBoundingClientRect().width ?? 0) + gap + (items.some(item => item.countTone === 'warn') ? 12 : 0) }
    }
    // Every tab keeps its own width, left-aligned; the looks are tried in order (normal, compact, compact without icons),
    // then Diğer takes the true overflow.
    const selected = Math.max(0, items.findIndex(item => item.value === value))
    const everyIndex = items.map((_, index) => index)
    const naturalNeed = (reading: ReturnType<typeof read>, indexes: number[]) => indexes.reduce((sum, index) => sum + (reading.widths[index] ?? 0), 0) + reading.gap * Math.max(0, indexes.length - 1)
    let chosen = 0
    let reading = read(0)
    while (naturalNeed(reading, everyIndex) > available + 1 && chosen < (element.querySelector('.rv-tab-short') ? 3 : 2)) { chosen += 1; reading = read(chosen) }
    let next: string[] = []
    if (naturalNeed(reading, everyIndex) > available + 1) {
      let kept = 1
      for (let count = items.length - 1; count >= 1; count -= 1) {
        // The first `count` tabs, plus the selected one when it lies beyond them, beside the Diğer button.
        const indexes = selected >= count ? [...everyIndex.slice(0, count), selected] : everyIndex.slice(0, count)
        if (naturalNeed(reading, indexes) + reading.triggerWidth <= available + 1) { kept = count; break }
      }
      next = items.filter((_, index) => index >= kept && index !== selected).map(item => item.value)
    }
    setLook(chosen)
    setMoved(current => current.length === next.length && current.every((entry, index) => entry === next[index]) ? current : next)
    setMeasuring(false)
  }, [phone, measuring, itemsKey, items, value])
  useEffect(() => {
    const element = row.current
    if (!element || phone) return
    let width = element.clientWidth
    const remeasure = () => setMeasuring(true)
    const refit = () => { if (element.clientWidth !== width) { width = element.clientWidth; remeasure() } }
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(refit)
    observer?.observe(element)
    window.addEventListener('resize', refit)
    const fonts = typeof document !== 'undefined' ? document.fonts : undefined
    let alive = true
    void fonts?.ready?.then(() => { if (alive) remeasure() })
    fonts?.addEventListener?.('loadingdone', remeasure)
    return () => { alive = false; observer?.disconnect(); window.removeEventListener('resize', refit); fonts?.removeEventListener?.('loadingdone', remeasure) }
  }, [phone])
  const selectedExtra = extra.find(item => item.value === value)
  useTabStripScroll(row, value)
  useEffect(() => {
    if (!open) return
    const place = () => { const rect = trigger.current?.getBoundingClientRect(); if (rect) setPosition({ top: rect.bottom + 6, right: Math.max(12, window.innerWidth - rect.right) }) }
    place()
    window.addEventListener('resize', place); window.addEventListener('scroll', place, true)
    return () => { window.removeEventListener('resize', place); window.removeEventListener('scroll', place, true) }
  }, [open])
  // A menu opened from the keyboard takes focus on its first entry; a click leaves focus where it is.
  useEffect(() => { if (open && position && document.activeElement === trigger.current && trigger.current?.matches(':focus-visible')) menu.current?.querySelector<HTMLElement>('[role=menuitemradio]')?.focus() }, [open, position])
  useDismissable(open, [trigger, menu], () => setOpen(false), { triggerRef: trigger })
  const tab = (item: ViewTabItem) => <button key={
    item.value
  }
    type="button"
    role="tab"
    tabIndex={
    item.value === value ? 0 : -1
  }
    aria-selected={
    item.value === value
  }
    className={
    item.value === value ? 'is-active' : ''
  }
    onClick={
    () => onChange(item.value)
  }>
    <span className="rv-tab-label">{item.label}</span>
    {item.count !== undefined ? <span className={`rv-tab-count${item.countTone === 'warn' ? ' is-warn' : ''}`}>{item.count}</span> : null}
  </button>
  // Arrow keys, Home and End move focus along the row (the Diğer button is its last stop); Enter / Space activate as on any button.
  function onKeyDown(event: React.KeyboardEvent<HTMLDivElement>) {
    if (event.target instanceof HTMLElement && event.target.closest('.rv-view-tabs-menu')) return
    const keys = ['ArrowLeft', 'ArrowRight', 'Home', 'End']
    if (!keys.includes(event.key)) return
    const stops = Array.from(event.currentTarget.querySelectorAll<HTMLElement>(':scope > [role=tab]'))
    const index = stops.indexOf(event.target as HTMLElement)
    if (index < 0) return
    const next = event.key === 'Home' ? 0 : event.key === 'End' ? stops.length - 1 : event.key === 'ArrowRight' ? (index + 1) % stops.length : (index - 1 + stops.length) % stops.length
    event.preventDefault()
    stops[next]?.focus()
  }
  // In the open menu: arrows, Home and End move along the entries, Escape closes it and returns to the Diğer button.
  function onMenuKeyDown(event: React.KeyboardEvent<HTMLDivElement>) {
    const entries = Array.from(event.currentTarget.querySelectorAll<HTMLElement>('[role=menuitemradio]'))
    const index = entries.indexOf(document.activeElement as HTMLElement)
    if (event.key === 'Escape') { event.preventDefault(); setOpen(false); trigger.current?.focus(); return }
    const next = event.key === 'Home' ? 0 : event.key === 'End' ? entries.length - 1 : event.key === 'ArrowDown' ? (index + 1) % entries.length : event.key === 'ArrowUp' ? (index - 1 + entries.length) % entries.length : -1
    if (next < 0) return
    event.preventDefault()
    entries[next]?.focus()
  }
  // The tabs inside take focus (roving tabindex); the tablist only listens for their arrow keys.
  // eslint-disable-next-line jsx-a11y/interactive-supports-focus
  return <div ref={
    row
  }
    onKeyDown={
    onKeyDown
  }
    className={
    ['rv-tabs', 'rv-view-tabs', phone ? 'is-strip' : '', !phone && look >= 1 ? 'is-compact' : '', !phone && look >= 2 ? 'is-no-icons' : '', !phone && look >= 3 ? 'is-short-labels' : '', className].filter(Boolean).join(' ')
  }
    role="tablist"
    aria-label={
    ariaLabel
  }>
    {main.map(tab)}
    {
      (
        extra.length > 0 || (measuring && !phone)
      ) && <button ref={
        trigger
      }
        type="button"
        role="tab"
        aria-selected={
        Boolean(selectedExtra)
      }
        aria-haspopup="menu"
        aria-expanded={
        open
      }
        tabIndex={
        selectedExtra ? 0 : -1
      }
        className={
        `rv-view-tabs-more${selectedExtra ? ' is-active' : ''}`
      }
        onClick={
        () => setOpen(current => !current)
      }>
      {
        selectedExtra ? <>
          <span className="rv-tab-label">{selectedExtra.label}</span>
          {selectedExtra.count !== undefined && <span className="rv-tab-count">{selectedExtra.count}</span>}
        </> : <span className="rv-tab-label">
          <ViewTabIcon name="more" />Diğer{extra.some(item => item.countTone === 'warn') && <i className="rv-view-tabs-dot" role="img" aria-label="Dikkat gerektiren sekme var" />}
        </span>
      }
      <svg className="rv-view-tabs-chevron" viewBox="0 0 16 16" aria-hidden="true">{line('m4.5 6.5 3.5 3.5 3.5-3.5')}</svg>
    </button>}
    {open && position && createPortal(<div ref={menu} className="rv-view-tabs-menu" role="menu" tabIndex={-1} onKeyDown={onMenuKeyDown} aria-label={`${ariaLabel}: diğer`} style={{ top: position.top, right: position.right }}>
      {
        extra.map(item => <button key={
          item.value
        }
          type="button"
          role="menuitemradio"
          aria-checked={
          item.value === value
        }
          className={
          item.value === value ? 'is-active' : ''
        }
          onClick={
          () => { onChange(item.value); setOpen(false) }
        }>
          <span className="rv-tab-label">{item.label}</span>
          {item.count !== undefined && <span className="rv-tab-count">{item.count}</span>}
        </button>)
      }
    </div>, document.body)}
  </div>
}
