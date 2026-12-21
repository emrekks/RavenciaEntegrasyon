import { useEffect, useEffectEvent, useLayoutEffect, useRef, useState, type CSSProperties, type MouseEvent, type ReactNode, type RefObject } from 'react'
import { BrandSymbol } from '../components/BrandSymbol'
import { rememberPageSize } from '../sticky-sort'
import { previewSrcSet, thumbnailSources, thumbnailSrcSet, thumbnailUrl } from '../product-thumbnail'
import { orderPlatformLogoSource, platformLogoSource } from '../platform-logos'
import { InvoiceGlyph, type InvoiceGlyphKind } from './invoice-state-glyph'
import { errorText, RetryRing } from '../components/AsyncState'
import { autoRetryLine, useAutoRetry } from '../hooks/useAutoRetry'
import '../../styles/components/rr-components.css'
import { lockPageScroll } from '../hooks/useScrollLock'
import { useDismissable } from '../hooks/useDismissable'

// Building blocks of the panel (WEB-ALTYAPI-12: moved here from features/marketplace/returns-ui.tsx, which re-exports
// them), first drawn for the returns page in docs/tasarim-onerileri/iadeler-yeni.html. Class names carry the "rr-"
// prefix of styles/components/rr-components.css (formerly features/marketplace/returns-sade.css, moved whole and
// imported here at the same point, so the CSS order of every chunk stays the same).

import { RrIcon, RrModal } from './rr-modal'

export { RrIcon, RrModal, type IconName } from './rr-modal'

// Conjunctions and particles stay lower case inside a title ("Fiyat ve Stok", "Gönderilsin mi?").
const titleSmallWords = new Set(['ve', 'ile', 'veya', 'ya', 'da', 'de', 'ki', 'mi', 'mı', 'mu', 'mü', 'için'])

// Words in title case, Turkish rules (i → İ).
export function titleTr(value: string) {
  let first = true
  return value.split(/(\s+)/).map(part => {
    if (!part.trim()) return part
    const keepSmall = !first && titleSmallWords.has(part.replace(/[?!.,…]+$/, ''))
    first = false
    return keepSmall ? part : part.charAt(0).toLocaleUpperCase('tr-TR') + part.slice(1)
  }).join('')
}

// Progress ring: how far the return (or its invoice) has come, coloured by its state.
export type RingTone = 'prog' | 'move' | 'wait' | 'ok' | 'bad' | 'off'
export function RrRing({ tone, progress, label, detail, detailClass, detailTitle }: { tone: RingTone; progress: number; label: string; detail?: ReactNode; detailClass?: string; detailTitle?: string }) {
  const value = Math.round(Math.max(0, Math.min(1, progress)) * 100)
  return <span className={`rr-ring rr-tone-${tone}`}>
    <svg viewBox="0 0 20 20" aria-hidden="true"><circle className="rr-trk" cx="10" cy="10" r="7.5" />{value > 0 && <circle className="rr-val" cx="10" cy="10" r="7.5" pathLength={100} strokeDasharray={`${value} 100`} />}</svg>
    <span><b>{label}</b>{detail ? <small className={detailClass ? `rr-${detailClass}` : undefined} title={detailTitle} aria-label={detailTitle}>{detail}</small> : null}</span>
  </span>
}

