import { memo, useCallback, useMemo, useState, type ReactNode } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../../shared/api'
import type { ApiAnswer } from '../../../../shared/api/api-answer'
import { queryKeys } from '../../../../shared/api/query-keys'
import { UiIcon } from '../../../../shared/components'
import { ValuePicker, pickerOptions, type PickerOption } from '../../../marketplace/mappings/ValuePicker'
import { rankValueCandidates } from '../../value-mapping-suggestions'
import { planDirectReferenceValues } from '../../../marketplace/attribute-value-mapping'
import { valueGroupKey } from './collect-gaps'
import { GapNote, GapSection, type GapStore } from './GapParts'
import { categoriesText, count } from './gap-texts'
import type { FieldMappingGap, PublishGaps, ValueGap } from './gap-types'
import { keptFor, waitsForCategory, type GapChoice } from './save-choices'
import type { GapWork } from './use-gap-choices'

type ValueChoices = { snapshotId: string; options: PickerOption[] }
type ValueListAnswer = ApiAnswer<'getReferenceDataCategoriesByCategoryIdAttributesByAttributeIdValues'>
const toList = (answer: ValueListAnswer): ValueChoices => ({ snapshotId: answer.snapshotId, options: pickerOptions(answer.items.filter(item => item.isActive)) })

const heldNote = { text: 'Önce yeni kategoriyi kaydedin; değerler yeni kategoriye göre listelenecek.', tone: 'info' as const }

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
  for (const gap of gaps.values) groups.set(valueGroupKey(gap), [...(groups.get(valueGroupKey(gap)) ?? []), gap])
  return <GapSection title="Değer Eşlemeleri" total={gaps.values.length + gaps.fields.length} hint="Yalnız seçili ürünlerde kullanılan değerler">
    {[...groups].map(([key, values]) => <ValueGroup key={key} values={values} store={storeOf(values[0].connectionId)} work={work} canSave={canSave} busy={busy} />)}
    {gaps.fields.map(gap => {
      const store = storeOf(gap.connectionId)
      return <div key={gap.key} className="pg-row pg-value is-field" role="group" aria-label={gap.fieldName}>
        <FieldName name={gap.fieldName} store={store} categories={[gap.categoryName]} />
        <span className="pg-problem">{gap.stale ? 'Alan eşlemesi güncel değil' : gap.absent ? 'Eşlendiği özellik bu kategoride yok' : 'Alan eşlenmemiş'}</span>
        {canSave && <button type="button" className="pg-button" disabled={busy} onClick={() => onMapField(gap)}>Alanı Eşle</button>}
      </div>
    })}
    {gaps.waiting.map(item => <p key={item.key} className="pg-waiting" role="status">
      <UiIcon name="loader" size={14} />{storeOf(item.connectionId)?.name} {item.categoryName} kategorisinin özellikleri alınıyor… Renk, beden gibi eksikler varsa buraya eklenecek.
    </p>)}
  </GapSection>
}

// The gap's name as the publish cards say it, then the store with its own name for the field when that is another, and the categories.
function FieldName({ name, field = name, store, categories }: { name: string; field?: string; store: GapStore | undefined; categories: readonly string[] }) {
  const text = categoriesText(categories)
  const all = categories.join(', ')
  return <div className="pg-name"><strong>{name}</strong><small className="pg-where" title={all === text ? undefined : all}><span>{store?.name}{field !== name && ` (${field})`}</span><span>{text}</span></small></div>
}

