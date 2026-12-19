// Ürünler › the list head's Toplu İşlemler panel: its filter line (owner, 19 Dec 2026, "popup kısmından yapalım filtrelemeyi"). The
// page's own filter fields, set from inside the panel: Durum, Stok Durumu, Etiket (Etiketsiz too), Platform and a short search. There
// is one filter: a pick here filters the list as well, and the panel reads the filter's products again (FilterBulkPanel.tsx).
// A phone stacks the fields in the panel's bottom sheet.
import { SearchInput } from '../../../shared/components'
import { RrAnchor, RrColumnPop, RrIcon } from '../../../shared/ui/rr-components'
import { allPlatformsFilterGroup, productPlatformFilterGroups } from '../product-platform-filter'
import type { FilterBulkFilters as Filters } from './bulk-selection'
import { productStatusOptions, productStockOptions } from './product-list-filter-options'
import { ProductPlatformFilterPop } from './ProductPlatformFilterPop'
import { ProductTagFilterField } from './ProductTagFilterField'

type Option = { value: string; label: string }

// What the Platform field says: "Trendyol: Aktif", "Tüm Platformlar: Hatalı", a store name, or Tümü.
function platformLabel(value: string) {
  if (!value) return 'Tümü'
  const group = [allPlatformsFilterGroup, ...productPlatformFilterGroups].find(item => item.options.some(option => option.value === value))
  const option = group?.options.find(item => item.value === value)
  return group && option ? `${group.label}: ${option.label}` : value
}

function Choice({ label, options, value, onPick }: { label: string; options: Option[]; value: string; onPick: (value: string) => void }) {
  return <div className="rr-fld"><small>{label}</small>
    <RrAnchor trigger={(open, toggle) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} aria-haspopup="dialog" aria-expanded={open} onClick={toggle}>
      <span>{options.find(option => option.value === (value || 'ALL'))?.label}</span><RrIcon name="chev" /></button>}>
      {close => <RrColumnPop label={label} options={options} value={value || 'ALL'} onPick={next => { onPick(next === 'ALL' ? '' : next); close() }} />}
    </RrAnchor>
  </div>
}

// note: the line a phone shows under the fields (the desktop panel says it in its foot).
export function FilterBulkFilters({ filters, note }: { filters: Filters; note?: string }) {
  const { status, setStatus, stock, setStock, tags, setTags, platform, setPlatform, search, setSearch, platforms } = filters
  return <div className="pbulk-filters" role="group" aria-label="Filtre">
    <Choice label="Durum" options={productStatusOptions} value={status} onPick={setStatus} />
    <Choice label="Stok Durumu" options={productStockOptions} value={stock} onPick={setStock} />
    <ProductTagFilterField value={tags} onChange={setTags} manage={false} />
    <div className="rr-fld"><small>Platform</small>
      <RrAnchor trigger={(open, toggle) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} aria-haspopup="dialog" aria-expanded={open} onClick={toggle}>
        <span>{platformLabel(platform)}</span><RrIcon name="chev" /></button>}>
        {close => <ProductPlatformFilterPop value={platform} platforms={platforms} onPick={setPlatform} close={close} />}
      </RrAnchor>
    </div>
    <label className="rr-fld pbulk-fsearch"><small>Ürün Ara</small>
      <SearchInput className="rr-in" aria-label="Ürün ara" placeholder="Ad, Kod veya Barkod" value={search} onChange={event => setSearch(event.target.value)} /></label>
    {note && <span className="pbulk-fnote" role="status">{note}</span>}
  </div>
}