// Status tags carry the state glyph of the invoices page.
const stateGlyph: Record<string, InvoiceGlyphKind> = {
  'Talep Oluşturuldu': 'placed', 'Kargo Bekliyor': 'packing', 'Kargoya Verildi': 'carrier', 'İade Taşımada': 'carrier',
  'Aksiyon Bekliyor': 'waiting', 'Ön Onay Bekliyor': 'waiting', 'İnceleme Talebi Gönderildi': 'sending', 'İncelemede': 'sending',
  'Onaylandı': 'done', 'Kısmen Onaylandı': 'done', 'Tamamlandı': 'done', 'Reddedildi': 'failed', 'İhtilaflı': 'failed', 'İptal Edildi': 'cancelled', 'Askıya Alındı': 'cancelled',
  'Fatura Bekliyor': 'waiting', 'Faturası Mevcut': 'done', 'Fatura İletiliyor': 'sending', 'Fatura İletilemedi': 'failed', 'Fatura Oluşturulamadı': 'failed', 'Fatura İptal': 'cancelled',
  'Bekliyor': 'idle', 'Sırada': 'waiting', 'İşlem Tamamlanamadı': 'failed', 'Onay Bekliyor': 'waiting', 'Stok Eşlemesi Gerekli': 'failed',
}
export function RrBadge({ label, tone, glyph }: { label: string; tone?: 'bad' | 'ok' | 'warn' | 'info'; glyph?: InvoiceGlyphKind }) {
  const kind = glyph ?? stateGlyph[label] ?? (tone === 'ok' ? 'done' : tone === 'bad' ? 'failed' : tone === 'warn' ? 'waiting' : tone === 'info' ? 'sending' : 'idle')
  return <span className={`rr-badge${tone ? ` rr-${tone}` : ''}`} data-state={kind}><InvoiceGlyph kind={kind} />{label}</span>
}

// Platform wordmarks cropped to their ink and sized by the same visual area, so a wide mark (Pazarama) and a compact
// one (N11) look equally big. Crop boxes were measured on the 48px artwork in public/platforms/returns.
const marks: Record<string, { key: string; nw: number; nh: number; x0: number; y0: number; w: number; h: number; weight: number; fy: number }> = {
  TRENDYOL: { key: 'trendyol', nw: 152, nh: 48, x0: 2, y0: 0, w: 144, h: 48, weight: 1.25, fy: 30.5 },
  HEPSIBURADA: { key: 'hepsiburada', nw: 145, nh: 48, x0: 0, y0: 9, w: 145, h: 26, weight: 1.08, fy: 22 },
  PAZARAMA: { key: 'pazarama', nw: 208, nh: 48, x0: 0, y0: 0, w: 208, h: 35, weight: 0.95, fy: 13 },
  N11: { key: 'n11', nw: 94, nh: 48, x0: 1, y0: 1, w: 92, h: 46, weight: 0.92, fy: 27 },
  SHOPIFY: { key: 'shopify', nw: 157, nh: 48, x0: 0, y0: 0, w: 157, h: 48, weight: 1, fy: 28 },
}
// fy: the artwork row where the lettering's body (x-height band) is centred; an order card lifts the mark by the
// distance from its box centre so the lettering, not the box, is level with the order number.
const MARK_AREA = 1350, MARK_MAX_H = 26, MARK_MAX_W = 104

export function RrWordmark({ code, name }: { code: string | null | undefined; name: string }) {
  const mark = marks[(code ?? '').toUpperCase()]
  // A platform without a cropped mark (PttAVM) shows its logo at the marks' height instead of plain text.
  const logo = mark ? null : orderPlatformLogoSource(code)
  if (!mark) return logo ? <span className="rr-wordmark" role="img" aria-label={name} style={{ height: MARK_MAX_H - 4, '--rr-mark-h': `${MARK_MAX_H - 4}px` } as CSSProperties}><img src={logo} alt="" style={{ position: 'static', height: '100%', width: 'auto', maxWidth: MARK_MAX_W, objectFit: 'contain' }} /></span> : <span className="rr-wordmark-text">{name}</span>
  const ratio = mark.w / mark.h
  let height = Math.sqrt(MARK_AREA / ratio) * mark.weight
  height = Math.min(height, MARK_MAX_H, MARK_MAX_W / ratio)
  const box = { w: Math.round(height * ratio), h: Math.round(height) }
  const scale = Math.min(box.w / mark.w, box.h / mark.h)
  const dy = Math.round((mark.y0 + mark.h / 2 - mark.fy) * scale * 2) / 2
  return <span className="rr-wordmark" role="img" aria-label={name} style={{ width: box.w, height: box.h, '--rr-mark-dy': `${dy}px`, '--rr-mark-h': `${box.h}px` } as CSSProperties}>
    <img src={`/platforms/returns/mark-${mark.key}.png`} alt="" style={{ width: mark.nw * scale, height: mark.nh * scale, left: -mark.x0 * scale, top: (box.h - mark.h * scale) / 2 - mark.y0 * scale }} />
  </span>
}

