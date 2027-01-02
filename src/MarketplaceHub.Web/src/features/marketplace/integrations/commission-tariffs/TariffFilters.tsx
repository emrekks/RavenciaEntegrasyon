import { useEffect, useRef, useState, type ChangeEvent, type FormEvent, type ReactNode } from 'react'
import { UiIcon, SearchInput, useConfirmDialog } from '../../../../shared/components'
import { parseTrNumber, trNumberInput } from '../../../../shared/tr-number'
import { useDismissable } from '../../../../shared/hooks/useDismissable'
import { PanelSelect } from '../../../../shared/PanelSelect'
import { useIsReadOnlyRole } from '../../../elevated-role'
import { type TariffBulk, tiers, type TariffFilter, noFilter, type TariffSort } from './tariff-helpers'

// A header click goes up, then down, then back to no order.
export function nextSort(filter: TariffFilter, sort: TariffSort): TariffFilter {
  if (filter.sort !== sort) return { ...filter, sort, dir: 'asc' }
  return filter.dir === 'asc' ? { ...filter, sort, dir: 'desc' } : { ...filter, sort: undefined, dir: undefined }
}

// A filter card's field as the other filter cards draw it: its label above the input or list.
export function FilterField({ label, className, children }: { label: string; className?: string; children: ReactNode }) {
  return <label className={['commission-field', className].filter(Boolean).join(' ')}><span>{label}</span>{children}</label>
}

// A range field: one label over the least and the most value, each still named on its own for a screen reader.
export function FilterRange({ label, inputMode, min, max, onMin, onMax, minLabel, maxLabel }: {
  label: string; inputMode: 'numeric' | 'decimal'; min: string; max: string
  onMin: (event: ChangeEvent<HTMLInputElement>) => void; onMax: (event: ChangeEvent<HTMLInputElement>) => void; minLabel: string; maxLabel: string
}) {
  return <div className="commission-field" role="group" aria-label={label}>
    <span>{label}</span>
    <span className="commission-filter-range">
      <input type="text" inputMode={inputMode} placeholder="Min" value={min} onChange={onMin} aria-label={minLabel} />
      <i aria-hidden="true">–</i>
      <input type="text" inputMode={inputMode} placeholder="Max" value={max} onChange={onMax} aria-label={maxLabel} />
    </span>
  </div>
}

// Temizle and Filtrele, closing the card on the right as on the other filter cards; each stays in place and fades while
// it has nothing to do (nothing to clear, nothing typed that is not applied yet).
export function FilterActions({ onClear, canClear, canApply }: { onClear: () => void; canClear: boolean; canApply: boolean }) {
  return <div className="commission-filter-actions">
    <button type="button" className="secondary commission-filter-clear" disabled={!canClear} onClick={onClear}>Temizle</button>
    <button type="submit" className="rv-button-primary commission-filter-apply" disabled={!canApply}>Filtrele</button>
  </div>
}
// The filled fields of a filter: a draft and the applied filter are the same while these are.
export const filterEntries = (filter: object) => JSON.stringify(Object.entries(filter).filter(([, field]) => field).sort(([a], [b]) => a.localeCompare(b)))
export const filterHasValue = (filter: object) => Object.entries(filter).some(([key, field]) => key !== 'search' && field)

export function SheetScrim({ onClose }: { onClose: () => void }) {
  // Escape closes the sheet too (a tablet with a keyboard), as it does every other sheet and window.
  const close = useRef(onClose)
  useEffect(() => { close.current = onClose })
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => { if (event.key === 'Escape') close.current() }
    document.addEventListener('keydown', onKey)
    return () => document.removeEventListener('keydown', onKey)
  }, [])
  return <span className="commission-sheet-scrim" aria-hidden="true" onClick={event => { event.stopPropagation(); onClose() }} />
}
export function SheetHead({ title }: { title: string }) {
  return <span className="commission-sheet-head" aria-hidden="true"><i className="commission-sheet-grab" /><b>{title}</b></span>
}

