import { useRef, type ComponentPropsWithRef } from 'react'
import { closeTouchKeyboard, onTouchScreen } from '../focus'
import { notPersonalField } from '../not-personal-field'
import './search-input.css'

// Every search and filter text field of the panel (search-input-guard.test.mjs holds the panel to it). What each attribute is for on iOS:
// - enterkeyhint="search" draws the keyboard's blue magnifier key (WebKit: WKContentViewInteraction.mm, _updateTextInputTraits).
//   No inputmode: "search" there is the web address keyboard (a full stop beside a short space bar), unset is the plain one.
// - name="search" with autocomplete="off" keeps "AutoFill Contact" and the person's own name away. Safari ignores
//   autocomplete="off" alone (Apple, "Improving AutoFill experiences for your forms") and guesses from labels and placeholders
//   ("Ürün adı", "müşteri"); "search" is on its list of fields to leave alone. So the visible texts need not change.
const searchAttributes = { type: 'search', enterKeyHint: 'search', ...notPersonalField, autoCorrect: 'off', autoCapitalize: 'off', spellCheck: false } as const

type SearchInputProps = Omit<ComponentPropsWithRef<'input'>, keyof typeof searchAttributes | 'inputMode'> & {
  /** The keyboard's search key on a touch screen: apply the text now instead of after the typing pause. A desktop's Enter stays the field's own onKeyDown. */
  onSearch?: (text: string) => void
  /** A picker that closes when its field loses focus: the search key leaves the keyboard open. */
  keepKeyboard?: boolean
  /** Show the browser's own clear cross (fields that always had it). */
  nativeClear?: boolean
}

export function SearchInput({ onSearch, keepKeyboard = false, nativeClear = false, onKeyDown, onChange, ...props }: SearchInputProps) {
  const escaping = useRef(false)
  return <input {...props} {...searchAttributes} data-native-clear={nativeClear || undefined}
    onChange={event => {
      // A browser empties a search field on Escape; without the clear cross the field keeps its text, as a plain text box does.
      if (escaping.current && !event.target.value) return
      onChange?.(event)
    }}
    onKeyDown={event => {
      onKeyDown?.(event)
      if (event.key === 'Escape' && !nativeClear) {
        escaping.current = true
        window.setTimeout(() => { escaping.current = false }, 0)
      }
      // A picker that took the Enter (the highlighted row) has prevented it.
      if (event.key !== 'Enter' || event.defaultPrevented || event.nativeEvent.isComposing) return
      if (!onTouchScreen()) return
      // Never the form's submit or its first button: the search key searches.
      event.preventDefault()
      onSearch?.(event.currentTarget.value)
      if (!keepKeyboard) closeTouchKeyboard(event.currentTarget)
    }} />
}