// Square platform logos (popups, the platform filter).
// PttAVM has no return icon of its own: its entry names its square logo, so every marketplace is in the map.
const logoSources: Record<string, string> = {
  TRENDYOL: '/platforms/returns/icon-trendyol.png',
  HEPSIBURADA: '/platforms/returns/icon-hepsiburada.png',
  PAZARAMA: '/platforms/returns/icon-pazarama.png',
  N11: '/platforms/returns/icon-n11.png',
  SHOPIFY: '/platforms/returns/icon-shopify.png',
  PTTAVM: '/platforms/pttavm.webp',
}
export function RrLogo({ code, large }: { code: string | null | undefined; large?: boolean }) {
  // A platform outside the map still shows its square logo, never nothing.
  const source = logoSources[(code ?? '').trim().toUpperCase()] ?? platformLogoSource(code)
  return source ? <img className={`rr-logo${large ? ' rr-lg' : ''}`} src={source} alt="" /> : <span className={`rr-logo${large ? ' rr-lg' : ''}`} aria-hidden="true" />
}

// Closes a popover on an outside press, Escape, a route change or another popover opening (shared/hooks/useDismissable).
export function useOutsideClose(open: boolean, ref: RefObject<HTMLElement | null>, onClose: () => void) {
  useDismissable(open, [ref], () => onClose())
}