// The phone's search box over a list: the list follows the typing after a short pause.
export function PhoneSearch({ value, onSearch }: { value: string; onSearch: (value: string) => void }) {
  const [text, setText] = useState(value)
  const latest = useRef(onSearch)
  useEffect(() => { latest.current = onSearch })
  useEffect(() => {
    if (text === value) return undefined
    const timer = window.setTimeout(() => latest.current(text), 350)
    return () => window.clearTimeout(timer)
  }, [text, value])
  return <SearchInput nativeClear className="commission-search" aria-label="Ürün ara" placeholder="Ürün, barkod veya model kodu" value={text} onChange={event => setText(event.target.value)}
    onSearch={typed => { if (typed !== value) latest.current(typed) }} />
}

// The fields every one of these filters has; a page's own column (a price band, an offered price) goes by the name `column` gives.
type FormFields = Record<'name' | 'barcode' | 'model' | 'minStock' | 'maxStock' | 'category' | 'brand', string>
  & Partial<Record<'minProfit' | 'maxProfit' | 'minShare' | 'maxShare' | 'search', string>>
const choices = (items: string[], none: string) => [{ value: '', label: none }, ...items.map(item => ({ value: item, label: item }))]

// Which products a list shows, for the tariff and the promotion pages alike: the fields are typed first and applied with Filtrele (Enter too);
// Temizle empties them and shows every product again, and the phone's search box keeps its text.
export function ProductFilterForm<F extends FormFields>({ value, empty, categories = [], brands = [], column, columns, countOwn, note, onApply }: {
  value: F; empty: F; categories?: string[]; brands?: string[]
  column: keyof F; columns: Array<{ value: string; label: string }>
  // What of the page's own fields counts on the Filtre button, one entry per filter; READONLY has no column.
  countOwn: (costHidden: boolean) => unknown[]
  // Said when the file gave neither a category nor a brand.
  note: string | false; onApply: (filter: F) => void
}) {
  const [draft, setDraft] = useState(value)
  // READONLY sees no cost or profit (CostProfitVisibility): the column and profit-range filters are not offered.
  const costHidden = useIsReadOnlyRole()
  // On phones the fields stay closed behind a Filtre button (with the number of filters applied) and open as a sheet.
  const [open, setOpen] = useState(false)
  const put = (key: keyof F, text: string) => setDraft(current => ({ ...current, [key]: text }))
  const activeCount = [value.name, value.barcode, value.model, value.minStock || value.maxStock, value.category, value.brand, ...countOwn(costHidden)].filter(Boolean).length
  const send = (filter: F) => { onApply(filter); setOpen(false) }
  const apply = (event?: FormEvent) => { event?.preventDefault(); send(draft) }
  const clear = () => { setDraft(empty); send(value.search ? { ...empty, search: value.search } : empty) }
  const text = (label: string, key: 'name' | 'barcode' | 'model') => <FilterField label={label}>
    <SearchInput nativeClear value={draft[key]} onChange={event => put(key, event.target.value)} onSearch={() => apply()} />
  </FilterField>
  const pick = (label: string, key: 'category' | 'brand', items: string[]) => <FilterField label={label}>
    <PanelSelect ariaLabel={label} value={draft[key]} disabled={!items.length} options={choices(items, 'Tümü')} onChange={next => put(key, next)} />
  </FilterField>
  const range = (label: string, inputMode: 'numeric' | 'decimal', min: 'minStock' | 'minProfit' | 'minShare', max: 'maxStock' | 'maxProfit' | 'maxShare') => <FilterRange label={label} inputMode={inputMode}
    min={draft[min] ?? ''} max={draft[max] ?? ''} onMin={event => put(min, event.target.value)} onMax={event => put(max, event.target.value)}
    minLabel={`En az ${label.toLocaleLowerCase('tr')}`} maxLabel={`En çok ${label.toLocaleLowerCase('tr')}`} />
  return <div className="commission-filter-wrap">
    <button type="button" className="secondary commission-filter-toggle" aria-expanded={open} onClick={() => setOpen(current => !current)}>
      <UiIcon name="filter" />Filtre{activeCount > 0 && <em>{activeCount}</em>}
    </button>
    {open && <SheetScrim onClose={() => setOpen(false)} />}
  <form className={`commission-filters is-collapsible${open ? ' is-open' : ''}`} onSubmit={apply} aria-label="Ürün filtreleri">
    <SheetHead title="Filtre" />
    {text('Ürün Adı', 'name')}
    {text('Barkod', 'barcode')}
    {text('Model Kodu', 'model')}
    {range('Stok', 'numeric', 'minStock', 'maxStock')}
    {pick('Kategori', 'category', categories)}
    {pick('Marka', 'brand', brands)}
    {!costHidden && <FilterField label="Kolon Seçimi" className="commission-filter-band">
      <PanelSelect ariaLabel="Kolon Seçimi" value={String(draft[column] ?? '')} options={[{ value: '', label: 'Seçilmedi' }, ...columns]} onChange={next => put(column, next)} />
    </FilterField>}
    {!costHidden && draft[column] && <div className="commission-filter-profit">
      {range('Kâr Tutarı (₺)', 'decimal', 'minProfit', 'maxProfit')}
      {range('Kâr Oranı (%)', 'decimal', 'minShare', 'maxShare')}
    </div>}
    {note && !categories.length && !brands.length && <p className="commission-filter-note">{note}</p>}
    <FilterActions onClear={clear} canClear={filterHasValue(draft) || filterHasValue(value)} canApply={filterEntries(draft) !== filterEntries(value)} />
  </form>
  </div>
}

