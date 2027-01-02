// Ürünler › the list head's Toplu İşlemler panel (owner, 19 Dec 2026), loaded on the first press with its stylesheet. Its top line is
// the page's filter (FilterBulkFilters.tsx): a pick there filters the list too. With a filter it reads every product of it (all pages,
// 200 at a time, as Tümünü Seç does) and the selection bar's actions work on them. The ids are fixed at that read, so the count a
// confirmation says is the count an action reaches ("Yol B" of the owner's plan: the bulk endpoints take ids, in their own chunks).
// Another filter reads again; until the read is in, and without a filter, the actions are off.
import { useEffect, useLayoutEffect, useRef, useState, type RefObject } from 'react'
import { createPortal } from 'react-dom'
import { loadAllPages } from '../../../shared/api'
import { useDismissable } from '../../../shared/hooks/useDismissable'
import { bulkStatusPlan } from '../bulk-status-run'
import { readProductListPage, type ProductListItem } from '../product-list-item'
import type { Product } from '../shared'
import { bulkMenu, type BulkAction } from './bulk-actions'
import { bulkSelectionContext, bulkUpdateMenu, type BulkTarget, type FilterBulkOptions } from './bulk-selection'
import { FilterBulkFilters } from './FilterBulkFilters'
import { groupByFamily } from './product-family-key'
import { MegaPanel, PhoneSheet, focusFirstBulkItem, megaFootText } from './ProductSelectionBar'
import './filter-bulk.css'
import { messageOf } from '../../../shared/message-of'

type Props = FilterBulkOptions & {
  id: string
  // A filter is set (the list is not every product); filterKey: its query, sort included.
  active: boolean
  filterKey: string
  phone: boolean
  wrap: RefObject<HTMLSpanElement | null>
  trigger: RefObject<HTMLButtonElement | null>
  onBusy: (busy: boolean) => void
  onClose: () => void
}

function readOf(items: Product[]) {
  const byId = new Map(items.map(product => [product.id, product]))
  const ids = items.map(product => product.id)
  const statusOf = (id: string) => byId.get(id)?.status
  const target: BulkTarget = { scope: 'filter', ids, cardCount: groupByFamily(items).length, records: items }
  return { target, activate: bulkStatusPlan(ids, statusOf, 'ACTIVE'), archive: bulkStatusPlan(ids, statusOf, 'ARCHIVED') }
}
const none = readOf([])
type Read = { key: string; value: ReturnType<typeof readOf> | null }

export function FilterBulkPanel({ id, active, filterKey, phone, wrap, trigger, onBusy, onClose, elevatedDenied, connections, open, notify, filters }: Props) {
  // The last read: the filter it was for, and its products (null when it failed).
  const [read, setRead] = useState<Read | null>(null)
  const [panel, setPanel] = useState<BulkAction | null>(null)
  const menu = useRef<HTMLDivElement>(null)
  // The page's callbacks as the last render had them: the read below runs once per filter.
  const latest = useRef({ onBusy, notify })
  useLayoutEffect(() => { latest.current = { onBusy, notify } })
  useEffect(() => {
    if (!active) { latest.current.onBusy(false); return }
    const abort = new AbortController()
    latest.current.onBusy(true)
    loadAllPages<ProductListItem>(`/products?${filterKey}`, { limit: 200, signal: abort.signal }).then(readProductListPage).then(all => {
      if (!abort.signal.aborted) setRead({ key: filterKey, value: readOf(all.items) })
    }, (error: unknown) => {
      if (abort.signal.aborted) return
      setRead({ key: filterKey, value: null })
      latest.current.notify('Ürünler Okunamadı', messageOf(error, 'Filtredeki ürünler okunamadı.'), 'error')
    }).finally(() => { if (!abort.signal.aborted) latest.current.onBusy(false) })
    return () => abort.abort()
  }, [active, filterKey])
  useDismissable(!phone, [wrap], onClose, { triggerRef: trigger })
  // The panel stays inside the window (as the selection bar's, which opens up from the bar and scrolls inside): it opens under the
  // list head, or above it when there is more room there and too little below, and takes at most the room on that side; the
  // filter line and the foot stay in view, the columns scroll. Measured on opening and when the window changes size.
  useLayoutEffect(() => {
    const root = menu.current
    const head = root?.closest<HTMLElement>('.pbulk-head')
    if (!root || !head) return
    const place = () => {
      const box = head.getBoundingClientRect()
      const top = Math.max(0, document.querySelector('.rv-topbar')?.getBoundingClientRect().bottom ?? 0)
      const below = window.innerHeight - box.bottom - 16
      const above = box.top - top - 16
      const up = below < Math.min(root.scrollHeight, 360) && above > below
      root.dataset.side = up ? 'up' : 'down'
      root.style.setProperty('--pbulk-room', `${Math.max(160, Math.floor(up ? above : below))}px`)
    }
    place()
    window.addEventListener('resize', place)
    return () => window.removeEventListener('resize', place)
  }, [panel])
  const fresh = active && read?.key === filterKey ? read : null
  const current = fresh?.value ?? none
  // Opened, its products read, or back from an item's panel: the first enabled item takes the focus, unless a filter field has it
  // (a search being typed keeps its cursor); with nothing to act on yet, the first filter field.
  useLayoutEffect(() => {
    const root = menu.current
    if (!root || panel || root.querySelector('.pbulk-filters')?.contains(document.activeElement)) return
    if (current.target.ids.length) focusFirstBulkItem(root)
    else root.querySelector<HTMLElement>('.pbulk-filters button')?.focus({ preventScroll: true })
  }, [current, panel])
  const note = !active ? 'Önce Filtre Seçin' : !fresh ? 'Filtredeki ürünler okunuyor' : !fresh.value ? 'Filtredeki ürünler okunamadı'
    : !current.target.ids.length ? 'Filtrede ürün yok' : undefined
  const context = bulkSelectionContext({ scope: 'filter', ids: current.target.ids, cardCount: current.target.cardCount, elevatedDenied, deleteDenied: true,
    records: current.target.records, updateMenu: bulkUpdateMenu(current.target.records, connections), activate: current.activate, archive: current.archive }, open(current.target))
  const sections = bulkMenu()
  const scope = note ?? megaFootText(context, sections.reduce((sum, entry) => sum + entry.actions.length, 0))
  if (phone) return createPortal(<PhoneSheet context={context} sections={sections} trigger={trigger} close={onClose} head={<FilterBulkFilters filters={filters} note={scope} />} />, document.body)
  return <MegaPanel id={id} context={context} sections={sections} panel={panel} setPanel={setPanel} menu={menu} trigger={trigger} close={onClose}
    head={<FilterBulkFilters filters={filters} />} note={note} />
}
