import { memo, useCallback, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { hubApi } from '../../../../shared/api'
import type { ApiAnswer } from '../../../../shared/api/api-answer'
import { queryKeys } from '../../../../shared/api/query-keys'
import { UiIcon } from '../../../../shared/components'
import { ValuePicker, pickerOptions, type PickerOption } from '../../../marketplace/mappings/ValuePicker'
import { CategoryPath, GapNote, ModelThumbs, StepSave, type GapStore, type ModelPictures } from './GapParts'
import { referenceListMissing } from '../../reference-unread'
import { categorySavedText, codesText } from './gap-texts'
import type { CategoryGap } from './gap-types'
import { stepChoices, type CategoryCellStep, type CategoryStep } from './gap-steps'
import { keptFor, type GapChoice } from './save-choices'
import type { GapWork } from './use-gap-choices'

type CategoryChoices = { snapshotId: string; options: PickerOption[] }

// The categories a product can be listed in (active leaves) by their path; the closed picker shows the category's own name.
const toList = (answer: ApiAnswer<'getReferenceDataCategories'>): CategoryChoices => {
  const leaves = answer.items.filter(item => item.isLeaf && item.isActive)
  return { snapshotId: answer.snapshotId, options: pickerOptions(leaves.map(item => ({ externalId: item.externalId, name: item.path?.trim() || item.name }))).map((option, index) => ({ ...option, short: leaves[index].name })) }
}

// Step 1, "Kategori": a row per panel category of the selection with the models it serves, and where it stands on the store by its whole
// path, with "Değiştir" (owner, 18 Dec: a wrong choice must be correctable here), which puts an empty picker in its place. A category the
// store lacks has the picker at once. Nothing is chosen or offered by name; the store's list (1.3 MB on Trendyol) is read when a picker
// opens first. The step's "Kaydet" saves this store's categories only.
export function CategoryStepBody({ step, store, work, canSave, busy, pictures, onSaved }: {
  step: CategoryStep
  store: GapStore
  work: GapWork
  canSave: boolean
  busy: boolean
  pictures: ModelPictures
  onSaved: (all: boolean) => void
}) {
  const [opened, setOpened] = useState(false)
  const list = useQuery({
    queryKey: queryKeys.referenceCategories(store.id),
    queryFn: ({ signal }) => hubApi<ApiAnswer<'getReferenceDataCategories'>>(`/reference-data/categories?connectionId=${encodeURIComponent(store.id)}`, { signal }),
    enabled: opened,
    staleTime: 60_000,
    retry: false,
    select: toList
  })
  const open = useCallback(() => setOpened(true), [])
  const items = stepChoices(step, work.waiting)
  const saving = Boolean(work.progress) && items.length > 0
  const lacking = step.cells.filter(cell => cell.lacking).length
  // A step with every category in place has nothing to save: its rows' "Değiştir" open the picker, and the save comes with it.
  const deciding = lacking > 0 || items.length > 0 || step.cells.some(cell => work.changing.has(cell.gap.key))
  return <>
    <div className="pg-crows">
      {step.cells.map(cell => <CategoryRowView key={cell.gap.key} cell={cell} store={store} list={list.data} listState={list.isError ? referenceListMissing(list.error) ? 'missing' : 'unread' : 'loading'}
        choice={keptFor(work.choices, cell.gap)} saved={keptFor(work.saved, cell.gap) === true} refusal={keptFor(work.refusals, cell.gap)} changing={work.changing.has(cell.gap.key)}
        canSave={canSave} busy={busy} pictures={pictures} onOpen={open} onChoose={work.choose} onStart={work.startChange} onStop={work.stopChange} />)}
    </div>
    {deciding && <StepSave hint="Seçtiğiniz kategori, o panel kategorisindeki bütün ürünler için geçerli olur." chosen={items.length} busy={busy} saving={saving} canSave={canSave}
      onDiscard={() => work.discard(step.cells.map(cell => cell.gap))}
      onSave={() => void work.saveStep(items, saved => categorySavedText(store.name, saved), onSaved)} />}
  </>
}

type RowProps = {
  cell: CategoryCellStep
  store: GapStore
  list: CategoryChoices | undefined
  listState: 'loading' | 'missing' | 'unread'
  choice: GapChoice | undefined
  saved: boolean
  refusal: string | undefined
  changing: boolean
  canSave: boolean
  busy: boolean
  pictures: ModelPictures
  onOpen: () => void
  onChoose: GapWork['choose']
  onStart: GapWork['startChange']
  onStop: GapWork['stopChange']
}

// "Bluz (MZ066, MZ072)" with their pictures, then the store's category or the picker.
const CategoryRowView = memo(function CategoryRowView(props: RowProps) {
  const { cell, store, refusal, saved, pictures } = props
  const { row, gap } = cell
  return <div className={`pg-crow${cell.lacking ? ' is-lacking' : ''}`} role="group" aria-label={row.name}>
    <div className="pg-who"><ModelThumbs models={gap.models} pictures={pictures} />
      <span className="pg-who-text"><b>{row.name}</b><small>{codesText(gap.models.map(model => model.code))}</small></span></div>
    <div className="pg-cat-choice"><CategoryChoice {...props} /></div>
    {refusal ? <GapNote tone="error">{refusal}</GapNote>
      : gap.stale && !saved ? <GapNote tone="info">Kayıtlı eşleme güncel {store.name} kategori listesine uymuyor; aynı kategoriyi ya da yenisini seçin.</GapNote> : null}
  </div>
})

function CategoryChoice({ cell: { gap }, store, list, listState, choice, saved, changing, canSave, busy, onOpen, onChoose, onStart, onStop }: RowProps) {
  if (saved) return <span className="pg-settled is-mapped"><UiIcon name="check" size={14} />Kaydedildi</span>
  const current = gap.current
  if (current && (!canSave || !(changing || choice))) return <span className="pg-current">
    <CategoryPath category={current} />
    {canSave && <button type="button" className="pg-button" aria-label={`${gap.categoryName} için ${store.name} kategorisini değiştir`} disabled={busy} onClick={() => { onStart(gap); onOpen() }}>Değiştir</button>}
  </span>
  if (!canSave) return <span className="pg-settled">{gap.stale ? 'Eşleme güncel değil' : 'Eşlenmemiş'}</span>
  const picker = <ValuePicker value={choice?.externalId ?? ''} valueLabel={choice?.label} options={list?.options ?? []} label={`${gap.categoryName} için ${store.name} kategorisi`} noun="kategori"
    fitOptions placeholder={current ? 'Yeni Kategori Seçin' : gap.stale ? 'Yeniden Seçin' : `${store.name} Kategorisi Seçin`} disabled={busy} onOpen={onOpen}
    suggest={savedCategory(gap, list)} suggestTitle="Kayıtlı Eşleme"
    notice={list ? undefined : <p className="vp-none">{
      listState === 'missing' ? `${store.name} kategori listesi henüz alınmamış. Eşleştirmeler sayfasından kategori listesini eşitleyin.`
      : listState === 'unread' ? `${store.name} kategori listesi okunamadı; biraz sonra yeniden açın.` : `${store.name} kategori listesi yükleniyor…`}</p>}
    onChange={externalId => onChoose(gap, externalId && list ? { externalId, label: list.options.find(option => option.value === externalId)?.short ?? externalId, snapshotId: list.snapshotId } : null)} />
  if (!current) return picker
  return <span className="pg-changing">
    <small className="pg-was">Şu an: <CategoryPath category={current} /></small>
    <span className="pg-change">{picker}
      <button type="button" className="pg-icon-button rv-icon-button" aria-label={`${gap.categoryName} için ${store.name} kategorisini değiştirmekten vazgeç`} title="Vazgeç" disabled={busy}
        onClick={() => onStop(gap)}><UiIcon name="close" size={14} /></button>
    </span>
  </span>
}

// A mapping that no longer counts is named on top of the list, so the same category can be saved again; it is not chosen.
function savedCategory(gap: CategoryGap, list: CategoryChoices | undefined) {
  return gap.savedCategoryId ? () => (list?.options ?? []).filter(option => option.value === gap.savedCategoryId) : undefined
}
