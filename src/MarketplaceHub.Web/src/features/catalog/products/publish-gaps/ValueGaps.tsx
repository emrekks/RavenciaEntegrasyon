import { memo, useCallback, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { hubApi } from '../../../../shared/api'
import type { ApiAnswer } from '../../../../shared/api/api-answer'
import { queryKeys } from '../../../../shared/api/query-keys'
import { UiIcon } from '../../../../shared/components'
import { ValuePicker, pickerOptions, type PickerOption } from '../../../marketplace/mappings/ValuePicker'
import { rankValueCandidates } from '../../value-mapping-suggestions'
import { GapNote, GapSection, type GapStore } from './GapParts'
import type { FieldMappingGap, PublishGaps, ValueGap } from './gap-types'
import type { GapWork } from './use-gap-choices'

type ValueChoices = { snapshotId: string; options: PickerOption[] }
type ValueListAnswer = ApiAnswer<'getReferenceDataCategoriesByCategoryIdAttributesByAttributeIdValues'>
const toList = (answer: ValueListAnswer): ValueChoices => ({ snapshotId: answer.snapshotId, options: pickerOptions(answer.items.filter(item => item.isActive)) })

const groupKey = (gap: ValueGap) => `${gap.connectionId}:${gap.categoryScope}:${gap.externalAttributeId}`

// "Değer Eşlemeleri": the panel values of the selected products a store's category has no value for, field by field, then the
// fields nothing is mapped to, then the categories whose fields are still on their way.
export function ValueGaps({ gaps, stores, work, canSave, busy, onMapField }: {
  gaps: Pick<PublishGaps, 'values' | 'fields' | 'waiting'>
  stores: readonly GapStore[]
  work: GapWork
  canSave: boolean
  busy: boolean
  onMapField: (gap: FieldMappingGap) => void
}) {
  const storeOf = (id: string) => stores.find(store => store.id === id)
  const groups = new Map<string, ValueGap[]>()
  for (const gap of gaps.values) groups.set(groupKey(gap), [...(groups.get(groupKey(gap)) ?? []), gap])
  return <GapSection title="Değer Eşlemeleri" total={gaps.values.length + gaps.fields.length} hint="Yalnız seçili ürünlerde kullanılan değerler">
    {[...groups].map(([key, values]) => <ValueGroup key={key} values={values} store={storeOf(values[0].connectionId)} work={work} canSave={canSave} busy={busy} />)}
    {gaps.fields.map(gap => {
      const store = storeOf(gap.connectionId)
      return <div key={gap.key} className="pg-row pg-value is-field" role="group" aria-label={gap.fieldName}>
        <FieldName name={gap.fieldName} store={store} category={gap.categoryName} />
        <span className="pg-problem">{gap.stale ? 'Alan eşlemesi güncel değil' : 'Alan eşlenmemiş'}</span>
        {canSave && <button type="button" className="pg-button" disabled={busy} onClick={() => onMapField(gap)}>Alanı Eşle</button>}
      </div>
    })}
    {gaps.waiting.map(item => <p key={item.key} className="pg-waiting" role="status">
      <UiIcon name="loader" size={14} />{storeOf(item.connectionId)?.name} {item.categoryName} kategorisinin özellikleri alınıyor… Renk, beden gibi eksikler varsa buraya eklenecek.
    </p>)}
  </GapSection>
}

function FieldName({ name, store, category }: { name: string; store: GapStore | undefined; category: string }) {
  return <div className="pg-name"><strong>{name}</strong><small>{store?.name} · {category}</small></div>
}

// One field of one category: its value list is read when a picker of it is opened first (17,254 colours on Hepsiburada).
function ValueGroup({ values, store, work, canSave, busy }: { values: ValueGap[]; store: GapStore | undefined; work: GapWork; canSave: boolean; busy: boolean }) {
  const [opened, setOpened] = useState(false)
  const { connectionId, categoryScope, externalAttributeId, fieldName, categoryName } = values[0]
  const list = useQuery({
    queryKey: queryKeys.referenceAttributeValues(connectionId, `${categoryScope}/${externalAttributeId}`),
    queryFn: ({ signal }) => hubApi<ValueListAnswer>(
      `/reference-data/categories/${encodeURIComponent(categoryScope)}/attributes/${encodeURIComponent(externalAttributeId)}/values?connectionId=${encodeURIComponent(connectionId)}`, { signal }
    ),
    enabled: opened,
    staleTime: 60_000,
    retry: false,
    select: toList
  })
  // A list that was not there yet is asked for again when a picker is opened again.
  const { isError, refetch } = list
  const open = useCallback(() => { setOpened(true); if (isError) void refetch() }, [isError, refetch])
  return <div className="pg-group" role="group" aria-label={`${store?.name} ${categoryName} ${fieldName}`}>
    {values.map((gap, index) => <ValueRow key={gap.key} gap={gap} first={index === 0} store={store} list={list.data} listState={isError && !list.isFetching ? 'missing' : 'loading'}
      choice={work.choices.get(gap.key)} saved={work.saved.has(gap.key)} refusal={work.refusals.get(gap.key)} canSave={canSave} busy={busy} onOpen={open} onChoose={work.choose} />)}
  </div>
}

type ValueRowProps = {
  gap: ValueGap
  first: boolean
  store: GapStore | undefined
  list: ValueChoices | undefined
  listState: 'loading' | 'missing'
  choice: ReturnType<GapWork['choices']['get']>
  saved: boolean
  refusal: string | undefined
  canSave: boolean
  busy: boolean
  onOpen: () => void
  onChoose: GapWork['choose']
}

// A big selection has hundreds of rows: a choice draws its own row again, not the others.
const ValueRow = memo(function ValueRow(props: ValueRowProps) {
  const { gap, first, store, refusal } = props
  return <div className={`pg-row pg-value${first ? '' : ' is-next'}`}>
    {first && <FieldName name={gap.fieldName} store={store} category={gap.categoryName} />}
    <span className="pg-local">{gap.valueLabel || 'Seçili değer'}</span>
    <ValueCell {...props} />
    {refusal && <GapNote tone="error">{refusal}</GapNote>}
  </div>
})

function ValueCell({ gap, store, list, listState, choice, saved, canSave, busy, onOpen, onChoose }: ValueRowProps) {
  if (saved) return <span className="pg-settled is-mapped"><UiIcon name="check" size={14} />Kaydedildi</span>
  if (!canSave) return <span className="pg-settled">{gap.stale ? 'Eşleme güncel değil' : 'Eşlenmemiş'}</span>
  return <ValuePicker value={choice?.externalId ?? ''} valueLabel={choice?.label} options={list?.options ?? []} label={`${gap.valueLabel} için ${store?.name} ${gap.fieldName} değeri`} fitOptions
    placeholder={gap.stale ? 'Yeniden Seçin' : `${store?.name} Değeri Seçin`} disabled={busy} onOpen={onOpen}
    suggest={() => likelyValues(gap.valueLabel, list)}
    notice={list ? undefined : <p className="vp-none">{listState === 'loading' ? `${store?.name} değer listesi yükleniyor…`
      : `${store?.name} değer listesi henüz alınmamış. Biraz sonra yeniden açın ya da Eşleştirmeler sayfasından bu özelliğin değerlerini eşitleyin.`}</p>}
    onChange={externalId => onChoose(gap.key, externalId && list ? { externalId, label: list.options.find(option => option.value === externalId)?.label ?? externalId, snapshotId: list.snapshotId } : null)} />
}

// The closest values first, as "Eksik Değer Eşlemeleri" offers them; the user still picks.
function likelyValues(label: string, list: ValueChoices | undefined) {
  if (!list) return []
  const byId = new Map(list.options.map(option => [option.value, option]))
  return rankValueCandidates(label, list.options.map(option => ({ externalId: option.value, name: option.label }))).flatMap(item => byId.get(item.externalId) ?? [])
}