export function TariffFilters({ value, facets, onApply }: { value: TariffFilter; facets: { categories: string[]; brands: string[] } | undefined; onApply: (filter: TariffFilter) => void }) {
  return <ProductFilterForm value={value} empty={noFilter} categories={facets?.categories} brands={facets?.brands} onApply={onApply}
    column="profitTier" columns={tiers.map(tier => ({ value: String(tier), label: `${tier}. Fiyat Aralığı` }))}
    countOwn={costHidden => [!costHidden && value.profitTier, value.sort]}
    note={facets !== undefined && 'Kategori ve marka bu tarifede yok: tarife dosyası önceden yüklendi. Aynı dosyayı yeniden yüklediğinizde dolar.'} />
}

// A column's header with its order beside it: up (A–Z, low to high), down, then none. A band orders by what it leaves.
export function SortHeader({ label, sort, filter, onFilter, className }: { label: string; sort: TariffSort; filter: TariffFilter; onFilter: (filter: TariffFilter) => void; className?: string }) {
  const on = filter.sort === sort ? filter.dir ?? 'asc' : null
  // A band orders by what it leaves: READONLY sees no profit, so its band headings are plain.
  const costHidden = useIsReadOnlyRole()
  if (costHidden && /^tier[1-4]$/u.test(sort)) return <th scope="col" className={className}>{label}</th>
  return <th scope="col" className={className} aria-sort={on === 'asc' ? 'ascending' : on === 'desc' ? 'descending' : 'none'}>
    <button type="button" className={`commission-sort${on ? ' is-on' : ''}`} onClick={() => onFilter(nextSort(filter, sort))}
      title={on === null ? 'Artan sırala' : on === 'asc' ? 'Azalan sırala' : 'Sıralamayı kaldır'}>
      {label}<span aria-hidden="true">{on === 'asc' ? '↑' : on === 'desc' ? '↓' : '↕'}</span>
    </button>
  </th>
}

