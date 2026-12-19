// Ürünler › the list head's Toplu İşlemler panel (owner, 19 Dec 2026), loaded on the first press with its stylesheet. It reads every
// product of the list's filter (all pages, 200 at a time, as Tümünü Seç does) and opens the selection bar's panel over them. The ids
// are fixed at that read, so the count a confirmation says is the count an action reaches ("Yol B" of the owner's plan: the bulk
// endpoints take ids, in their own chunks). Each press reads again.
import { useEffect, useLayoutEffect, useRef, useState, type RefObject } from 'react'
import { createPortal } from 'react-dom'
import { loadAllPages } from '../../../shared/api'
import { useDismissable } from '../../../shared/hooks/useDismissable'
import { bulkStatusPlan } from '../bulk-status-run'
import { readProductListPage, type ProductListItem } from '../product-list-item'
import type { Product } from '../shared'
import { bulkMenu, type BulkAction } from './bulk-actions'
import { bulkSelectionContext, type BulkTarget, type FilterBulkOptions } from './bulk-selection'
import { groupByFamily } from './product-family-key'
import { MegaPanel, PhoneSheet, focusFirstBulkItem } from './ProductSelectionBar'
import './filter-bulk.css'

type Props = FilterBulkOptions & {
  id: string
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

export function FilterBulkPanel({ id, filterKey, phone, wrap, trigger, onBusy, onClose, elevatedDenied, connections, open, notify }: Props) {
  const [read, setRead] = useState<ReturnType<typeof readOf> | null>(null)
  const [panel, setPanel] = useState<BulkAction | null>(null)
  const menu = useRef<HTMLDivElement>(null)
  // The page's callbacks as the last render had them: the read below runs once per opening.
  const latest = useRef({ onBusy, onClose, notify })
  useLayoutEffect(() => { latest.current = { onBusy, onClose, notify } })
  useEffect(() => {
    let live = true
    latest.current.onBusy(true)
    loadAllPages<ProductListItem>(`/products?${filterKey}`, 200).then(readProductListPage).then(all => {
      if (!live) return
      if (all.items.length) setRead(readOf(all.items))
      else { latest.current.notify('Filtrede Ürün Yok', 'Filtreye uyan ürün kalmadı.', 'info'); latest.current.onClose() }
    }, (error: unknown) => {
      if (!live) return
      latest.current.notify('Ürünler Okunamadı', error instanceof Error ? error.message : 'Filtredeki ürünler okunamadı.', 'error')
      latest.current.onClose()
    }).finally(() => { if (live) latest.current.onBusy(false) })
    return () => { live = false }
  }, [filterKey])
  useDismissable(Boolean(read) && !phone, [wrap], onClose, { triggerRef: trigger })
  // Opened (or back from an item's panel): the first enabled item takes the focus.
  useLayoutEffect(() => { if (read && !panel && menu.current) focusFirstBulkItem(menu.current) }, [read, panel])
  if (!read) return null
  const context = bulkSelectionContext({ scope: 'filter', ids: read.target.ids, cardCount: read.target.cardCount, elevatedDenied, deleteDenied: true,
    records: read.target.records, connections, activate: read.activate, archive: read.archive }, open(read.target))
  const sections = bulkMenu()
  if (phone) return createPortal(<PhoneSheet context={context} sections={sections} trigger={trigger} close={onClose} />, document.body)
  return <MegaPanel id={id} context={context} sections={sections} panel={panel} setPanel={setPanel} menu={menu} trigger={trigger} close={onClose} />
}
