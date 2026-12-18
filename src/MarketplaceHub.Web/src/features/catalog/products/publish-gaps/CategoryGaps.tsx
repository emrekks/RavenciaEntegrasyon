import { memo, useMemo, useState, type CSSProperties } from 'react'
import { useQueries } from '@tanstack/react-query'
import { hubApi } from '../../../../shared/api'
import type { ApiAnswer } from '../../../../shared/api/api-answer'
import { queryKeys } from '../../../../shared/api/query-keys'
import { UiIcon } from '../../../../shared/components'
import { ValuePicker, pickerOptions, type PickerOption } from '../../../marketplace/mappings/ValuePicker'
import { GapNote, GapSection, StoreName, type GapStore } from './GapParts'
import { count, parentPath } from './gap-texts'
import { decidable } from './collect-gaps'
import type { CategoryCell, CategoryGap, CategoryRow, MappedCategory } from './gap-types'
import { keptFor, type GapChoice } from './save-choices'
import type { GapWork } from './use-gap-choices'

type CategoryChoices = { snapshotId: string; options: PickerOption[] }

// The categories a product can be listed in (active leaves) by their path; the closed cell shows the category's own name.
const toList = (answer: ApiAnswer<'getReferenceDataCategories'>): CategoryChoices => {
  const leaves = answer.items.filter(item => item.isLeaf && item.isActive)
  return { snapshotId: answer.snapshotId, options: pickerOptions(leaves.map(item => ({ externalId: item.externalId, name: item.path?.trim() || item.name }))).map((option, index) => ({ ...option, short: leaves[index].name })) }
}

const settledText = { mapped: 'Eşlendi', live: 'Zaten yayında', unknown: 'Kontrol edilemedi' }

// "Kategori Eşlemeleri": a row per panel category, a column per store that lacks it or has it mapped. A mapped category shows what it
// is mapped to with "Değiştir" (owner, 18 Dec: a wrong choice was not correctable here), which puts the same picker in its place, empty.
// A store's list (1.3 MB on Trendyol) is read when one of its pickers is opened first. Nothing is chosen or offered by name.
// More than three stores do not fit side by side: each category is then a block with a labelled cell per store.
export function CategoryGaps({ rows, stores, work, canSave, busy }: { rows: CategoryRow[]; stores: readonly GapStore[]; work: GapWork; canSave: boolean; busy: boolean }) {
  const [opened, setOpened] = useState<ReadonlySet<string>>(new Set())
  const columns = stores.filter(store => rows.some(row => decidable(row.cells.get(store.id))))
  const lists = useQueries({
    queries: columns.map(store => ({
      queryKey: queryKeys.referenceCategories(store.id),
      queryFn: ({ signal }: { signal: AbortSignal }) => hubApi<ApiAnswer<'getReferenceDataCategories'>>(`/reference-data/categories?connectionId=${encodeURIComponent(store.id)}`, { signal }),
      enabled: opened.has(store.id),
      staleTime: 60_000,
      retry: false,
      select: toList
    }))
  })
  const open = useMemo(() => (connectionId: string) => setOpened(current => current.has(connectionId) ? current : new Set([...current, connectionId])), [])
  const total = rows.reduce((sum, row) => sum + [...row.cells.values()].filter(cell => cell.state === 'gap').length, 0)

  return <GapSection title="Kategori Eşlemeleri" total={total} hint="Bir kez seçilir, o kategorideki tüm ürünler için geçerli olur">
    <div className={`pg-cat${columns.length > 3 ? ' is-stacked' : ''}`} style={{ '--pg-cols': columns.length } as CSSProperties}>
      <div className="pg-row pg-head" aria-hidden="true"><span>Panel Kategorisi</span>{columns.map(store => <StoreName key={store.id} store={store} />)}</div>
      {rows.map(row => <div key={row.categoryId} className="pg-row" role="group" aria-label={row.name}>
        <div className="pg-name"><strong>{row.name}</strong><small>{count(row.models)} seçili model</small></div>
        {columns.map((store, index) => {
          const cell = row.cells.get(store.id) ?? { state: 'unknown' as const }
          const list = lists[index]
          return <div key={store.id} className={`pg-cell is-${cell.state}`}>
            <StoreName store={store} />
            <CategoryCellView cell={cell} store={store} list={list.data} listState={list.isError ? 'missing' : 'loading'}
              choice={decidable(cell) ? keptFor(work.choices, cell.gap) : undefined} saved={decidable(cell) && keptFor(work.saved, cell.gap) === true}
              changing={decidable(cell) && work.changing.has(cell.gap.key)} canSave={canSave} busy={busy} onOpen={open} onChoose={work.choose} onStart={work.startChange} onStop={work.stopChange} />
          </div>
        })}
        {columns.map(store => {
          const cell = row.cells.get(store.id)
          if (!decidable(cell)) return null
          const refusal = keptFor(work.refusals, cell.gap)
          return refusal ? <GapNote key={store.id} store={store.name} tone="error">{refusal}</GapNote>
            : cell.gap.stale && !keptFor(work.saved, cell.gap) ? <GapNote key={store.id} store={store.name} tone="info">Kayıtlı eşleme güncel kategori listesine uymuyor; aynı kategoriyi ya da yenisini seçin.</GapNote> : null
        })}
      </div>)}
    </div>
  </GapSection>
}