// One trigger with its popover beneath it.
// A table that scrolls sideways would clip a popover that hangs below its row, and inside the phone filter sheet an
// inline popover pushed the sheet's fields down. In both places the popover is pinned to the screen instead: in the
// sheet above its field (below only when there is no room above), in a table below its trigger (above when there is
// no room below). It closes once anything scrolls.
function useScrollAreaPopover(open: boolean, ref: RefObject<HTMLElement | null>, close: () => void) {
  const closePopover = useEffectEvent(() => close())
  useLayoutEffect(() => {
    const host = ref.current
    if (!open || !host) return
    const sheet = host.closest('.rr-fopen')
    const area = sheet ?? host.closest('.rr-tblwrap')
    // On phones the Ürünler selection bar's Toplu İşlemler menu (wrapped in .rr-bulk-menu) is a bottom sheet as well.
    const phone = window.matchMedia?.('(max-width: 760px)').matches ?? false
    const pop = host.querySelector<HTMLElement>(phone ? ':scope > .rr-menu, :scope > .rr-pop, :scope > .rr-bulk-menu > .rr-menu' : ':scope > .rr-menu, :scope > .rr-pop')
    if (!pop) return
    // On phones a menu outside a dropdown anchor is a bottom sheet (pinned by the stylesheet), on a page, in a table
    // (the Ürünler card İşlemler) or inside a window. Sheet and scrim open in the top layer: a window's translate,
    // will-change or backdrop blur made the window the box a fixed sheet is placed in, so the sheet floated inset in the
    // window instead of sitting at the bottom of the screen at full width (owner, 10 Nov 2026). The top layer is placed
    // against the screen whatever its ancestors do, and above everything; the DOM stays where it is, so focus, Escape
    // and the outside press still treat it as part of its anchor and window.
    if (!sheet && !host.classList.contains('rr-dropdown') && !pop.classList.contains('rr-static') && phone && getComputedStyle(pop).position === 'fixed') {
      if (typeof pop.showPopover === 'function') {
        const scrim = host.querySelector<HTMLElement>(':scope > .rr-anchor-scrim')
        if (scrim && getComputedStyle(scrim).display !== 'none') {
          scrim.setAttribute('popover', 'manual')
          scrim.showPopover()
        }
        pop.style.setProperty('margin', '0', 'important')
        pop.setAttribute('popover', 'manual')
        pop.showPopover()
      }
      return
    }
    // Already pinned by the stylesheet: leave it. Every other popover is pinned to the screen and opened in the top
    // layer, so no card, scroll box, sticky header or sidebar can clip or cover it.
    if (!sheet && !area && getComputedStyle(pop).position === 'fixed') return
    const pin = (styles: Record<string, string>) => Object.entries(styles).forEach(([key, value]) => pop.style.setProperty(key, value, 'important'))
    // In the sheet the popover first leaves the flow (the open list had grown the sheet and lifted the field), then
    // the field is measured where it really sits.
    if (sheet) pin({ position: 'fixed', 'overflow-y': 'auto', margin: '0', 'box-shadow': '0 16px 40px rgb(0 0 0 / 35%)' })
    const anchor = host.getBoundingClientRect()
    if (sheet) pin({ 'max-height': `${Math.max(160, Math.min(320, anchor.top - 16))}px` })
    // A dropdown anchor (the card İşlemler) opens under its trigger, left edges aligned, at least as wide as the trigger.
    const dropdown = !sheet && host.classList.contains('rr-dropdown')
    if (dropdown) pin({ width: 'max-content', 'min-width': `${anchor.width}px`, 'max-width': `${window.innerWidth - 16}px`, right: 'auto' })
    // A filter or form field (a full-width .rr-trigger: Stok Durumu, Platform, PanelSelect) opens exactly as wide as its
    // bar, left edges aligned (owner, 8 Nov 2026); a bar narrower than its longest option gives the list that option's
    // width, no more (owner, 10 Nov: a fixed 200 px made the 96 px Tablo Boyutu list "gereksiz geniş").
    // An action menu (İşlemler, Toplu İşlemler) is not a field: it keeps its own width (min 250), never the 91 px of its button.
    const actionMenu = pop.classList.contains('rr-menu') && !host.closest('.rr-fld')
    const field = !sheet && !dropdown && !actionMenu && host.querySelector(':scope > .rr-trigger') !== null
    if (field) {
      pin({ width: 'max-content', 'min-width': '0', 'max-width': 'none' })
      // The list's own max-content width, rounded up (offsetWidth rounds 164.4 down to 164 and the longest option wrapped).
      const ownWidth = Math.ceil(parseFloat(getComputedStyle(pop).width) || pop.offsetWidth)
      const fieldWidth = `${Math.min(Math.max(anchor.width, ownWidth), window.innerWidth - 16)}px`
      pin({ width: fieldWidth, 'min-width': fieldWidth, 'max-width': fieldWidth, right: 'auto' })
    }
    // Width and height at layout size: the list grows in from .92 as it opens (styles/motion.css).
    // Its place too: the drawn rect is scaled while it grows (a list held to the right of its trigger, as Sayfa Başına,
    // sat 7 px off its trigger), so the place is read from the layout offsets when there is an offset parent.
    const scaled = pop.getBoundingClientRect()
    const holder = pop.offsetParent instanceof HTMLElement ? pop.offsetParent : null
    const origin = holder?.getBoundingClientRect()
    const drawn = holder && origin ? { top: origin.top + holder.clientTop + pop.offsetTop, left: origin.left + holder.clientLeft + pop.offsetLeft } : scaled
    const box = { top: drawn.top, left: drawn.left, width: pop.offsetWidth, height: pop.offsetHeight, bottom: drawn.top + pop.offsetHeight }
    const above = anchor.top - box.height - 6
    const below = anchor.bottom + 6
    const top = sheet
      ? (above > 8 ? above : below)
      : (box.bottom > window.innerHeight - 8 && above > 8 ? above : box.top)
    const width = sheet ? anchor.width : box.width
    const left = Math.max(8, Math.min(sheet || dropdown || field ? anchor.left : box.left, window.innerWidth - width - 8))
    pin({ position: 'fixed', top: `${top}px`, left: `${left}px`, right: 'auto', bottom: 'auto', margin: '0', width: `${width}px`, transform: 'none', 'z-index': '1000' })
    if (typeof pop.showPopover === 'function') {
      pop.setAttribute('popover', 'manual')
      pop.showPopover()
    }
    // A tall list (İade Sebebi) stays inside the screen and scrolls within itself instead of running off the bottom.
    if (!sheet && top + box.height > window.innerHeight - 8) pin({ 'max-height': `${Math.max(160, window.innerHeight - top - 12)}px`, 'overflow-y': 'auto' })
    // A positioned head-cell anchor (z-index 70) caps the pinned popover's z-index at its own, so a popover flipped
    // above its row slid under the filter card (z-index 80); the anchor is lifted while it is open.
    const hostZ = host.style.getPropertyValue('z-index')
    const hostZPriority = host.style.getPropertyPriority('z-index')
    if (!sheet) host.style.setProperty('z-index', '1000', 'important')
    const onScroll = (event: Event) => { if (!(event.target instanceof Node && pop.contains(event.target))) closePopover() }
    const onResize = () => closePopover()
    window.addEventListener('scroll', onScroll, true)
    window.addEventListener('resize', onResize)
    return () => {
      window.removeEventListener('scroll', onScroll, true)
      window.removeEventListener('resize', onResize)
      if (!sheet) host.style.setProperty('z-index', hostZ, hostZPriority)
    }
  }, [open, ref])
}

