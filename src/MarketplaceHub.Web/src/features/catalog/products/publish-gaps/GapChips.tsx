import { PlatformSquareMark } from '../../../../shared/platform-square-mark'
import { productsFilter, type GapFilter } from './collect-gaps'
import type { GapStore } from './GapParts'
import { count } from './gap-texts'
import type { PublishGaps } from './gap-types'

// The filter over the list: everything, a store's own decisions, or what is missing on the products. The chosen chip stays while its
// own list is empty (a store whose last gap was just saved). On a phone a store goes by its logo.
export function GapChips({ gaps, stores, filter, onFilter }: { gaps: PublishGaps; stores: readonly GapStore[]; filter: GapFilter; onFilter: (filter: GapFilter) => void }) {
  const chip = (value: GapFilter, label: string, total: number, code?: string) => {
    const on = filter === value
    return <button key={value} type="button" className={`pg-chip${on ? ' is-on' : ''}`} aria-pressed={on} aria-label={`${label}: ${count(total)}`} onClick={() => onFilter(value)}>
      {code && <PlatformSquareMark code={code} name={label} size="sm" />}<span className={code && 'pg-chip-store'}>{label}</span><b>{count(total)}</b>
    </button>
  }
  return <div className="pg-chips" role="group" aria-label="Eksikleri süz">
    {chip('', 'Tümü', gaps.total)}
    {stores.filter(store => gaps.byStore.has(store.id) || filter === store.id).map(store => chip(store.id, store.name, gaps.byStore.get(store.id) ?? 0, store.platformCode))}
    {(gaps.productTotal > 0 || filter === productsFilter) && chip(productsFilter, 'Ürün Bilgisi', gaps.productTotal)}
  </div>
}
