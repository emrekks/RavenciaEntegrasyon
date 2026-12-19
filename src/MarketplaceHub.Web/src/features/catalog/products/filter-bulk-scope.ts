// Ürünler › the list head's Toplu İşlemler (owner, 19 Dec 2026): the selection bar's actions over every product of the list's
// filter, not only the page on screen. A press reads the filter's products from the server (every page, 200 at a time, as the
// bar's Tümünü Seç does) and fixes their ids for the actions: the count a confirmation says is the count the action reaches
// ("Yol B" of the owner's plan; the bulk endpoints take ids, in their own chunks). Another filter drops what was read; a
// read is used again only while young and newer than the list's own last answer (a write refreshes the list).
import { useMemo, useState } from 'react'
import { loadAllPages } from '../../../shared/api'
import { bulkStatusPlan } from '../bulk-status-run'
import { readProductListPage, type ProductListItem } from '../product-list-item'
import type { MarketplaceConnection, Product } from '../shared'
import type { BulkContext, BulkHandlers, BulkScope } from './bulk-actions'
import { bulkSelectionContext } from './bulk-selection'
import { groupByFamily } from './product-family-key'

// What a bulk window works on, fixed when it opens: the bar's picked cards or the filter's products. records: the cards the
// page holds of them (each window reads what it needs beyond).
export type BulkTarget = { scope: BulkScope; ids: string[]; cardCount: number; records: Product[] }

type Snapshot = { key: string; items: Product[]; at: number }
const snapshotMaxAgeMs = 30_000

type Options = {
  // The list's filters as GET /products reads them (no page, no sort).
  filterKey: string
  // A filter is set (search, status tab, platform, stock or tag); without one the button is off.
  active: boolean
  totalCount: number
  listUpdatedAt: number
  elevatedDenied: boolean
  connections: readonly MarketplaceConnection[]
  // The page's windows, opened on the filter's products.
  open: (target: BulkTarget) => BulkHandlers
  notify: (title: string, message: string, kind: 'error' | 'info') => void
  refresh: () => unknown
}

export function useFilterBulk({ filterKey, active, totalCount, listUpdatedAt, elevatedDenied, connections, open, notify, refresh }: Options) {
  const [snapshot, setSnapshot] = useState<Snapshot | null>(null)
  const items = snapshot?.key === filterKey ? snapshot.items : null
  const read = useMemo(() => {
    if (!items) return null
    const byId = new Map(items.map(product => [product.id, product]))
    const ids = items.map(product => product.id)
    const statusOf = (id: string) => byId.get(id)?.status
    const target: BulkTarget = { scope: 'filter', ids, cardCount: groupByFamily(items).length, records: items }
    return { byId, target, activate: bulkStatusPlan(ids, statusOf, 'ACTIVE'), archive: bulkStatusPlan(ids, statusOf, 'ARCHIVED') }
  }, [items])
  const context: BulkContext | null = read ? bulkSelectionContext({ scope: 'filter', ids: read.target.ids, cardCount: read.target.cardCount, elevatedDenied, deleteDenied: true,
    records: read.target.records, connections, activate: read.activate, archive: read.archive }, open(read.target)) : null
  const off = !active ? 'Önce Filtre Seçin' : !totalCount ? 'Filtrede Ürün Yok' : undefined

  // Reads the filter's products unless a fresh read of the same filter is there; false when there is nothing to work on.
  async function prepare() {
    const key = filterKey
    if (snapshot?.key === key && Date.now() - snapshot.at < snapshotMaxAgeMs && snapshot.at >= listUpdatedAt) return true
    try {
      const all = readProductListPage(await loadAllPages<ProductListItem>(`/products?${key}`, 200))
      if (!all.items.length) { notify('Filtrede Ürün Yok', 'Filtreye uyan ürün kalmadı; liste yenileniyor.', 'info'); void refresh(); return false }
      setSnapshot({ key, items: all.items, at: Date.now() })
      return true
    } catch (err) {
      notify('Ürünler Okunamadı', err instanceof Error ? err.message : 'Filtredeki ürünler okunamadı.', 'error')
      return false
    }
  }
  return { context, prepare, off, recordOf: (id: string) => read?.byId.get(id) }
}