// An open popover never rides along with the screen: once the page or any box around it scrolls, it closes (owner,
// 10 Nov 2026: the Ürünler Toplu İşlemler menu stayed glued to the sticky selection bar). Scrolling inside the anchor
// (the popover's own long list) keeps it open. The phone bottom sheet is modal and stays until it is dismissed.
function useCloseOnScroll(open: boolean, ref: RefObject<HTMLElement | null>, close: () => void) {
  const closePopover = useEffectEvent(() => close())
  useEffect(() => {
    const host = ref.current
    if (!open || !host) return
    // Phones: the sheet is modal; a scroll there (a list, the address bar, a focused search box) must not close it.
    if (window.matchMedia?.('(max-width: 760px)').matches) return
    const onScroll = (event: Event) => {
      if (event.target instanceof Node && host.contains(event.target)) return
      if (host.querySelector(':scope > .rr-anchor-scrim[popover]')) return
      closePopover()
    }
    window.addEventListener('scroll', onScroll, true)
    return () => window.removeEventListener('scroll', onScroll, true)
  }, [open, ref])
}

export function RrAnchor({ trigger, children, className }: { trigger: (open: boolean, toggle: () => void) => ReactNode; children: (close: () => void) => ReactNode; className?: string }) {
  const [open, setOpen] = useState(false)
  const ref = useRef<HTMLSpanElement>(null)
  useOutsideClose(open, ref, () => setOpen(false))
  useScrollAreaPopover(open, ref, () => setOpen(false))
  useCloseOnScroll(open, ref, () => setOpen(false))
  // On phones the popover is a bottom sheet; the scrim (shown there only) takes the tap that closes it, so the tap
  // never reaches the button underneath (a label print, say). preventDefault: inside a <label> the tap would otherwise be
  // forwarded to the trigger button and reopen the list.
  // An action menu closes once one of its items was chosen, whichever caller built the menu (the Siparişler menu ignored
  // the close callback and stayed open). Runs after the item's own handler (bubbling). An item opts out with
  // data-keep-open, a submenu trigger with aria-haspopup, a checkbox item with role menuitemcheckbox. A key press
  // (click detail 0) gives focus back to the trigger.
  const closeOnItem = (event: MouseEvent<HTMLSpanElement>) => {
    if (!open || !(event.target instanceof Element)) return
    const item = event.target.closest<HTMLElement>('[role="menuitem"]')
    if (!item || !event.currentTarget.contains(item) || item.hasAttribute('data-keep-open') || item.hasAttribute('aria-haspopup') || item.matches(':disabled, [aria-disabled="true"]')) return
    if (event.detail === 0 && event.currentTarget.firstElementChild instanceof HTMLElement) event.currentTarget.firstElementChild.focus()
    setOpen(false)
  }
  // eslint-disable-next-line jsx-a11y/click-events-have-key-events, jsx-a11y/no-static-element-interactions -- delegated: items are buttons, so Enter and Space arrive here as clicks
  return <span ref={ref} onClick={closeOnItem} className={['rr-anchor', className].filter(Boolean).join(' ')}>{trigger(open, () => setOpen(value => !value))}{open && <span className="rr-anchor-scrim" aria-hidden="true" onClick={event => { event.preventDefault(); event.stopPropagation(); setOpen(false) }} />}{open && children(() => setOpen(false))}</span>
}

