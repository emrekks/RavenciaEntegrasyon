import { act, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { SearchInput } from './SearchInput'

let container: HTMLDivElement
let root: Root
let touch = false
;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

beforeEach(() => {
  touch = false
  vi.stubGlobal('matchMedia', (query: string) => ({ matches: touch && query === '(pointer: coarse)', media: query, addEventListener: () => {}, removeEventListener: () => {} }))
  container = document.createElement('div'); document.body.appendChild(container); root = createRoot(container)
})
afterEach(() => { act(() => root.unmount()); container.remove(); vi.unstubAllGlobals() })

const field = () => container.querySelector('input')!
function press(key: string, init: KeyboardEventInit = {}) {
  const event = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...init })
  act(() => { field().dispatchEvent(event) })
  return event
}
function type(value: string) {
  act(() => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(field(), value); field().dispatchEvent(new Event('input', { bubbles: true })) })
}

describe('SearchInput', () => {
  it('asks iOS for the search key and gives its contact guess nothing to go on', () => {
    act(() => root.render(<SearchInput aria-label="Ürün ara" placeholder="Ürün adı" className="rr-in" defaultValue="" />))
    const attributes = Object.fromEntries([...field().attributes].map(item => [item.name, item.value]))
    expect(attributes).toMatchObject({ type: 'search', name: 'search', enterkeyhint: 'search', autocomplete: 'off', autocorrect: 'off', autocapitalize: 'off', spellcheck: 'false', class: 'rr-in', placeholder: 'Ürün adı' })
    // inputmode="search" is iOS's web address keyboard (a full stop beside a short space bar), not the one asked for.
    expect(attributes).not.toHaveProperty('inputmode')
  })

  it('on touch the search key applies the typed text once and closes the keyboard, without submitting or pressing a button', () => {
    touch = true
    const search = vi.fn(); const submit = vi.fn((event: { preventDefault: () => void }) => event.preventDefault()); const press1 = vi.fn()
    act(() => root.render(<form onSubmit={submit}><SearchInput aria-label="Ara" defaultValue="" onSearch={search} /><button type="button" onClick={press1}>Temizle</button><button>Kaydet</button></form>))
    act(() => field().focus()); type('saç örgü')
    const event = press('Enter')
    expect(search.mock.calls).toEqual([['saç örgü']])
    expect(event.defaultPrevented).toBe(true)
    expect(document.activeElement).not.toBe(field())
    expect(submit).not.toHaveBeenCalled(); expect(press1).not.toHaveBeenCalled()
  })

  it('on a desktop Enter stays the page\'s own: nothing applied early, focus kept, the form\'s Enter not stopped', () => {
    const search = vi.fn(); const own = vi.fn()
    act(() => root.render(<SearchInput aria-label="Ara" defaultValue="" onSearch={search} onKeyDown={own} />))
    act(() => field().focus())
    expect(press('Enter').defaultPrevented).toBe(false)
    expect(search).not.toHaveBeenCalled(); expect(own).toHaveBeenCalledOnce()
    expect(document.activeElement).toBe(field())
  })

  it('leaves an Enter the picker took (the highlighted row) to the picker', () => {
    touch = true
    const search = vi.fn()
    act(() => root.render(<SearchInput aria-label="Ara" defaultValue="" onSearch={search} onKeyDown={event => { if (event.key === 'Enter') event.preventDefault() }} />))
    act(() => field().focus()); press('Enter')
    expect(search).not.toHaveBeenCalled()
    expect(document.activeElement).toBe(field())
  })

  it('keepKeyboard: a picker that closes on blur stays open', () => {
    touch = true
    act(() => root.render(<SearchInput aria-label="Ara" defaultValue="" keepKeyboard />))
    act(() => field().focus())
    expect(press('Enter').defaultPrevented).toBe(true)
    expect(document.activeElement).toBe(field())
  })

  it('ignores the Enter that ends a composition and every other key', () => {
    touch = true
    const search = vi.fn()
    act(() => root.render(<SearchInput aria-label="Ara" defaultValue="" onSearch={search} />))
    act(() => field().focus())
    press('Enter', { isComposing: true }); press('a')
    expect(search).not.toHaveBeenCalled()
    expect(document.activeElement).toBe(field())
  })

  // Browsers empty a type="search" field on Escape; these fields were plain text boxes and keep what was typed.
  it('Escape does not empty the field, unless the field shows the browser\'s own clear cross', async () => {
    function Page({ nativeClear }: { nativeClear: boolean }) {
      const [text, setText] = useState('bluz')
      return <SearchInput aria-label="Ara" value={text} nativeClear={nativeClear} onChange={event => setText(event.target.value)} />
    }
    act(() => root.render(<Page nativeClear={false} />))
    expect(press('Escape').defaultPrevented).toBe(false); type('')
    expect(field().value).toBe('bluz')
    expect(field().hasAttribute('data-native-clear')).toBe(false)
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 5)) })
    act(() => root.render(<Page nativeClear />))
    press('Escape'); type('')
    expect(field().value).toBe('')
    expect(field().hasAttribute('data-native-clear')).toBe(true)
  })
})