// Toplu Seçim: a column (a price band), then a criterion on its profit (its share
// of the cost or its amount) above or below a value, and the buttons that apply it, take that column's picks back or
// take every pick back.
export function BulkPicker({ bulk, onApply, onClearColumn, onClearAll }: { bulk: TariffBulk; onApply: (bulk: TariffBulk) => void; onClearColumn: (column: string) => void; onClearAll: () => void }) {
  const [open, setOpen] = useState(false)
  // Only the price bands can be picked as a column.
  const [column, setColumn] = useState(bulk.kind === 'tier' ? String(bulk.tier) : '')
  // There is no unconditional choice: a bulk pick always filters on profit, by share (%) unless the saved pick used an amount.
  const [criterion, setCriterion] = useState<'rate' | 'amount'>(bulk.minAmount != null || bulk.maxAmount != null ? 'amount' : 'rate')
  const [above, setAbove] = useState(bulk.maxRate == null && bulk.maxAmount == null)
  const [value, setValue] = useState(trNumberInput(bulk.minRate ?? bulk.minAmount ?? bulk.maxRate ?? bulk.maxAmount))
  const ref = useRef<HTMLDivElement>(null)
  useDismissable(open, [ref], () => setOpen(false))
  const limit = parseTrNumber(value)
  const valid = column !== '' && limit !== null
  const apply = () => {
    const tierColumn = /^[1-4]$/.test(column)
    const at = valid ? limit : null
    onApply({ kind: tierColumn ? 'tier' : column as TariffBulk['kind'], tier: tierColumn ? Number(column) : 1,
      minRate: criterion === 'rate' && above ? at : null, minAmount: criterion === 'amount' && above ? at : null,
      maxRate: criterion === 'rate' && !above ? at : null, maxAmount: criterion === 'amount' && !above ? at : null })
    setOpen(false)
  }
  // The picks are saved as they change, so taking them back is asked first (L47-8).
  const [confirm, confirmDialog] = useConfirmDialog()
  const askClear = async (message: string, clear: () => void) => {
    setOpen(false)
    if (await confirm({ title: 'Seçimler Kaldırılsın mı?', message: `${message} Geri alınamaz.`, confirmLabel: 'Seçimleri Kaldır', destructive: true })) clear()
  }
  const active = bulk.kind !== ''
  return <div className="commission-bulk" ref={ref}>
    {confirmDialog}
    <button type="button" className={`commission-bulk-trigger${active ? ' is-active' : ''}`} aria-haspopup="dialog" aria-expanded={open} onClick={() => setOpen(value => !value)}>
      {active && <em>Filtre Aktif</em>}Toplu Seçim <UiIcon name="chevronDown" size={14} />
    </button>
    {open && <SheetScrim onClose={() => setOpen(false)} />}
    {open && <div className="commission-bulk-popover" role="dialog" aria-label="Toplu seçim">
      <SheetHead title="Toplu Seçim" />
      <label htmlFor="commission-bulk-column"><span>Kolon</span>
        <PanelSelect id="commission-bulk-column" ariaLabel="Kolon" value={column} onChange={setColumn} options={[{ value: '', label: 'Kolon Seçimi' }, ...tiers.map(tier => ({ value: String(tier), label: `${tier}. Fiyat Aralığı` }))]} />
      </label>
      {column !== '' && <>
      <hr />
      <label htmlFor="commission-bulk-criterion"><span>Ölçüt</span>
        <PanelSelect id="commission-bulk-criterion"
          ariaLabel="Ölçüt"
          value={
          criterion
        }
          onChange={
          setCriterion
        }
          width={
          240
        }
          options={
          [{ value: 'rate', label: 'Kâr / Zarar Oranına Göre (%)' }, { value: 'amount', label: 'Kâr / Zarar Tutarına Göre (₺)' }]
        } />
      </label>
      <label htmlFor="commission-bulk-compare"><span>Karşılaştırma</span>
        <PanelSelect id="commission-bulk-compare"
          ariaLabel="Karşılaştırma"
          value={
          above ? 'above' : 'below'
        }
          onChange={
          next => setAbove(next === 'above')
        }
          width={
          240
        }
          options={
          [{ value: 'above', label: 'Verilenden Büyük Değerler' }, { value: 'below', label: 'Verilenden Küçük Değerler' }]
        } />
      </label>
      <label><span>Değer</span>
        <input type="text" inputMode="decimal" value={value} onChange={event => setValue(event.target.value)} placeholder={criterion === 'rate' ? 'ör. 30' : 'ör. 100'} />
      </label>
      <hr />
      <button type="button" className="rv-button-primary" disabled={!valid} onClick={apply}>Belirlenen Kriterlere Göre Seçimleri Yap</button>
      <button type="button" className="secondary is-danger" onClick={() => void askClear(`Bu tarifede ${column}. Fiyat Aralığı için yapılan bütün seçimler kaldırılacak.`, () => onClearColumn(column))}>Yapılan Seçimleri Kaldır</button>
      </>}
      <hr />
      <button type="button" className="secondary"
        onClick={() => void askClear('Bu tarifede yapılan bütün seçimler ve yazılan özel fiyatlar kaldırılacak.', () => { onClearAll(); setColumn(''); setCriterion('rate'); setValue('') })}>Tüm Kolonlardan Seçimleri Kaldır</button>
    </div>}
  </div>
}