// "Sayfa Başına": a short list that opens right under its box (a native select opens its own list over the box on phones).
// remember: the list page whose size is kept for the next visit (storedPageSize). label false: the box alone, where the list head
// has no room for the words (Ürünler on a phone); the box still says what it is to a screen reader.
export function RrPageSize({ value, sizes, onChange, remember, label = true }: { value: number; sizes: number[]; onChange: (size: number) => void; remember?: string; label?: boolean }) {
  return <span className="rr-psize">{label && 'Sayfa Başına'}<RrAnchor className="rr-psize-anchor" trigger={(open, toggle) => <button type="button" className="rr-in rr-psize-btn" aria-haspopup="listbox" aria-expanded={open} aria-label={`Sayfa başına ${value} kayıt`} onClick={toggle}><span>{value}</span><RrIcon name="chev" /></button>}>{close => <div className="rr-pop rr-static rr-psize-pop" role="listbox" aria-label="Sayfa başına kayıt">{sizes.map(size => <button type="button" role="option" key={size} aria-selected={size === value} className={`rr-opt${size === value ? ' rr-on' : ''}`} onClick={() => { if (remember) rememberPageSize(remember, size); onChange(size); close() }}>{size}</button>)}</div>}</RrAnchor></span>
}

// Single-choice filter popover used under table heads and filter fields.
export function RrColumnPop({ label, options, value, onPick, right, width = 240 }: { label: string; options: Array<{ value: string; label: string }>; value: string; onPick: (value: string) => void; right?: boolean; width?: number }) {
  const active = value !== 'ALL'
  return <div className={`rr-pop${right ? ' rr-right' : ''}`} role="dialog" aria-label={label} style={{ minWidth: width }}><div className="rr-ph"><span>{label}</span>{active && <button type="button" className="rr-btn rr-link" onClick={() => onPick('ALL')}>Temizle</button>}</div>{options.map((option, index) => { const on = active ? option.value === value : index === 0; return <button key={option.value} type="button" className={`rr-opt${on ? ' rr-on' : ''}`} role="radio" aria-checked={on} onClick={() => onPick(option.value)}><span className="rr-radio" aria-hidden="true" /><span className="rr-grow">{option.label}</span></button> })}</div>
}

