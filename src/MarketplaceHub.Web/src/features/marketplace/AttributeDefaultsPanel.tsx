import { type NoticeSetter } from './shared'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../shared/api'
import { TitleHint, UiIcon, SearchInput, useConfirmDialog } from '../../shared/components'
import { PanelSelect } from '../../shared/PanelSelect'
import { filterValueCandidates } from '../catalog/value-mapping-suggestions'
import { productFieldLabel } from './product-field-sources'
import { dative } from '../../shared/job-outcome'
import './attribute-defaults-panel.css'
import { queryKeys } from '../../shared/api/query-keys'
import { notPersonalField } from '../../shared/not-personal-field'
import { messageOf } from '../../shared/message-of'

type RemoteAttribute = { externalId: string; name: string; isActive: boolean; isRequired?: boolean | null; allowsCustomValue?: boolean | null }
export type AttributeDefault = { externalAttributeId: string; attributeName: string; externalValueId: string | null; valueName: string | null; customValue: string | null; sourceField?: string | null; version: number }
type ValueList = ApiAnswer<'getReferenceDataCategoriesByCategoryIdAttributesByAttributeIdValues'>

export function defaultValueLabel(item: AttributeDefault) {
  if (item.sourceField) return `Ürünün ${productFieldLabel(item.sourceField)} bilgisi`
  return item.customValue ?? item.valueName ?? item.externalValueId ?? ''
}

