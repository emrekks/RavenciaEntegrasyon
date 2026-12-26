import { UiIcon } from '../../../../shared/components'
import { PlatformSquareMark } from '../../../../shared/platform-square-mark'
import { count, theirOwn } from './gap-texts'
import type { ShownStep } from './gap-steps'
import { leftOutCountText } from '../../publication-left-out-variants'

export type SideStatus = { tone: 'ok' | 'warning' | 'busy'; text: string }
export type SideItem = { id: string; name: string; platformCode?: string; status: SideStatus }

// The left of "Eksikleri Gider": the selected stores with a plain status ("Hazır", "2 adım kaldı", "Kategori seçilmeli"), then the
// products' own information, filled once for every store. On a phone they are cards above the steps, two in a row.
export function GapSide({ stores, products, selected, onSelect }: { stores: readonly SideItem[]; products: SideItem | null; selected: string; onSelect: (id: string) => void }) {
  return <nav className="pg-side" aria-label="Mağazalar ve ürün bilgileri">
    <p className="pg-side-caption">Mağazalar</p>
    <div className="pg-side-list">{stores.map(item => <SideButton key={item.id} item={item} on={item.id === selected} onSelect={onSelect} />)}</div>
    {products && <>
      <p className="pg-side-caption">Tüm Mağazalar İçin</p>
      <div className="pg-side-list is-shared"><SideButton item={products} on={products.id === selected} onSelect={onSelect} /></div>
    </>}
  </nav>
}

function SideButton({ item, on, onSelect }: { item: SideItem; on: boolean; onSelect: (id: string) => void }) {
  return <button type="button" className={`pg-side-item${on ? ' is-on' : ''}`} aria-pressed={on} aria-label={`${item.name}: ${item.status.text}`} onClick={() => onSelect(item.id)}>
    <span className="pg-side-line">
      {item.platformCode ? <PlatformSquareMark code={item.platformCode} name={item.name} size="sm" /> : <span className="pg-side-icon"><UiIcon name="products" size={14} /></span>}
      <span className="pg-side-text"><b>{item.name}</b><Status status={item.status} /></span>
    </span>
  </button>
}

export function Status({ status }: { status: SideStatus }) {
  const mark = status.tone === 'ok' ? <UiIcon name="check" size={14} /> : status.tone === 'busy' ? <UiIcon name="loader" size={14} /> : <span className="pg-dot" aria-hidden="true" />
  return <span className={`pg-status is-${status.tone}`}>{mark}{status.text}</span>
}

// What a store's left item says: "Kontrol ediliyor" while it is checked, "Hazır", "Kategori seçilmeli" when only a category it lacks is
// left, else the steps left. With no step left a store is not ready while the fields of a category mapped just now are on their way
// (`waiting`: their gaps may follow), nor when a record of it could not be read (`unread`: nothing is known about it); a ready one says
// how many variants its send goes without (`leftOut`).
export function storeStatus(steps: readonly ShownStep[], checking: boolean, { waiting = false, unread = false, leftOut = 0 } = {}): SideStatus {
  const open = steps.filter(step => step.state !== 'done')
  if (checking || waiting && !open.length) return { tone: 'busy', text: 'Kontrol ediliyor' }
  if (unread && !open.length) return { tone: 'warning', text: 'Okunamayan kayıt var' }
  if (!open.length) return leftOut ? { tone: 'warning', text: leftOutCountText(leftOut) } : { tone: 'ok', text: 'Hazır' }
  const only = open.length === 1 && open[0].live?.kind === 'category' ? open[0].live : null
  if (only?.kind === 'category' && only.cells.some(cell => cell.lacking)) return { tone: 'warning', text: 'Kategori seçilmeli' }
  return { tone: 'warning', text: `${count(open.length)} adım kaldı` }
}

// The head of the chosen store's steps: its name, "3 adımın 1'i tamam" and a bar per step; the button checks again what it lists.
export function MainHead({ name, platformCode, note, steps, busy, onRecheck }: {
  name: string
  platformCode?: string
  // Under "Ürün Bilgileri", what it is for instead of the count.
  note?: string
  steps: readonly ShownStep[]
  busy: boolean
  onRecheck: () => void
}) {
  const done = steps.filter(step => step.state === 'done').length
  const current = steps.findIndex(step => step.state !== 'done')
  return <header className="pg-main-head">
    {platformCode ? <PlatformSquareMark code={platformCode} name={name} size="sm" /> : <span className="pg-side-icon"><UiIcon name="products" size={14} /></span>}
    <h3>{name}</h3>
    <span className="pg-main-note">{note ?? (steps.length ? `${count(steps.length)} adımın ${theirOwn(done)} tamam` : 'Eksik yok')}</span>
    {steps.length > 1 && <span className="pg-progress" aria-hidden="true">
      {steps.map((step, index) => <span key={step.key} className={step.state === 'done' ? 'is-done' : index === current ? 'is-current' : undefined} />)}
    </span>}
    <button type="button" className="pg-icon-button rv-icon-button" aria-label="Yeniden Kontrol Et" title="Yeniden Kontrol Et" disabled={busy} onClick={onRecheck}><UiIcon name="refresh" size={16} /></button>
  </header>
}