// Table head cell with an optional sort button and filter popover.
export function RrHeadCell({ label, active, extra, pop, sort, onSort }: { label: string; active?: boolean; extra?: ReactNode; pop?: (close: () => void) => ReactNode; sort?: 'asc' | 'desc' | null; onSort?: () => void }) {
  return <th scope="col" className={active ? 'rr-has-filter' : undefined}><span className="rr-hf">{extra}{label}{onSort && <button type="button" className={`rr-sortbtn${sort ? ' rr-on' : ''}`} onClick={onSort} aria-pressed={Boolean(sort)} aria-label={`${label} sırala${sort === 'asc' ? ', düşükten yükseğe' : sort === 'desc' ? ', yüksekten düşüğe' : ''}`}><RrIcon name="sortv" /></button>}{pop && <RrAnchor trigger={(_open, toggle) => <button type="button" className="rr-fbtn" onClick={toggle} aria-label={`${label} filtresini aç`}><RrIcon name="filter" /></button>}>{pop}</RrAnchor>}</span></th>
}

// The filter card. On phones only the search field stays in the page; a "Filtre" button (with the number of active
// filters) opens every other field in a sheet from the bottom, which closes again on Filtrele, Temizle or a tap outside.
export function RrFilterCard({ active, children }: { active: number; children: ReactNode }) {
  const [open, setOpen] = useState(false)
  const card = useRef<HTMLDivElement>(null)
  useEffect(() => {
    if (!open) return
    return lockPageScroll()
  }, [open])
  useDismissable(open, [card], () => setOpen(false))
  // eslint-disable-next-line jsx-a11y/click-events-have-key-events, jsx-a11y/no-static-element-interactions -- delegated: closes the sheet after one of its buttons ran, which keyboards trigger too
  return <div ref={card} className={`rr-fcard${open ? ' rr-fopen' : ''}`} onClick={event => { if (open && (event.target as Element).closest('.rr-fbtns button')) setOpen(false) }}>
    <button type="button" className="rr-btn rr-ftoggle" aria-expanded={open} onClick={() => setOpen(true)}><RrIcon name="filter" />Filtre{active > 0 && <span className="rr-fcount">{active}</span>}</button>
    {open && <div className="rr-fscrim" aria-hidden="true" onClick={() => setOpen(false)} />}
    {children}
  </div>
}

// Loading and error states inside popups (same as the panel's).
export function RrLoading({ text = 'Veriler yükleniyor…' }: { text?: string }) {
  return <div className="rr-state rr-loading" role="status" aria-live="polite"><span className="rr-mark"><BrandSymbol style={{ width: 30, height: 30, objectFit: 'contain' }} /></span><strong>{text}</strong><p>Bu birkaç saniye sürebilir.</p><span className="rr-bar"><i /></span></div>
}
export function RrError({ error, onRetry }: { error: unknown; onRetry?: () => void }) {
  const retry = useAutoRetry(error, onRetry)
  const message = error instanceof Error && error.message ? errorText(error) : 'Sunucuya ulaşılamadı. İnternet bağlantınızı kontrol edin.'
  return <div className="rr-state rr-error" role="alert">{retry ? <RetryRing retry={retry} /> : <span className="rr-mark"><RrIcon name="alert" /></span>}<strong>Veriler alınamadı</strong><p>{message}{retry && <span aria-hidden="true"> {autoRetryLine(retry)}</span>}</p>{retry && <div className="rv-state-actions"><button type="button" className="rr-btn rr-primary" disabled={retry.retrying} onClick={retry.now}><RrIcon name="refresh" />{retry.stopped ? 'Tekrar Dene' : 'Şimdi Dene'}</button>{!retry.stopped && !retry.retrying && <button type="button" className="rr-btn rr-quiet" onClick={retry.stop}>Durdur</button>}</div>}</div>
}

// Every 2:3 product image: a framed button that opens the preview, with the unit count bubble.
export { thumbnailUrl } from '../product-thumbnail'

