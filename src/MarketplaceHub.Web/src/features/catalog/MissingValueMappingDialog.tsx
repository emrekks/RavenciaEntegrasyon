import type { ApiAnswer } from '../../shared/api/api-answer'
import { useEffect, useMemo, useState } from 'react'
import { createPortal } from 'react-dom'
import { useQueries, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../shared/api'
import { UiIcon, DialogSurface, TitleHint } from '../../shared/components'
import type { PublicationValueMappingFix } from './publication-attribute-readiness'
import { rankValueCandidates } from './value-mapping-suggestions'
import { ValuePicker, pickerOptions, type PickerOption } from '../marketplace/mappings/ValuePicker'
import { mappingSaveErrorMessage, refreshMappingConflicts, saveAllMappings } from '../marketplace/mappings/mapping-refresh'
import { referenceListMissing } from './reference-unread'
import './missing-value-mapping-dialog.css'
import { queryKeys } from '../../shared/api/query-keys'
import { saveAttributeValueMapping } from './mapping-saves'

type ValueList = ApiAnswer<'getReferenceDataCategoriesByCategoryIdAttributesByAttributeIdValues'>

// "Şimdi eşle": maps the panel values a publish card reports as unmapped without leaving the
// product page. Each value has the shared value picker: the whole marketplace list A–Z as soon as it is opened, the closest
// values on top (never chosen), narrowed as the user types; saving also updates the connection-wide template, so other categories
// inherit it.
export function MissingValueMappingDialog({ connectionId, platformName, categoryScope, fixes, onClose, onSaved }: {
  connectionId: string
  platformName: string
  categoryScope: string
  fixes: PublicationValueMappingFix[]
  onClose: () => void
  onSaved: (message: string) => void
}) {
  const client = useQueryClient()
  const attributeIds = useMemo(() => [...new Set(fixes.map(fix => fix.externalAttributeId))], [fixes])
  const lists = useQueries({
    queries: attributeIds.map(externalAttributeId => ({
      queryKey: queryKeys.referenceAttributeValues(connectionId, `${categoryScope}/${externalAttributeId}`),
      queryFn: ({ signal }) => hubApi<ValueList>(`/reference-data/categories/${encodeURIComponent(categoryScope)}/attributes/${encodeURIComponent(externalAttributeId)}/values?connectionId=${encodeURIComponent(connectionId)}`, { signal }),
      retry: false
    }))
  })
  const [choices, setChoices] = useState<Record<string, string>>({})
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')
  const keyOf = (fix: PublicationValueMappingFix) => `${fix.externalAttributeId}:${fix.localValueId}`
  const listFor = (fix: PublicationValueMappingFix) => lists[attributeIds.indexOf(fix.externalAttributeId)]
  // The picker's options of each field, made once per list.
  const read = lists.map(list => list.dataUpdatedAt).join(',')
  const optionLists = useMemo(() => new Map(lists.map((list, index) => [
    attributeIds[index],
    list.data ? pickerOptions(list.data.items.filter(item => item.isActive).map(item => ({ externalId: item.externalId, name: item.name ?? item.externalId }))) : []
  ] as const)),
    // eslint-disable-next-line react-hooks/exhaustive-deps -- `read` says when a list's data changed
    [attributeIds, read])

  useEffect(() => {
    const close = (event: KeyboardEvent) => { if (event.key === 'Escape' && !saving) onClose() }
    document.addEventListener('keydown', close)
    return () => document.removeEventListener('keydown', close)
  }, [onClose, saving])

  async function save() {
    setSaving(true); setError('')
    const targets = fixes.flatMap(fix => {
      const externalId = choices[keyOf(fix)]
      const list = listFor(fix)?.data
      return externalId && list ? [{ fix, externalId, snapshotId: list.snapshotId, scope: `${categoryScope}/${fix.externalAttributeId}` }] : []
    })
    // Every chosen value is attempted; a refused one is reported by name and the rest are still saved. The version
    // is read right before each save, so a mapping changed meanwhile is updated from its current version.
    const result = await saveAllMappings(targets, target => saveAttributeValueMapping({ connectionId, scope: target.scope, snapshotId: target.snapshotId, localValueId: target.fix.localValueId, externalId: target.externalId }))
    try {
      for (const scope of new Set(targets.map(target => target.scope))) await client.invalidateQueries({ queryKey: queryKeys.attributeValueMappings(connectionId, scope) })
      await client.invalidateQueries({ queryKey: queryKeys.publicationAttributeReadiness() })
      await refreshMappingConflicts(client, connectionId)
    } finally { setSaving(false) }
    if (result.failures.length) {
      setError(`${result.saved} eşleme kaydedildi, ${result.failures.length} eşleme kaydedilemedi: ${result.failures.map(failure => `${failure.item.fix.valueLabel || failure.item.fix.attributeName}: ${mappingSaveErrorMessage(failure.error, 'kaydedilemedi')}`).join('; ')}`)
      return
    }
    onSaved(result.saved ? `${result.saved} değer eşlemesi kaydedildi. Diğer kategoriler de bu eşlemeyi kullanacak.` : 'Kaydedilecek seçim yapılmadı.')
    onClose()
  }

  const chosenCount = fixes.filter(fix => choices[keyOf(fix)]).length
  return createPortal(<div className="missing-value-mapping-backdrop" role="presentation" onMouseDown={event => { if (event.target === event.currentTarget && !saving) onClose() }}>
    <DialogSurface as="section" onClose={() => { if (!saving) onClose() }} className="missing-value-mapping" aria-labelledby="missing-value-mapping-title">
      <header>
        <div>
          <strong id="missing-value-mapping-title">Eksik Değer Eşlemeleri<TitleHint label="Eksik Değer Eşlemeleri">{platformName} değerini seçin; seçiminiz bu özelliği kullanan diğer kategorilere de uygulanır.</TitleHint></strong>
        </div>
        <button type="button" aria-label="Kapat" onClick={onClose} disabled={saving}><UiIcon name="close" /></button>
      </header>
      <div className="missing-value-mapping-body">
        {fixes.map(fix => {
          const key = keyOf(fix)
          const list = listFor(fix)
          const options = optionLists.get(fix.externalAttributeId) ?? []
          const chosen = choices[key]
          const chosenName = options.find(option => option.value === chosen)?.label
          return <div className={`missing-value-mapping-item${chosenName ? ' is-chosen' : ''}`} key={key}>
            <div className="missing-value-mapping-target">
              <span>{fix.attributeName}</span>
              <strong>{fix.valueLabel || 'Seçili değer'}</strong>
              <span className="missing-value-mapping-arrow"
                aria-hidden="true">
                <svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round"><path d="M3 8h10M9 4l4 4-4 4" /></svg>
              </span>
              {chosenName ? <em>{chosenName}</em> : <span className="missing-value-mapping-pending">{platformName} değeri seçilmedi</span>}
            </div>
            {list?.isLoading ? <p className="missing-value-mapping-state">{platformName} değer listesi yükleniyor…</p>
              : list?.isError ? <p className="missing-value-mapping-state is-error">
                {referenceListMissing(list.error) ? `${platformName} değer listesi henüz alınmamış. Eşleştirmeler sayfasından bu özelliğin değerlerini eşitleyin.`
                : `${platformName} değer listesi okunamadı; birkaç dakika sonra pencereyi yeniden açın.`}</p>
                : <ValuePicker value={chosen ?? ''} options={options} label={`${fix.valueLabel || fix.attributeName} için ${platformName} değeri`} placeholder={`${platformName} Değeri Seçin`} fitOptions
                  suggest={() => likelyValues(fix.valueLabel, options)} onChange={externalId => setChoices(current => ({ ...current, [key]: externalId }))} />}
          </div>
        })}
      </div>
      {error && <p role="alert" className="missing-value-mapping-state is-error">{error}</p>}
      <footer>
        <button type="button" className="secondary" onClick={onClose} disabled={saving}>Vazgeç</button>
        <button data-write type="button" onClick={() => void save()} disabled={saving || chosenCount === 0}>{saving ? 'Kaydediliyor…' : `Eşlemeleri Kaydet (${chosenCount})`}</button>
      </footer>
    </DialogSurface>
  </div>, document.body)
}

// The closest values first, as the picker's "Benzer Değerler"; the user still picks.
function likelyValues(label: string, options: readonly PickerOption[]) {
  const byId = new Map(options.map(option => [option.value, option]))
  return rankValueCandidates(label, options.map(option => ({ externalId: option.value, name: option.label }))).flatMap(item => byId.get(item.externalId) ?? [])
}
