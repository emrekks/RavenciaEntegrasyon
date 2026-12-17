// The input of a missing product field, the same kind the product editor gives it: a searched list for an attribute with
// values, Evet / Hayır, a number or a text; the brand and the VAT list, desi, garanti and teslimat süresi.
import { PanelSelect } from '../../../shared/PanelSelect'
import { AttributeTextValueInput } from '../product-editor/AttributeTextValueInput'
import { sortOptionValues } from '../product-editor/OptionValueChips'
import type { CategoryRequirement } from '../product-editor/publication-readiness'
import { TURKISH_VAT_RATES } from '../product-editor-state'
import { cleanOptionValue, type Brand } from '../shared'
import type { MissingProductField } from './missing-field-save'
import { ValueSelect } from './ValueSelect'

type InputProps = { label: string; value: string; onChange: (value: string) => void; disabled?: boolean }

const numberFields: Partial<Record<MissingProductField, { placeholder: string; inputMode: 'decimal' | 'numeric' }>> = {
  desi: { placeholder: 'ör. 0,5', inputMode: 'decimal' },
  warrantyMonths: { placeholder: '0 = garanti yok', inputMode: 'numeric' },
  deliveryDays: { placeholder: '1-30', inputMode: 'numeric' }
}

export function ProductFieldInput({ field, label, value, onChange, disabled, brands }: InputProps & { field: MissingProductField; brands: readonly Brand[] | null }) {
  if (field === 'vatRate') return <PanelSelect ariaLabel={label} value={value} disabled={disabled} placeholder="Seçin" options={TURKISH_VAT_RATES.map(rate => ({ value: rate, label: `%${rate}` }))} onChange={onChange} />
  if (field === 'brandId') {
    if (!brands) return <span className="rr-muted">Markalar yükleniyor…</span>
    return <ValueSelect label={label} value={value} disabled={disabled} options={brands.filter(brand => brand.isActive).map(brand => ({ value: brand.id, label: brand.name }))} onChange={onChange} />
  }
  const { placeholder, inputMode } = numberFields[field]!
  return <input type="text" className="rr-in" aria-label={label} value={value} disabled={disabled} inputMode={inputMode} placeholder={placeholder} autoComplete="off" onChange={event => onChange(event.target.value)} />
}

export function AttributeInput({ requirement, label, value, onChange, disabled }: InputProps & { requirement: CategoryRequirement }) {
  const { attribute } = requirement
  if (attribute.values.length) {
    const options = sortOptionValues(attribute.name, attribute.values).map(item => ({ value: item.id, label: cleanOptionValue(item.value) }))
    return <ValueSelect label={label} value={value} disabled={disabled} options={options} onChange={onChange} />
  }
  if (attribute.dataType === 'BOOLEAN')
    return <PanelSelect ariaLabel={label} value={value} disabled={disabled} placeholder="Değer Seçin" options={[{ value: 'evet', label: 'Evet' }, { value: 'hayır', label: 'Hayır' }]} onChange={onChange} />
  return <AttributeTextValueInput className="rr-in" numeric={attribute.dataType === 'NUMBER'} ariaLabel={label} value={value} onChange={onChange} placeholder="Değer girin" />
}
