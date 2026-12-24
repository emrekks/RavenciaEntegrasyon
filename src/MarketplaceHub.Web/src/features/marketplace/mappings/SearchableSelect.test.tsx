import { act } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, type } from '../../../test/render'
import { SearchableSelect } from './MappingPages'

// The brand mapping list had no outside close: it stayed open over the page until an option was chosen.
const press = (element: Element) => act(() => {
  element.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, cancelable: true }))
  element.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }))
})
const options = [{ value: 'b1', label: 'Ravencia' }, { value: 'b2', label: 'Moda' }]

describe('SearchableSelect', () => {
  afterEach(() => cleanup())

  it('closes on a press outside, on Escape (focus back on the trigger) and after a choice', () => {
    const onChange = vi.fn()
    const { host } = render(<><SearchableSelect label="Trendyol Markası" value="" options={options} placeholder="Marka Seçin" onChange={onChange} /><p className="outside">sayfa</p></>)
    const trigger = host.querySelector<HTMLButtonElement>('.searchable-select-trigger')!
    act(() => trigger.click())
    expect(host.querySelector('.searchable-select-menu')).not.toBeNull()
    press(host.querySelector('.outside')!)
    expect(host.querySelector('.searchable-select-menu')).toBeNull()

    act(() => trigger.click())
    act(() => host.querySelector<HTMLInputElement>('.searchable-select-menu input')?.focus())
    act(() => { document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })) })
    expect(host.querySelector('.searchable-select-menu')).toBeNull()
    expect(document.activeElement).toBe(trigger)

    act(() => trigger.click())
    const option = [...host.querySelectorAll<HTMLElement>('.searchable-select-menu [role="option"], .searchable-select-menu button')].find(element => element.textContent?.includes('Moda'))!
    press(option)
    expect(onChange).toHaveBeenCalledWith('b2')
    expect(host.querySelector('.searchable-select-menu')).toBeNull()
  })

  // L49-13: a letter in the search emptied the choice (and with it the other side of the brand mapping card).
  it('typing in the search and leaving keeps the choice', () => {
    const onChange = vi.fn()
    const { host } = render(<><SearchableSelect label="Panel Markası" value="b1" options={options} placeholder="Marka Seçin" onChange={onChange} /><p className="outside">sayfa</p></>)
    act(() => host.querySelector<HTMLButtonElement>('.searchable-select-trigger')!.click())
    type(host.querySelector<HTMLInputElement>('.searchable-select-menu input')!, 'mod')
    press(host.querySelector('.outside')!)
    expect(host.querySelector('.searchable-select-menu')).toBeNull()
    expect(onChange).not.toHaveBeenCalled()
    expect(host.querySelector('.searchable-select-trigger')!.textContent).toBe('Ravencia')
  })

  it('a touch keyboard\'s search key picks the first match, and with no match leaves the list and the keyboard open', () => {
    vi.stubGlobal('matchMedia', (query: string) => ({ matches: query === '(pointer: coarse)', media: query, addEventListener: () => {}, removeEventListener: () => {} }))
    try {
      const onChange = vi.fn()
      const { host } = render(<SearchableSelect label="Panel Markası" value="" options={options} placeholder="Marka Seçin" onChange={onChange} />)
      act(() => host.querySelector<HTMLButtonElement>('.searchable-select-trigger')!.click())
      const field = () => host.querySelector<HTMLInputElement>('.searchable-select-menu input')!
      const enter = () => act(() => { field().dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })) })
      type(field(), 'yok böyle')
      enter()
      expect(onChange).not.toHaveBeenCalled()
      expect(document.activeElement).toBe(field())
      type(field(), 'mod')
      enter()
      expect(onChange).toHaveBeenCalledWith('b2')
      expect(host.querySelector('.searchable-select-menu')).toBeNull()
    } finally { vi.unstubAllGlobals() }
  })
})