// Connection-wide fixed values (e.g. Menşei = TR, Yaş Grubu = Yetişkin) sent whenever a product
// has no value for that attribute. Shown in the category attribute workspace so the value can be
// picked from this category's marketplace list.
export function AttributeDefaultsPanel({ connectionId, categoryScope, platformLabel, remoteAttributes, onNotice, expanded = false }: {
  expanded?: boolean
  connectionId: string
  categoryScope: string
  platformLabel: string
  remoteAttributes: RemoteAttribute[]
  onNotice: NoticeSetter
}) {
  const client = useQueryClient()
  const defaultsKey = queryKeys.attributeDefaults(connectionId)
  const defaults = useQuery({ queryKey: defaultsKey, queryFn: ({ signal }) => hubApi<ApiAnswer<'getConnectionsByConnectionIdAttributeDefaults'>>(`/connections/${connectionId}/attribute-defaults`, { signal }), retry: false })
  const [attributeId, setAttributeId] = useState('')
  const [search, setSearch] = useState('')
  const [valueId, setValueId] = useState('')
  const [customValue, setCustomValue] = useState('')
  const [busy, setBusy] = useState(false)
  const [confirm, confirmDialog] = useConfirmDialog()
  const existing = defaults.data ?? []
  const defaultedIds = new Set(existing.map(item => item.externalAttributeId))
  const candidates = remoteAttributes
    .filter(item => item.isActive && !defaultedIds.has(item.externalId))
    .sort((left, right) => Number(right.isRequired === true) - Number(left.isRequired === true) || left.name.localeCompare(right.name, 'tr-TR'))
  const selected = candidates.find(item => item.externalId === attributeId)
  const freeText = selected?.allowsCustomValue === true
  const values = useQuery({
    queryKey: queryKeys.referenceAttributeValues(connectionId, `${categoryScope}/${attributeId}`),
    queryFn: ({ signal }) => hubApi<ValueList>(`/reference-data/categories/${encodeURIComponent(categoryScope)}/attributes/${encodeURIComponent(attributeId)}/values?connectionId=${encodeURIComponent(connectionId)}`, { signal }),
    enabled: Boolean(selected) && !freeText,
    retry: false
  })
  const activeValues = (values.data?.items ?? []).filter(item => item.isActive)
  const foundValues = search.trim() ? filterValueCandidates(search, activeValues) : activeValues.slice(0, 24)
  const chosenValue = activeValues.find(item => item.externalId === valueId)
  // The chosen value is what Kaydet sends: it stays in sight, first, when the search or the first 24 leave it out.
  const shownValues = chosenValue && !foundValues.includes(chosenValue) ? [chosenValue, ...foundValues] : foundValues

  function reset() { setAttributeId(''); setSearch(''); setValueId(''); setCustomValue('') }

  async function save() {
    if (!selected) return
    setBusy(true)
    try {
      await hubApi(`/connections/${connectionId}/attribute-defaults/${encodeURIComponent(selected.externalId)}`, {
        method: 'PUT',
        body: JSON.stringify(freeText
          ? { attributeName: selected.name, customValue: customValue.trim() }
          : { attributeName: selected.name, externalValueId: valueId, valueName: chosenValue?.name ?? null })
      })
      await client.invalidateQueries({ queryKey: defaultsKey })
      await client.invalidateQueries({ queryKey: queryKeys.publicationAttributeReadiness() })
      await client.invalidateQueries({ queryKey: queryKeys.categoryMappings(connectionId) })
      onNotice(`“${selected.name}” için varsayılan kaydedildi. Değeri boş kalan ürünlerde ${dative(platformLabel)} bu değer gönderilecek.`, 'success')
      reset()
    } catch (reason) {
      onNotice(messageOf(reason, 'Varsayılan kaydedilemedi.'), 'error')
    } finally { setBusy(false) }
  }

  async function remove(item: AttributeDefault) {
    if (!(await confirm({
      title: 'Varsayılan Kaldırılsın mı?',
      message: `“${item.attributeName}” için kayıtlı “${defaultValueLabel(item)}” değeri kaldırılacak. Bu alanı boş olan ürünlerde ${dative(platformLabel)} artık değer gönderilmez.`,
      confirmLabel: 'Varsayılanı Kaldır',
      destructive: true
    }))) return
    setBusy(true)
    try {
      await hubApi(`/connections/${connectionId}/attribute-defaults/${encodeURIComponent(item.externalAttributeId)}`, { method: 'DELETE' })
      await client.invalidateQueries({ queryKey: defaultsKey })
      await client.invalidateQueries({ queryKey: queryKeys.publicationAttributeReadiness() })
      await client.invalidateQueries({ queryKey: queryKeys.categoryMappings(connectionId) })
      onNotice(`“${item.attributeName}” varsayılanı kaldırıldı.`, 'success')
    } catch (reason) {
      onNotice(messageOf(reason, 'Varsayılan kaldırılamadı.'), 'error')
    } finally { setBusy(false) }
  }

  const canSave = Boolean(selected) && (freeText ? customValue.trim().length > 0 : Boolean(valueId))
  const requiredCandidates = candidates.filter(item => item.isRequired === true)
  const otherCandidates = candidates.filter(item => item.isRequired !== true)
  return <details className="attribute-defaults-panel" open={expanded || undefined}>
    {confirmDialog}
    <summary>
      <span className="panel-summary-title">Platform Varsayılanları<TitleHint label="Platform Varsayılanları">Ürünlerde boş kalan alanlar için {
            dative(platformLabel)
          } gönderilecek sabit değerler. Örn. Menşei için TR seçerseniz, menşei boş ürünlerde TR gider.</TitleHint>
      </span>
      <b className="panel-summary-count" aria-label={defaults.isSuccess ? `${existing.length} varsayılan` : 'Varsayılan sayısı bilinmiyor'}>{defaults.isSuccess ? existing.length : '—'}</b>
    </summary>
    <div className="attribute-defaults-body">
      <section className="attribute-defaults-section">
        <h4>Kayıtlı Varsayılanlar</h4>
        {/* Unknown is not "none": a failed read neither says "Henüz varsayılan yok" nor offers to add (scan 25 Nov 2026, D-4). */}
        {!defaults.isSuccess
          ? defaults.isError
            ? <p className="attribute-defaults-state" role="alert">Kayıtlı varsayılanlar yüklenemedi. <button type="button" className="secondary" onClick={() => void defaults.refetch()}>Yeniden Dene</button></p>
            : <p className="attribute-defaults-state">Kayıtlı varsayılanlar yükleniyor…</p>
          : existing.length > 0
          ? <ul className="attribute-defaults-list">
            {existing.map(item => <li key={item.externalAttributeId}>
              <span>{item.attributeName}</span>
              <strong>{defaultValueLabel(item)}</strong>
              <button type="button"
                className="secondary attribute-defaults-remove"
                aria-label={
                `${item.attributeName} varsayılanını kaldır`
              }
                title="Varsayılanı kaldır"
                disabled={
                busy
              }
                onClick={
                () => void remove(item)
              }>
                <UiIcon name="close" />
              </button>
            </li>)}
          </ul>
          : <p className="attribute-defaults-state">Henüz varsayılan yok.</p>}
      </section>
      {defaults.isSuccess && <section className="attribute-defaults-section attribute-defaults-add">
        <h4>Yeni Varsayılan<TitleHint label="Yeni Varsayılan">Ürüne girilen değer her zaman önce gelir; varsayılan yalnızca alan boşsa kullanılır.</TitleHint></h4>
        <div className="attribute-defaults-form">
          <label>
            <span>Özellik</span>
            <PanelSelect ariaLabel="Özellik"
              value={
              attributeId
            }
              placeholder="Özellik Seçin"
              onChange={
              next => { setAttributeId(next); setSearch(''); setValueId(''); setCustomValue('') }
            }
              options={
              [{ value: '', label: 'Özellik Seçin' }, ...requiredCandidates.map(item => ({ value: item.externalId, label: `${item.name} (Zorunlu)`, text: item.name })), ...otherCandidates.map(item => ({ value: item.externalId, label: item.name }))]
            } />
          </label>
          {selected && freeText && <label>
            <span>Gönderilecek Değer</span>
            <input {...notPersonalField} value={customValue} maxLength={320} placeholder="Değeri yazın" onChange={event => setCustomValue(event.target.value)} />
          </label>}
          {selected && !freeText && <label>
            <span>{platformLabel} Değeri</span>
            <SearchInput nativeClear value={search} placeholder={`${platformLabel} değerlerinde ara`} onChange={event => setSearch(event.target.value)} />
          </label>}
        </div>
        {selected && !freeText && (values.isLoading ? <p className="attribute-defaults-state">Değer listesi yükleniyor…</p>
          : values.isError ? <p className="attribute-defaults-state">Bu özelliğin değer listesi henüz alınmamış; önce kategori alanlarını yenileyin.</p>
            : <div className="attribute-defaults-values" role="listbox" aria-label={`${selected.name} değerleri`}>
              {
                shownValues.map(item => <button type="button"
                  role="option"
                  aria-selected={
                  valueId === item.externalId
                }
                  key={
                  item.externalId
                }
                  className={
                  valueId === item.externalId ? 'is-chosen' : undefined
                }
                  onClick={
                  () => setValueId(item.externalId)
                }>
                  {item.name}
                </button>)
              }
              {!foundValues.length && <p className="attribute-defaults-state">Aramayla eşleşen değer yok.</p>}
            </div>)}
        {selected && <div className="attribute-defaults-actions">
          <button type="button" className="secondary" disabled={busy} onClick={reset}>Vazgeç</button>
          <button data-write type="button" disabled={busy || !canSave} onClick={() => void save()}>{busy ? 'Kaydediliyor…' : 'Varsayılanı Kaydet'}</button>
        </div>}
      </section>}
    </div>
  </details>
}
