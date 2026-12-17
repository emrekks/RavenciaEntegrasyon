import { cleanOptionValue } from '../shared'
export { sortOptionValues } from './option-value-order'

type OptionValue = { id: string; value: string }

// Chips share one size; a longer value (Standart, Kahverengi) takes two or three cells of the grid.
/**
 * The value picker of one option group: chosen values on top as removable chips, the rest below in a scrolling list.
 * `values` arrive already sorted (A-Z, sizes in size order); both areas keep that order, so an unselected chip returns to its place.
 */
export function OptionValueChips({ groupName, values, selectedIds, filter, onToggle }: {
  groupName: string
  values: OptionValue[]
  selectedIds: string[]
  filter: (values: OptionValue[]) => OptionValue[]
  onToggle: (valueId: string) => void
}) {
  const selected = values.filter(value => selectedIds.includes(value.id))
  const available = filter(values.filter(value => !selectedIds.includes(value.id)))
  return (
    <>
      {selected.length > 0 && (
        <div className="option-chip-selected" role="group" aria-label={`Seçili ${groupName} değerleri`}>
          {selected.map(value => {
            const label = cleanOptionValue(value.value)
            return (
              <button type="button" key={value.id} title={`${label} seçimini kaldır`} aria-pressed="true" className="option-chip option-chip-chosen active" onClick={() => onToggle(value.id)}>
                <span className="option-chip-label">{label}</span><span className="option-chip-remove" aria-hidden="true">×</span>
              </button>
            )
          })}
        </div>
      )}
      <div className="option-chip-list" role="group" aria-label={`${groupName} değerleri`}>
        {available.map(value => {
          const label = cleanOptionValue(value.value)
          return (
            <button type="button" key={value.id} title={label} aria-pressed="false" className="option-chip" onClick={() => onToggle(value.id)}>
              {label}
            </button>
          )
        })}
      </div>
    </>
  )
}
