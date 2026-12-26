import { memo, useCallback, useMemo, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../../shared/api'
import type { ApiAnswer } from '../../../../shared/api/api-answer'
import { queryKeys } from '../../../../shared/api/query-keys'
import { UiIcon } from '../../../../shared/components'
import { locative } from '../../../../shared/job-outcome'
import { ValuePicker, pickerOptions, type PickerOption } from '../../../marketplace/mappings/ValuePicker'
import { planWithStoreUsage } from '../../../marketplace/attribute-value-mapping'
import { readUsedValueIds } from '../../../marketplace/mappings/value-field-queries'
import { rankValueCandidates } from '../../value-mapping-suggestions'
import { referenceListMissing } from '../../reference-unread'
import { CategoryPath, GapNote, StepSave, type GapStore } from './GapParts'
import { categoriesText, count, valuesSavedText, yourValueText } from './gap-texts'
import type { MappedCategory, ValueGap } from './gap-types'
import { stepChoices, type ValueStep } from './gap-steps'
import { keptFor, type GapChoice } from './save-choices'
import type { GapWork } from './use-gap-choices'

type ValueChoices = { snapshotId: string; options: PickerOption[] }
type ValueListAnswer = ApiAnswer<'getReferenceDataCategoriesByCategoryIdAttributesByAttributeIdValues'>
const toList = (answer: ValueListAnswer): ValueChoices => ({ snapshotId: answer.snapshotId, options: pickerOptions(answer.items.filter(item => item.isActive)) })

// Where a group's values are asked: the store's categories they belong to, by their paths where the check named them.
export type CategoryPaths = (group: readonly ValueGap[]) => MappedCategory[]

// A value step ("Beden Değerleri"): the panel's values the store's categories have no value for, "Sizin Bedeniniz | N11’deki Karşılığı".
// Values whose categories take different lists are asked apart, each group under its categories' paths. "Aynı Adlıları Seç" (the
// Eşleştirmeler page's button of the same name) only fills the pickers of the rows still open with the store's value of the same name;
// nothing is saved before the step's Kaydet.
export function ValueStepBody({ step, store, work, canSave, busy, paths, onSaved }: {
  step: ValueStep
  store: GapStore
  work: GapWork
  canSave: boolean
  busy: boolean
  paths: CategoryPaths
  onSaved: (all: boolean) => void
}) {
  const items = stepChoices(step, work.waiting)
  const saving = Boolean(work.progress) && items.length > 0
  const several = step.groups.length > 1
  return <>
    {step.groups.map(group => <ValueGroup key={group[0].key} values={group} step={step} store={store} work={work} canSave={canSave} busy={busy} paths={several ? paths(group) : null} />)}
    <StepSave hint="Aynı Adlıları Seç yalnız kutuları doldurur; Kaydet’e basana kadar hiçbir şey kaydedilmez." chosen={items.length} busy={busy} saving={saving} canSave={canSave}
      onDiscard={() => work.discard(step.groups.flat())} onSave={() => void work.saveStep(items, saved => valuesSavedText(store.name, step.name, saved), onSaved)} />
  </>
}

// The step's subtitle: the categories its values belong to.
export function valueStepWhere(step: ValueStep, paths: CategoryPaths) {
  if (step.groups.length > 1) return `${count(step.groups.length)} kategori grubunda`
  const found = paths(step.groups[0])
  return found.length === 1 ? <>Kategori: <CategoryPath category={found[0]} /></> : `Kategori: ${categoriesText(step.groups[0][0].categoryNames)}`
}

// One list's values: read when a picker of it opens first (17,254 colours on Hepsiburada).
function ValueGroup({ values, step, store, work, canSave, busy, paths }: {
  values: ValueGap[]
  step: ValueStep
  store: GapStore
  work: GapWork
  canSave: boolean
  busy: boolean
  // The categories of this group when the step has several, else null (the step's subtitle names them).
  paths: MappedCategory[] | null
}) {
  const client = useQueryClient()
  const [opened, setOpened] = useState(false)
  const [matched, setMatched] = useState<{ text: string; tone: 'info' | 'error'; picked?: boolean } | null>(null)
  const [matching, setMatching] = useState(false)
  const { connectionId, scopes, externalAttributeId, offered, categoryNames } = values[0]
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
  // The choices the note speaks of were saved or given up (Vazgeç): it goes with them.
  if (matched?.picked && !matching && !values.some(gap => keptFor(work.choices, gap))) setMatched(null)
  async function matchSameNames() {
    setMatching(true); setMatched(null); setOpened(true)
    let listRead = false
    try {
      const all = toList(await client.fetchQuery(listQuery))
      listRead = true
      const options = offered ? all.options.filter(option => offered.has(option.value)) : all.options
      const plan = await planWithStoreUsage(unchosen.map(gap => ({ id: gap.key, value: gap.valueLabel })), options.map(option => ({ externalId: option.value, name: option.label })),
        undefined, () => readUsedValueIds(client, connectionId, externalAttributeId))
      const byKey = new Map(unchosen.map(gap => [gap.key, gap]))
      for (const item of plan.mappings) {
        const gap = byKey.get(item.localId)
        if (gap) work.choose(gap, { externalId: item.externalId, label: options.find(option => option.value === item.externalId)?.label ?? item.externalId, snapshotId: all.snapshotId })
      }
      setMatched(plan.mappings.length
        ? { text: `${count(plan.mappings.length)} değer aynı adlı ${store.name} değeriyle seçildi; kontrol edip Kaydet’e basın.`, tone: 'info', picked: true }
        : { text: `Aynı adlı ${store.name} değeri bulunamadı; değerleri listeden seçin.`, tone: 'info' })
    } catch (error) {
      setMatched({ tone: 'error', text: listRead ? 'Aynı adlı değerler seçilemedi; yeniden deneyin.'
        : !referenceListMissing(error) ? `${store.name} değer listesi okunamadı; biraz sonra yeniden deneyin.`
        : `${store.name} değer listesi henüz alınmamış. Biraz sonra yeniden deneyin ya da Eşleştirmeler sayfasından bu özelliğin değerlerini eşitleyin.` })
    } finally { setMatching(false) }
  }
  const where = paths && (paths.length === 1 ? <>Kategori: <CategoryPath category={paths[0]} /></> : `Kategori: ${categoriesText(categoryNames)}`)
  return <div className="pg-vgroup" role="group" aria-label={`${store.name} ${categoryNames.join(', ')} ${step.name}`}>
    <div className="pg-vtool">
      <p>{where ?? `${step.name} değerlerinizin ${locative(store.name)}ki karşılığını seçin.`}</p>
      {canSave && <button type="button" className="pg-button" title={`Aynı adlı panel ve ${store.name} değerlerini seçer; kaydetmeden önce satırlarda görürsünüz.`}
        disabled={busy || matching || !unchosen.length} onClick={() => void matchSameNames()}><UiIcon name="sparkle" size={14} />{matching ? 'Seçiliyor…' : 'Aynı Adlıları Seç'}</button>}
    </div>
    {matched && <p className={`pg-note is-${matched.tone}`} role="status">{matched.text}</p>}
    <div className="pg-vtable">
      <div className="pg-vrow is-head" aria-hidden="true"><span>{yourValueText(step.name)}</span><span>{locative(store.name)}ki Karşılığı{step.fieldName !== step.name && ` (${step.fieldName})`}</span></div>
      {values.map(gap => <ValueRow key={gap.key} gap={gap} store={store} list={choices} listState={isError && !list.isFetching ? referenceListMissing(list.error) ? 'missing' : 'unread' : 'loading'} choice={keptFor(work.choices, gap)}
        saved={keptFor(work.saved, gap) === true} refusal={keptFor(work.refusals, gap)} canSave={canSave} busy={busy} onOpen={open} onChoose={work.choose} />)}
    </div>
  </div>
}

type ValueRowProps = {
  gap: ValueGap
  store: GapStore
  list: ValueChoices | undefined
  listState: 'loading' | 'missing' | 'unread'
  choice: GapChoice | undefined
  saved: boolean
  refusal: string | undefined
  canSave: boolean
  busy: boolean
  onOpen: () => void
  onChoose: GapWork['choose']
}

// A big selection has hundreds of rows: a choice draws its own row again, not the others.
const ValueRow = memo(function ValueRow(props: ValueRowProps) {
  const { gap, refusal } = props
  return <div className="pg-vrow">
    <b className="pg-local">{gap.valueLabel || 'Seçili değer'}</b>
    <ValueCell {...props} />
    {refusal && <GapNote tone="error">{refusal}</GapNote>}
  </div>
})

function ValueCell({ gap, store, list, listState, choice, saved, canSave, busy, onOpen, onChoose }: ValueRowProps) {
  if (saved) return <span className="pg-settled is-mapped"><UiIcon name="check" size={14} />Kaydedildi</span>
  if (!canSave) return <span className="pg-settled">{gap.stale ? 'Eşleme güncel değil' : 'Eşlenmemiş'}</span>
  return <ValuePicker value={choice?.externalId ?? ''} valueLabel={choice?.label} options={list?.options ?? []} label={`${gap.valueLabel} için ${store.name} ${gap.fieldName} değeri`} fitOptions
    placeholder={gap.stale ? 'Yeniden Seçin' : 'Seçin'} disabled={busy} onOpen={onOpen}
    suggest={() => likelyValues(gap.valueLabel, list)}
    notice={list ? undefined : <p className="vp-none">{listState === 'loading' ? `${store.name} değer listesi yükleniyor…`
      : listState === 'unread' ? `${store.name} değer listesi okunamadı; biraz sonra yeniden açın.`
      : `${store.name} değer listesi henüz alınmamış. Biraz sonra yeniden açın ya da Eşleştirmeler sayfasından bu özelliğin değerlerini eşitleyin.`}</p>}
    onChange={externalId => onChoose(gap, externalId && list ? { externalId, label: list.options.find(option => option.value === externalId)?.label ?? externalId, snapshotId: list.snapshotId } : null)} />
}

// The closest values first, as "Eksik Değer Eşlemeleri" offers them; the user still picks.
function likelyValues(label: string, list: ValueChoices | undefined) {
  if (!list) return []
  const byId = new Map(list.options.map(option => [option.value, option]))
  return rankValueCandidates(label, list.options.map(option => ({ externalId: option.value, name: option.label }))).flatMap(item => byId.get(item.externalId) ?? [])
}