const CategoryCellView = memo(function CategoryCellView({ cell, store, list, listState, choice, saved, changing, canSave, busy, onOpen, onChoose, onStart, onStop }: {
  cell: CategoryCell
  store: GapStore
  list: CategoryChoices | undefined
  listState: 'loading' | 'missing'
  choice: GapChoice | undefined
  saved: boolean
  changing: boolean
  canSave: boolean
  busy: boolean
  onOpen: (connectionId: string) => void
  onChoose: GapWork['choose']
  onStart: GapWork['startChange']
  onStop: GapWork['stopChange']
}) {
  if (!decidable(cell)) return <span className={`pg-settled is-${cell.state}`}>{cell.state === 'mapped' && <UiIcon name="check" size={14} />}{settledText[cell.state]}</span>
  const { gap } = cell
  if (saved) return <span className="pg-settled is-mapped"><UiIcon name="check" size={14} />Kaydedildi</span>
  const current = gap.current
  if (current && (!canSave || !(changing || choice))) return <MappedView current={current} gap={gap} store={store} canSave={canSave} busy={busy} onChange={() => { onStart(gap); onOpen(store.id) }} />
  if (!canSave) return <span className="pg-settled">{gap.stale ? 'Eşleme güncel değil' : 'Eşlenmemiş'}</span>
  const picker = <ValuePicker value={choice?.externalId ?? ''} valueLabel={choice?.label} options={list?.options ?? []} label={`${gap.categoryName} için ${store.name} kategorisi`} noun="kategori" fitOptions
    placeholder={current ? 'Yeni Kategori Seçin' : gap.stale ? 'Yeniden Seçin' : 'Kategori Seçin'} disabled={busy} onOpen={() => onOpen(store.id)}
    suggest={savedCategory(gap, list)} suggestTitle="Kayıtlı Eşleme"
    notice={list ? undefined : <p className="vp-none">{listState === 'missing' ? `${store.name} kategori listesi henüz alınmamış. Eşleştirmeler sayfasından kategori listesini eşitleyin.` : `${store.name} kategori listesi yükleniyor…`}</p>}
    onChange={externalId => onChoose(gap, externalId && list ? { externalId, label: list.options.find(option => option.value === externalId)?.short ?? externalId, snapshotId: list.snapshotId } : null)} />
  if (!current) return picker
  return <span className="pg-change">{picker}
    <button type="button" className="pg-icon-button" aria-label={`${gap.categoryName} için ${store.name} kategorisini değiştirmekten vazgeç`} title="Vazgeç" disabled={busy} onClick={() => onStop(gap)}><UiIcon name="close" size={14} /></button>
  </span>
})

// What the store has now: the category's name, and the path above it (Bebek Giyim / Kız Bebek) in small, then "Değiştir".
function MappedView({ current, gap, store, canSave, busy, onChange }: { current: MappedCategory; gap: CategoryGap; store: GapStore; canSave: boolean; busy: boolean; onChange: () => void }) {
  const above = parentPath(current)
  return <span className="pg-current">
    <span className="pg-current-name" title={current.path ?? current.name}><strong>{current.name}</strong>{above && <small>{above}</small>}</span>
    {canSave && <button type="button" className="pg-button" aria-label={`${gap.categoryName} için ${store.name} kategorisini değiştir`} disabled={busy} onClick={onChange}>Değiştir</button>}
  </span>
}

// A mapping that no longer counts is named on top of the list, so the same category can be saved again; it is not chosen.
function savedCategory(gap: CategoryGap, list: CategoryChoices | undefined) {
  return gap.savedCategoryId ? () => (list?.options ?? []).filter(option => option.value === gap.savedCategoryId) : undefined
}
