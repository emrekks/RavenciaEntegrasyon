import { useCallback, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { DockActions, useDockHost } from './components/dock-actions'
import { RrModal } from './ui/rr-components'
import './draft-edits.css'

// Typing into a stock or price box only makes a draft; nothing is saved (and so nothing reaches a marketplace) until
// the person presses Kaydet in the DraftSaveBar and confirms. One hook and one bar for every window that edits values
// in place (Hızlı Stok, Hızlı Fiyat, Stok ve Fiyat Güncelle).
export type DraftEntry<V> = { value: V; original: V }
export type DraftEdits<V> = {
  entries: ReadonlyMap<string, DraftEntry<V>>
  count: number
  get: (key: string) => DraftEntry<V> | undefined
  // A value equal to the original is no change: the draft is dropped.
  set: (key: string, value: V, original: V) => void
  revert: (key: string) => void
  revertAll: () => void
  remove: (keys: Iterable<string>) => void
  // Everything the work sets and removes, as one change: a value applied to 2.000 rows copies the drafts once, not 2.000 times.
  together: (work: () => void) => void
}

export function useDraftEdits<V>(equal: (left: V, right: V) => boolean = (left, right) => left === right): DraftEdits<V> {
  const [entries, setEntries] = useState<ReadonlyMap<string, DraftEntry<V>>>(() => new Map())
  type Step = (next: Map<string, DraftEntry<V>>) => void
  const gathered = useRef<Step[] | null>(null)
  const change = useCallback((steps: readonly Step[]) => {
    if (gathered.current) gathered.current.push(...steps)
    else setEntries(current => { const next = new Map(current); for (const step of steps) step(next); return next })
  }, [])
  const set = useCallback((key: string, value: V, original: V) => change([next => { if (equal(value, original)) next.delete(key); else next.set(key, { value, original: next.get(key)?.original ?? original }) }]), [change, equal])
  const remove = useCallback((keys: Iterable<string>) => { const gone = [...keys]; change([next => { for (const key of gone) next.delete(key) }]) }, [change])
  const together = useCallback((work: () => void) => {
    if (gathered.current) { work(); return }
    const steps: Step[] = gathered.current = []
    try { work() } finally { gathered.current = null; change(steps) }
  }, [change])
  const revert = useCallback((key: string) => remove([key]), [remove])
  const revertAll = useCallback(() => setEntries(new Map()), [])
  const get = useCallback((key: string) => entries.get(key), [entries])
  return useMemo(() => ({ entries, count: entries.size, get, set, revert, revertAll, remove, together }), [entries, get, set, revert, revertAll, remove, together])
}

// The browser's own "leave the page?" question while a draft exists (a closed tab, a reload, a link out of the app).
export function useUnsavedChangesGuard(active: boolean) {
  useEffect(() => {
    if (!active) return
    const warn = (event: BeforeUnloadEvent) => { event.preventDefault(); event.returnValue = '' }
    window.addEventListener('beforeunload', warn)
    return () => window.removeEventListener('beforeunload', warn)
  }, [active])
}

// What a draft set holds, named in the dialog title ("Stok Kaydedilsin mi?") and in the result toast ("Stok Kaydedildi").
export type DraftKind = 'stock' | 'price' | 'cost' | 'mixed'
export const draftKindNoun: Record<DraftKind, string> = { stock: 'Stok', price: 'Fiyat', cost: 'Maliyet', mixed: 'Değişiklikler' }
// Said by every confirmation that saves a stock or a price.
export const autoSendNote = 'Otomatik gönderimi açık pazaryerlerine de gider.'
export const draftKindOf = (stock: number, other: number, cost = 0): DraftKind => [stock, other, cost].filter(Boolean).length !== 1 ? 'mixed' : stock ? 'stock' : cost ? 'cost' : 'price'

// The foot's state: ONE line in one place (the text changes between the states, the line does not move); a line that does not fit
// ends in an ellipsis and its full text is the tooltip. A failure is red, a save done has a small green tick.
export type DraftResult = { text: string; tone?: 'ok' | 'error' }
function FootText({ tone, children }: { tone?: 'ok' | 'error'; children: ReactNode }) {
  const line = useRef<HTMLSpanElement>(null)
  useLayoutEffect(() => { const text = line.current?.textContent ?? ''; if (line.current && line.current.title !== text) line.current.title = text })
  const toneClass = tone === 'error' ? ' rv-draftbar-warn' : tone === 'ok' ? ' rv-draftbar-ok' : ''
  return <span className={`rr-note rv-draftbar-text rv-draftbar-text-foot${toneClass}`} role={tone === 'error' ? 'alert' : 'status'}>
    <span ref={line} className="rv-draftbar-l1">{children}</span>
  </span>
}

// A small confirmation above the window (its own backdrop): Vazgeç goes back (Esc and a press outside too) and nothing is lost.
// A save (enter) is also confirmed by Enter and Ctrl+Enter and starts on its primary button; leaving starts on the safe one.
export function DraftConfirm({ title, lines = [], warnings = [], note, cancelLabel, confirmLabel, danger = false, enter = false, onCancel, onConfirm }: {
  title: string; lines?: string[]; warnings?: string[]; note?: string; cancelLabel: string; confirmLabel: string; danger?: boolean; enter?: boolean; onCancel: () => void; onConfirm: () => void
}) {
  const done = useRef(false)
  const confirm = () => { if (!done.current) { done.current = true; onConfirm() } }
  const confirmRef = useRef(confirm)
  confirmRef.current = confirm
  useEffect(() => {
    if (!enter) return
    const press = (event: KeyboardEvent) => {
      if (event.key !== 'Enter' || event.repeat || event.defaultPrevented || event.isComposing) return
      if (!(event.ctrlKey || event.metaKey) && event.target instanceof HTMLButtonElement) return
      event.preventDefault(); confirmRef.current()
    }
    document.addEventListener('keydown', press)
    return () => document.removeEventListener('keydown', press)
  }, [enter])
  const bodyId = useId()
  return <RrModal title={title} size="sm" role="alertdialog" describedBy={bodyId} closeButton={false} modalClass="rv-draft-confirm" onClose={onCancel}
    foot={<>
      <span className="rr-note" />
      <button type="button" className="rr-btn" data-autofocus={enter ? undefined : true} onClick={onCancel}>{cancelLabel}</button>
      <button type="button" className={`rr-btn ${danger ? 'rr-danger' : 'rr-primary'}`} data-autofocus={enter ? true : undefined} onClick={confirm}>{confirmLabel}</button>
    </>}>
    <div id={bodyId} className="rv-draft-confirm-body">
      {lines.map(line => <p key={line}>{line}</p>)}
      {warnings.map(line => <p key={line} className="rv-draftbar-warn" role="alert">{line}</p>)}
      {note && <p className="rr-note">{note}</p>}
    </div>
  </RrModal>
}

// The unsaved work of a window asks before it is thrown away: "Kapatırsanız 16 değişiklik silinir."
export function DraftLeaveDialog({ count, onStay, onLeave }: { count?: number; onStay: () => void; onLeave: () => void }) {
  const line = count ? `Kapatırsanız ${count} değişiklik silinir.` : 'Kapatırsanız bu penceredeki değişiklikler silinir.'
  return <DraftConfirm title="Kaydedilmemiş Değişiklikler Var" lines={[line]} cancelLabel="Düzenlemeye Dön" confirmLabel="Sil ve Kapat" danger onCancel={onStay} onConfirm={onLeave} />
}

// The save bar of every in-place editor. In a window it is the window's own foot (variant "foot", the one place to save): one calm
// line on the left ("Değişiklik yok", "3 değişiklik kaydedilmedi", the problem, "Kaydediliyor…", the result of the last save),
// "Vazgeç" (drops the drafts; "Kapat" when there are none) and the primary "Kaydet" on the right. Kaydet opens one confirmation
// dialog (what will change, where it goes). On a page (variant "strip"; no screen uses it today) it is a sticky strip with the same words.
export function DraftSaveBar({ variant = 'strip', count, busy = false, invalid = '', lead, hint, kind, facts, warnings, notice, result, onSave, onDiscard, onClose }: {
  variant?: 'strip' | 'foot'
  // A short phrase before the status on a phone ("5 Seçili"); it is not drawn on a wide screen.
  lead?: string
  // One sentence about what is not offered yet: only while nothing is unsaved (the foot says one thing at a time); a phone shows it alone.
  hint?: string
  count: number
  busy?: boolean
  // Why Kaydet is off (a draft that does not pass its checks); empty when it can be saved.
  invalid?: string
  kind: DraftKind
  // The dialog: what will change, the warnings (big price jumps) and where it goes.
  facts: string[]
  warnings?: string[]
  notice?: string
  // The outcome of the last save, in the foot's one line; only while editing.
  result?: DraftResult
  onSave: () => void
  onDiscard: () => void
  // "Kapat" while there is nothing to discard.
  onClose?: () => void
}) {
  const [confirming, setConfirming] = useState(false)
  const dock = useDockHost()
  useEffect(() => { if (!count) setConfirming(false) }, [count])
  const foot = variant === 'foot'
  if (!count && !foot) return null
  const state: DraftResult | undefined = busy ? { text: 'Kaydediliyor…' } : count && invalid ? { text: invalid, tone: 'error' } : result
  const text = state ? state.text : <>{lead ? <span className="rv-draftbar-lead">{lead}, </span> : null}{count ? <><b>{count} değişiklik</b> kaydedilmedi</>
    : hint ? <><span className="rv-draftbar-none">Değişiklik yok. </span><span className="rv-draftbar-alone">{hint}</span></> : 'Değişiklik yok'}</>
  const actions = <>
    <button type="button" className="rr-btn" onClick={count ? onDiscard : onClose} disabled={busy}>{count ? 'Vazgeç' : 'Kapat'}</button>
    <button type="button" className="rr-btn rr-primary rv-draftbar-save" disabled={busy || !count || Boolean(invalid)} title={invalid || undefined}
      data-count={count || undefined} onClick={() => setConfirming(true)}>{busy ? 'Kaydediliyor…' : 'Kaydet'}</button>
  </>
  // A strip on a phone is not drawn in the page: Vazgeç / Kaydet go to the dock's task bar and the state to the strip above it.
  const bar = !foot && dock?.phone
    ? <DockActions label="Kaydedilmemiş değişiklikler" info={{ end: text }}>{actions}</DockActions>
    : foot
    ? <><FootText tone={state?.tone}>{text}</FootText><span className="rv-draftbar-actions">{actions}</span></>
    : <div className="rv-draftbar" role="region" aria-label="Kaydedilmemiş değişiklikler"><span className="rv-draftbar-text">{text}</span><span className="rv-draftbar-actions">{actions}</span></div>
  return <>{bar}{confirming && count > 0 && <DraftConfirm title={`${draftKindNoun[kind]} Kaydedilsin mi?`} lines={facts} warnings={warnings} note={notice} cancelLabel="Vazgeç" confirmLabel="Kaydet" enter
    onCancel={() => setConfirming(false)} onConfirm={() => { setConfirming(false); onSave() }} />}</>
}