// `priority`: a frame in the first rows of a list loads at once and first; the others wait until they scroll near.
// The frames are 40-92 px wide (2:3): the 168 px copy covers them up to 2x density, the 480 px one beyond.
// frame: the frame's CSS width where the call site fixes it (sizes of the srcset); without it the standard frame (56 px, large 74 px, 92 px on a phone).
export function RrThumb({ src, fallbackSrc, quantity, large, small, onOpen, alt, priority, frame }: { src: string | null | undefined; fallbackSrc?: string | null; quantity?: number; large?: boolean; small?: boolean; onOpen?: () => void; alt: string; priority?: boolean; frame?: number }) {
  // Each address that fails moves to the next (thumbnailSources); after the last one the frame says no photo is known.
  const [stage, setStage] = useState(0)
  useEffect(() => setStage(0), [src, fallbackSrc])
  const sources = thumbnailSources(src, fallbackSrc)
  const shown = sources[stage] ?? null
  // Only a small copy offers a srcset; the original and the catalogue photo behind it are plain, so a failing srcset moves on once and never loops.
  const frameWidth = frame ?? (large ? 74 : 56)
  const srcSet = shown && shown !== src && shown !== fallbackSrc ? thumbnailSrcSet(shown, frameWidth) : undefined
  const sizes = !srcSet ? undefined : shown?.endsWith('?w=168') ? '(max-width: 760px) 92px, 76px' : frame ? `${frame}px` : `(max-width: 760px) 92px, ${frameWidth}px`
  const content = <>{shown ? <img key={shown} src={shown} srcSet={srcSet} sizes={sizes} width={frame ?? (large ? 72 : 56)} height={frame ? Math.round(frame * 1.5) : large ? 108 : 84} alt="" loading={priority ? 'eager' : 'lazy'} fetchPriority={priority ? 'high' : undefined} decoding="async" referrerPolicy="no-referrer" onError={() => setStage(value => value + 1)} /> : <span className="rr-thumb-none" title="Görsel yok"><RrIcon name="image" size={16} /></span>}{quantity ? <span className="rr-qb" data-q={Math.min(quantity, 5)} role="img" aria-label={`${quantity} adet`}>{quantity}</span> : null}</>
  const className = `rr-thumb${large ? ' rr-lg' : ''}${small ? ' rr-sm' : ''}`
  return onOpen ? <button type="button" className={className} onClick={event => { event.preventDefault(); event.stopPropagation(); onOpen() }} aria-label={`${alt} görselini büyüt`}>{content}</button> : <span className={className} role="img" aria-label={alt}>{content}</span>
}

// Product photo preview (2:3): the title first, its codes under it; the next source is tried when one fails to load.
// Our own photos open as the 480 px copy, or the original on a high-density screen (previewSrcSet).
export function RrImagePreview({ title, crumb, sources, onClose }: { title: string; crumb?: string; sources: string[]; onClose: () => void }) {
  // `crumb` is the codes line ("Model Kodu: … · Renk: …"); it is shown under the title, never above it.
  // Each photo is tried as given and then as its small CDN copy; when none of them loads the frame says so instead of staying a dark box.
  const candidates = [...new Set(sources.flatMap(value => [value, thumbnailUrl(value)]))]
  const [index, setIndex] = useState(0)
  const [loaded, setLoaded] = useState(false)
  const source = candidates[index]
  const srcSet = source ? previewSrcSet(source) : undefined
  const next = () => { setLoaded(false); setIndex(value => value + 1) }
  const state = !source ? (candidates.length ? 'failed' : 'empty') : loaded ? 'loaded' : 'loading'
  return <RrModal title={title} desc={crumb || undefined} size="img" onClose={onClose}><div className="rr-img-preview" data-state={state}>{source
    ? <img key={source} src={srcSet ? thumbnailUrl(source, 480) : source} srcSet={srcSet} sizes={srcSet ? '(max-width: 760px) 92vw, 430px' : undefined} alt={title} referrerPolicy="no-referrer" onLoad={event => { if (event.currentTarget.naturalWidth > 0) setLoaded(true); else next() }} onError={next} />
    : <><RrIcon name="image" />{state === 'failed' && <span className="rr-img-fail" role="status">Görsel yüklenemedi</span>}</>}</div></RrModal>
}