// One field in the categories that share its values: the list is read when a picker of it is opened first (17,254 colours on Hepsiburada).
// "Birebir Eşle", as on the Eşleştirmeler page's field (FieldDetail): the rows still open whose panel value has a store value of the
// same name get it chosen in their pickers, where the user sees and can change each before Kaydet; nothing is saved by the press.
function ValueGroup({ values, store, work, canSave, busy }: { values: ValueGap[]; store: GapStore | undefined; work: GapWork; canSave: boolean; busy: boolean }) {
  const client = useQueryClient()
  const [opened, setOpened] = useState(false)
  const [matched, setMatched] = useState<{ text: string; tone: 'info' | 'error' } | null>(null)
  const [matching, setMatching] = useState(false)
  const { connectionId, scopes, externalAttributeId, name, categoryNames, offered } = values[0]
  const categoryScope = scopes[0]
  const listQuery = {
    queryKey: queryKeys.referenceAttributeValues(connectionId, `${categoryScope}/${externalAttributeId}`),
    queryFn: ({ signal }: { signal: AbortSignal }) => hubApi<ValueListAnswer>(
      `/reference-data/categories/${encodeURIComponent(categoryScope)}/attributes/${encodeURIComponent(externalAttributeId)}/values?connectionId=${encodeURIComponent(connectionId)}`, { signal }
    ),
    staleTime: 60_000,
    retry: false
  }
  const list = useQuery({ ...listQuery, enabled: opened, select: toList })
  // A list that was not there yet is asked for again when a picker is opened again.
  const { isError, refetch } = list
  const choices = useMemo(() => list.data && offered ? { ...list.data, options: list.data.options.filter(option => offered.has(option.value)) } : list.data, [list.data, offered])
  const open = useCallback(() => { setOpened(true); if (isError) void refetch() }, [isError, refetch])
  const unchosen = values.filter(gap => !keptFor(work.choices, gap) && keptFor(work.saved, gap) !== true)
  // The store's category of these values is being changed: they wait for the new one (its own values are listed once it is saved).
  const held = values.some(gap => waitsForCategory(gap, work.changing))
  async function matchSameNames() {
    setMatching(true); setMatched(null); setOpened(true)
    try {
      const all = toList(await client.fetchQuery(listQuery))
      const options = offered ? all.options.filter(option => offered.has(option.value)) : all.options
      const plan = planDirectReferenceValues(unchosen.map(gap => ({ id: gap.key, value: gap.valueLabel })), options.map(option => ({ externalId: option.value, name: option.label })))
      const byKey = new Map(unchosen.map(gap => [gap.key, gap]))
      for (const item of plan.mappings) {
        const gap = byKey.get(item.localId)
        if (gap) work.choose(gap, { externalId: item.externalId, label: options.find(option => option.value === item.externalId)?.label ?? item.externalId, snapshotId: all.snapshotId })
      }
      setMatched(plan.mappings.length
        ? { text: `${count(plan.mappings.length)} değer aynı adlı ${store?.name} değeriyle seçildi; kontrol edip Kaydet ve Yeniden Kontrol Et'e basın.`, tone: 'info' }
        : { text: `Aynı adlı ${store?.name} değeri bulunamadı; değerleri listeden seçin.`, tone: 'info' })
    } catch {
      setMatched({ text: `${store?.name} değer listesi henüz alınmamış. Biraz sonra yeniden deneyin ya da Eşleştirmeler sayfasından bu özelliğin değerlerini eşitleyin.`, tone: 'error' })
    } finally { setMatching(false) }
  }
  const quick = canSave && <button type="button" className="pg-button pg-quick" title={`Aynı adlı panel ve ${store?.name} değerlerini seçer; kaydetmeden önce satırlarda görürsünüz.`}
    disabled={busy || held || matching || !unchosen.length} onClick={() => void matchSameNames()}><UiIcon name="equal" size={14} />{matching ? 'Eşleştiriliyor…' : 'Birebir Eşle'}</button>
  return <div className="pg-group" role="group" aria-label={`${store?.name} ${categoryNames.join(', ')} ${name}`}>
    {values.map((gap, index) => <ValueRow key={gap.key} gap={gap} first={index === 0} store={store} list={choices} listState={isError && !list.isFetching ? 'missing' : 'loading'}
      choice={keptFor(work.choices, gap)} saved={keptFor(work.saved, gap) === true} refusal={keptFor(work.refusals, gap)} canSave={canSave} busy={busy || held} onOpen={open} onChoose={work.choose}
      quick={index === 0 ? quick : undefined} note={index > 0 ? undefined : held ? heldNote : matched ?? undefined} />)}
  </div>
}

type ValueRowProps = {
  gap: ValueGap
  first: boolean
  store: GapStore | undefined
  list: ValueChoices | undefined
  listState: 'loading' | 'missing'
  choice: GapChoice | undefined
  saved: boolean
  refusal: string | undefined
  canSave: boolean
  busy: boolean
  onOpen: () => void
  onChoose: GapWork['choose']
  // The group's "Birebir Eşle" and what it did, on its first row.
  quick?: ReactNode
  note?: { text: string; tone: 'info' | 'error' }
}

// A big selection has hundreds of rows: a choice draws its own row again, not the others.
const ValueRow = memo(function ValueRow(props: ValueRowProps) {
  const { gap, first, store, refusal, quick, note } = props
  return <div className={`pg-row pg-value${first ? '' : ' is-next'}`}>
    {first && <FieldName name={gap.name} field={gap.fieldName} store={store} categories={gap.categoryNames} />}
    <span className="pg-local">{gap.valueLabel || 'Seçili değer'}</span>
    <ValueCell {...props} />
    {quick}
    {note && <p className={`pg-note is-${note.tone}`} role="status">{note.text}</p>}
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
    onChange={externalId => onChoose(gap, externalId && list ? { externalId, label: list.options.find(option => option.value === externalId)?.label ?? externalId, snapshotId: list.snapshotId } : null)} />
}

// The closest values first, as "Eksik Değer Eşlemeleri" offers them; the user still picks.
function likelyValues(label: string, list: ValueChoices | undefined) {
  if (!list) return []
  const byId = new Map(list.options.map(option => [option.value, option]))
  return rankValueCandidates(label, list.options.map(option => ({ externalId: option.value, name: option.label }))).flatMap(item => byId.get(item.externalId) ?? [])
}

