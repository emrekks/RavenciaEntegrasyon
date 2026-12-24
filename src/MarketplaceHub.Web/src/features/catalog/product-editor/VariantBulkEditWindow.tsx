// The variant table's "Toplu … Değiştir" window (EditorWindows draws the backdrop around it). What is typed and picked here (mode, value, colour and size
// filters) is this window's own state: kept in the editor's state it rendered the whole editor again on every
// keystroke and every filter pick, which is what made the window slow to answer on a product with many variants.
import { useMemo, useState } from 'react'
import { TitleHint, UiIcon, DialogSurface } from '../../../shared/components'
import { variantBulkModeLabels, type VariantBulkEditField, type VariantBulkMode } from '../variant-bulk-edit'
import { filterVariantsByOptions } from '../variant-filtering'
import { rowMatchesVariantMediaValue, touchScreen, variantBulkEditLabels } from './editor-helpers'
import { VariantFilterDropdown } from './VariantFilterDropdown'
import type { VariantDraft, VariantFilterSelections, VariantMediaGroup } from './editor-types'

export function VariantBulkEditWindow({ field, variantRows, filterGroups, onApply, onClose }: {
  field: VariantBulkEditField
  variantRows: VariantDraft[]
  filterGroups: VariantMediaGroup[]
  // Answers the message to show here, or null once the value is applied (the editor then closes the window).
  onApply: (mode: VariantBulkMode, value: string, filterSelections: VariantFilterSelections) => string | null
  onClose: () => void
}) {
  const [mode, setMode] = useState<VariantBulkMode>('set')
  const [value, setValue] = useState('')
  const [error, setError] = useState('')
  const [filterSelections, setFilterSelections] = useState<VariantFilterSelections>({})
  const matchingCount = useMemo(() => filterVariantsByOptions(variantRows, filterGroups, filterSelections, rowMatchesVariantMediaValue).length, [variantRows, filterGroups, filterSelections])
  const label = variantBulkEditLabels[field]
  const apply = () => setError(onApply(mode, value, filterSelections) ?? '')
  return <DialogSurface as="section" onClose={onClose} id="variant-bulk-edit-dialog" className="workspace-modal variant-bulk-edit-modal" aria-labelledby="variant-bulk-edit-title" onMouseDown={event => event.stopPropagation()}>
      <header>
        <div><p className="eyebrow">Varyantlar</p><h2 id="variant-bulk-edit-title">Toplu {label} Değiştir<TitleHint label={`Toplu ${label} Değiştir`}>Filtrelerle eşleşen varyant satırlarına uygulanır.</TitleHint></h2></div>
        <button type="button" className="modal-close" onClick={onClose} aria-label="Toplu değişiklik penceresini kapat"><UiIcon name="close" /></button>
      </header>
      <div className="variant-bulk-edit-body">
        {
          filterGroups.length > 0 && <section className="variant-bulk-edit-filters"
            aria-label="Renk ve beden filtreleri">
            <strong>Renk ve beden seçin</strong>
            <div>
              {
                filterGroups.map(group => <VariantFilterDropdown key={
                  group.id
                }
                  group={
                  group
                }
                  selectedValueIds={
                  filterSelections[group.id] ?? []
                }
                  onToggle={
                  valueId => setFilterSelections(current => ({ ...current, [group.id]: (current[group.id] ?? []).includes(valueId) ? current[group.id].filter(id => id !== valueId) : [...(current[group.id] ?? []), valueId] }))
                }
                  onClear={
                  () => setFilterSelections(current => ({ ...current, [group.id]: [] }))
                } />)
              }
            </div>
          </section>
        }
        <div className="variant-bulk-edit-target"><span>Uygulanacak Varyant</span><strong>{matchingCount.toLocaleString('tr-TR')} / {variantRows.length.toLocaleString('tr-TR')} satır</strong></div>
        <div className="variant-bulk-modes"
          role="group"
          aria-label="İşlem türü">
          {
            (
              ['set', 'increase', 'decrease'] as const
            ).map(item => <button key={
              item
            }
              type="button"
              className={
              mode === item ? 'is-on' : undefined
            }
              aria-pressed={
              mode === item
            }
              onClick={
              () => { setMode(item); setError('') }
            }>
              {variantBulkModeLabels[item]}
            </button>)
          }
        </div>
        <label htmlFor="variant-bulk-edit-value">Yeni {
            label
          } Değeri<input id="variant-bulk-edit-value"
            data-autofocus={
            touchScreen ? undefined : true
          }
            type="text"
            inputMode={
            field === 'stock' ? 'numeric' : 'decimal'
          }
            autoComplete="off"
            value={
            value
          }
            aria-describedby={
            error ? 'variant-bulk-edit-help variant-bulk-edit-error' : 'variant-bulk-edit-help'
          }
            onKeyDown={
            event => { if (event.key === 'Enter' && !event.nativeEvent.isComposing) { event.preventDefault(); if (matchingCount) apply() } }
          }
            onChange={
            event => { setValue(event.target.value); setError('') }
          } />
        </label>
        <small id="variant-bulk-edit-help">
          {field === 'stock' ? 'Stok tam sayı ve sıfırdan büyük veya eşit olmalıdır.' : 'Tutar sıfır veya daha büyük olmalıdır.'}
          {mode === 'increase' ? ' Girilen değer mevcut değere eklenir.' : mode === 'decrease' ? ' Girilen değer mevcut değerden çıkarılır; sonuç 0\'ın altına inmez.' : ''}
        </small>
        {error && <p id="variant-bulk-edit-error" className="variant-bulk-edit-error" role="alert">{error}</p>}
      </div>
      <footer><button type="button" className="secondary" onClick={onClose}>Vazgeç</button><button type="button" onClick={apply} disabled={!matchingCount}>Uygula</button></footer>
    </DialogSurface>
}
