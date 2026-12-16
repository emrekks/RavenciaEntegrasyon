import { useState } from 'react'
import { RrModal } from '../../../shared/ui/rr-components'
import { PanelSelect } from '../../../shared/PanelSelect'
import { notPersonalField } from '../../../shared/not-personal-field'

export type VariantOptionEditField = {
  name: string
  value: string
  // The panel values this option takes (its category attribute); null when the option has no attribute, then the
  // value is typed.
  values: Array<{ id: string; value: string }> | null
}
export type VariantOptionEditChange = { name: string; from: string; to: string; valueId: string | null }

// "Varyant Düzenleme": the option values of one variant row. The row's option text is never typed into directly;
// values come from the category attribute's list, and the switch applies a change to every row holding the same value.
export function VariantOptionEditDialog({ label, fields, sameValueCount, onClose, onSave }: {
  label: string
  fields: VariantOptionEditField[]
  sameValueCount: (name: string, value: string) => number
  onClose: () => void
  onSave: (changes: VariantOptionEditChange[], applyToAll: boolean) => void
}) {
  const [draft, setDraft] = useState(() => Object.fromEntries(fields.map(field => [field.name, field.value])))
  const [applyToAll, setApplyToAll] = useState(false)
  const changes = fields
    .filter(field => (draft[field.name] ?? '').trim() && draft[field.name].trim() !== field.value.trim())
    .map(field => ({ name: field.name, from: field.value, to: draft[field.name].trim(), valueId: field.values?.find(value => value.value === draft[field.name])?.id ?? null }))
  const affected = changes.reduce((total, change) => Math.max(total, sameValueCount(change.name, change.from)), 0)

  return <RrModal crumb="Varyant Düzenleme" title={label} size="md" modalClass="variant-option-edit-modal" onClose={onClose}
    foot={
      <>
        <span className="rr-note" />
        <button type="button" className="rr-btn" onClick={onClose}>Vazgeç</button>
        <button type="button" className="rr-btn rr-primary" disabled={!changes.length} onClick={() => onSave(changes, applyToAll)}>Uygula</button>
      </>
    }>
    {/* No <form>: the window's React tree sits inside the editor form, and a nested form would submit the page. */}
    <div className="variant-option-edit-grid">
      {fields.map(field => <div className="variant-option-edit-pair" key={field.name}>
        <label className="rr-fld"><small>Seçenek Adı</small><input className="rr-in" value={field.name} readOnly disabled /></label>
        <label className="rr-fld"><small>Seçenek Değeri</small>{field.values
          ? <PanelSelect ariaLabel={
            field.name
          }
            value={
            draft[field.name] ?? ''
          }
            onChange={
            next => setDraft(current => ({ ...current, [field.name]: next }))
          }
            options={
            [...(field.values.some(value => value.value === field.value) ? [] : [{ value: field.value, label: field.value }]), ...field.values.map(value => ({ value: value.value, label: value.value }))]
          } />
          : <input {...notPersonalField} className="rr-in" value={draft[field.name] ?? ''} onChange={event => setDraft(current => ({ ...current, [field.name]: event.target.value }))} />}</label>
      </div>)}
    </div>
    <label className="variant-option-edit-switch">
      <span><strong>Tüm Aynı Varyantlarda Düzelt</strong><small>{applyToAll ? (affected > 1 ? `Aynı değeri taşıyan ${affected} varyantın tümü değişir.` : 'Aynı değeri taşıyan tüm varyantlar değişir.') : 'Yalnız bu varyant değişir.'}</small></span>
      <input type="checkbox" role="switch" className="rr-qt-switch" checked={applyToAll} onChange={event => setApplyToAll(event.target.checked)} aria-label="Tüm aynı varyantlarda düzelt" />
    </label>
  </RrModal>
}
