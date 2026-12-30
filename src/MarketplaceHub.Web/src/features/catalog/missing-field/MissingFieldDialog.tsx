import { useEffect, useRef, useState, type FormEvent } from 'react'
import { useQuery } from '@tanstack/react-query'
import { hubApi, loadAllPages } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { RrModal } from '../../../shared/ui/rr-components'
import { categoryRequirementsStaleTimeMs } from '../category-requirements-query'
import { touchScreen } from '../product-editor/editor-helpers'
import { readCategoryRequirements, type CategoryRequirement } from '../product-editor/publication-readiness'
import { attributeIdOfField } from '../product-editor/publication-product-gaps'
import type { Brand } from '../shared'
import { AttributeInput, ProductFieldInput } from './MissingFieldInput'
import { missingFieldIssue, saveMissingField, type MissingFieldModel, type MissingFieldOutcome } from './missing-field-save'
import { isFillableRequirement, isMissingProductField } from './missing-fields'
import './missing-field.css'

type Mode = 'all' | 'each'
const count = (value: number) => value.toLocaleString('tr-TR')

// The window a missing product field's gap opens: the field's name, the model, who needs it, and the editor's own input with
// nothing chosen. Inside the product editor (`onApply`) the value goes to the open form and nothing is written; elsewhere
// Kaydet writes it to every colour card of the model. With several models one value goes to all of them or each takes its
// own (an empty one is left as it is). `categoryId` names a category whose requirements hold the attribute: the attribute and
// its values are the same in every category that has it.
export function MissingFieldDialog({ field, label, models, need, requirement: given, categoryId, onApply, onSaved, onClose }: {
  field: string
  label: string
  models: readonly MissingFieldModel[]
  need?: string
  requirement?: CategoryRequirement
  categoryId?: string
  onApply?: (value: string) => void
  onSaved?: (outcome: MissingFieldOutcome) => void
  onClose: () => void
}) {
  const attributeId = attributeIdOfField(field)
  const brands = useQuery({ queryKey: queryKeys.brands('new-product'), queryFn: ({ signal }) => loadAllPages<Brand>('/catalog/brands', { signal }), enabled: field === 'brandId' })
  const requirements = useQuery({
    queryKey: queryKeys.categoryRequirements(categoryId),
    queryFn: async ({ signal }) => readCategoryRequirements(await hubApi<ApiAnswer<'getCatalogCategoriesByIdAttributeRequirements'>>(`/catalog/categories/${categoryId}/attribute-requirements`, { signal })),
    enabled: Boolean(attributeId && !given && categoryId),
    staleTime: categoryRequirementsStaleTimeMs,
    retry: false
  })
  const requirement = given ?? requirements.data?.find(item => item.attributeId === attributeId)
  // The models still without the value: a save that left some keeps them here with their reasons.
  const [open, setOpen] = useState(models)
  const [mode, setMode] = useState<Mode>('all')
  const [shared, setShared] = useState('')
  const [own, setOwn] = useState<Record<string, string>>({})
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')
  const [reasons, setReasons] = useState<Record<string, string>>({})
  const each = mode === 'each' && open.length > 1
  const entries = open.map(model => ({ model, value: each ? own[model.key] ?? '' : shared })).filter(entry => entry.value.trim())
  const failedToLoad = field === 'brandId' ? brands.isError : Boolean(attributeId) && !given && (requirements.isError || requirements.isSuccess && !isFillableRequirement(requirement))
  // The window opens on its input (a touch screen's keyboard waits for a tap).
  const body = useRef<HTMLFormElement>(null)
  useEffect(() => {
    const first = body.current?.querySelector<HTMLElement>('.pm-trigger, input')
    if (first && !(touchScreen && first.matches('input'))) first.focus({ preventScroll: true })
  }, [])

  const input = (name: string, value: string, change: (value: string) => void) => {
    const edit = (next: string) => { setError(''); change(next) }
    if (isMissingProductField(field)) return <ProductFieldInput field={field} label={name} value={value} disabled={saving} brands={brands.data?.items ?? null} onChange={edit} />
    if (!requirement) return <span className="rr-muted">Değerler yükleniyor…</span>
    return <AttributeInput requirement={requirement} label={name} value={value} disabled={saving} onChange={edit} />
  }

  async function save(event: FormEvent) {
    event.preventDefault()
    // The window is drawn over the product form it sits in: its submit is not the form's.
    event.stopPropagation()
    if (saving || !entries.length) return
    const refused = entries.map(entry => ({ entry, issue: missingFieldIssue(field, entry.value, requirement) })).find(item => item.issue)
    if (refused) { setError(each ? `${refused.entry.model.code}: ${refused.issue}` : refused.issue!); return }
    if (onApply) { onApply(shared); onClose(); return }
    setSaving(true); setError(''); setReasons({})
    const outcome = await saveMissingField(field, entries, requirement)
    setSaving(false)
    // A save that only met refusals is told too: the screen behind shows their reasons.
    if (outcome.saved.length || outcome.failures.length) onSaved?.(outcome)
    const saved = new Set(outcome.saved.map(model => model.key))
    if (!outcome.error && !outcome.failures.length) { onClose(); return }
    const left = open.filter(model => !saved.has(model.key))
    setOpen(left)
    // The last model left keeps the value typed for it: one model has the one input.
    if (each && left.length === 1) setShared(own[left[0].key] ?? '')
    setReasons(Object.fromEntries(outcome.failures.map(failure => [failure.model.key, failure.message])))
    if (outcome.error) setError(outcome.error instanceof Error ? outcome.error.message : 'Kaydedilemedi.')
  }

  const single = open.length === 1 ? open[0] : null
  const about = single ? [single.code, single.title].filter(Boolean).join(', ') : `${count(open.length)} Model`
  const note = onApply ? 'Forma yazılır; kalıcı olması için ürünü kaydedin.' : 'Modelin tüm renklerine yazılır; pazaryerine bir şey gönderilmez.'
  return <RrModal label={label} title={label} desc={about} size="md" modalClass="mf-dialog" locked={saving} onClose={onClose}
    foot={<>
      <span className="rr-note">{note}</span>
      <button type="button" className="rr-btn" onClick={onClose} disabled={saving}>Vazgeç</button>
      <button data-write type="submit" form="missing-field-form" className="rr-btn rr-primary" disabled={saving || failedToLoad || !entries.length}>
        {saving ? 'Kaydediliyor…' : open.length > 1 ? `Kaydet (${count(entries.length)})` : 'Kaydet'}
      </button>
    </>}>
    <form ref={body} id="missing-field-form" className="mf-form" onSubmit={event => void save(event)} noValidate>
      {failedToLoad ? <div className="rr-fld"><em className="rr-err" role="alert">{label} değerleri alınamadı. Pencereyi kapatıp yeniden açın.</em></div> : <>
        {open.length > 1 && <div className="rr-seg" role="radiogroup" aria-label="Değerin yazılacağı yer">
          <button type="button" role="radio" className={each ? undefined : 'rr-on'} aria-checked={!each} disabled={saving} onClick={() => setMode('all')}>Hepsine Aynı Değer</button>
          <button type="button" role="radio" className={each ? 'rr-on' : undefined} aria-checked={each} disabled={saving} onClick={() => setMode('each')}>Modele Göre</button>
        </div>}
        {each
          ? <div className="rr-fld">{need && <small>{need}</small>}<ul className="mf-models">{open.map(model => <li key={model.key}>
            <span title={model.title}>{model.code}</span>
            {input(`${model.code} ${label}`, own[model.key] ?? '', value => setOwn(current => ({ ...current, [model.key]: value })))}
            {reasons[model.key] && <em className="rr-err" role="alert">{reasons[model.key]}</em>}
          </li>)}</ul>{error && <em className="rr-err" role="alert">{error}</em>}</div>
          : <div className="rr-fld">
            {need && <small>{need}</small>}
            {input(label, shared, setShared)}
            {open.map(model => reasons[model.key] && <em key={model.key} className="rr-err" role="alert">{single ? '' : `${model.code}: `}{reasons[model.key]}</em>)}
            {error && <em className="rr-err" role="alert">{error}</em>}
          </div>}
      </>}
    </form>
  </RrModal>
}
