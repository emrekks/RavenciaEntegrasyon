import { act } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, click, render } from '../../../test/render'
import { ValuePicker, pickerOptions, rankPickerMatches } from './ValuePicker'

afterEach(cleanup)
const options = pickerOptions([{ externalId: '1', name: 'Kadın > Giyim > Bluz' }, { externalId: '2', name: 'Erkek > Gömlek' }, { externalId: '3', name: 'Kadın Bluz' }])
const items = () => [...document.querySelectorAll<HTMLButtonElement>('.vp-list [role="option"]')]

describe('ValuePicker in "Eksikleri Gider"', () => {
  it('finds a category by words that stand apart in its path, after the names that hold them together', () => {
    expect(rankPickerMatches(options, 'kadin bluz').map(option => option.value)).toEqual(['3', '1'])
    expect(rankPickerMatches(options, 'bluz').map(option => option.value)).toEqual(['1', '3'])
  })

  it('says so while the list is on its way and shows it when it is here', () => {
    const onOpen = vi.fn()
    const view = (list: typeof options, notice?: string) => <ValuePicker value="" options={list} label="Kategori" placeholder="Kategori seçin" onChange={() => undefined} onOpen={onOpen} notice={notice} fitOptions />
    const { host, rerender } = render(view([], 'Liste yükleniyor…'))
    expect(host.querySelector('.vp-trigger')!.textContent).toBe('Kategori seçin')
    click(host.querySelector<HTMLElement>('.vp-trigger')!)
    expect(onOpen).toHaveBeenCalledTimes(1)
    expect(document.querySelector('.vp-list')!.textContent).toBe('Liste yükleniyor…')
    rerender(view(options))
    expect(items()).toHaveLength(3)
  })

  it('lists the likely values first, each once, and chooses none of them', () => {
    const onChange = vi.fn()
    const { host } = render(<ValuePicker value="" options={options} label="Değer" onChange={onChange} suggest={() => [options[1]]} />)
    click(host.querySelector<HTMLElement>('.vp-trigger')!)
    expect(document.querySelector('.vp-group')!.textContent).toBe('Benzer Değerler')
    expect(items().map(item => item.textContent)).toEqual(['Erkek > Gömlek', 'Kadın > Giyim > Bluz', 'Kadın Bluz'])
    expect(onChange).not.toHaveBeenCalled()
    const search = document.querySelector<HTMLInputElement>('.vp-menu input')!
    act(() => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(search, 'kadın'); search.dispatchEvent(new Event('input', { bubbles: true })) })
    expect(document.querySelector('.vp-group')).toBeNull()
  })

  it('shows the whole list A–Z as soon as it opens, from the keyboard too, chooses nothing and narrows as the user types', () => {
    Element.prototype.scrollIntoView ??= () => undefined
    const onChange = vi.fn()
    const sizes = pickerOptions([{ externalId: 'xl', name: 'XL' }, { externalId: '3xl', name: '3XL' }, { externalId: 'm', name: 'M' }, { externalId: '2xl', name: '2XL' }])
    const { host } = render(<ValuePicker value="" options={sizes} label="Beden" onChange={onChange} />)
    const trigger = host.querySelector<HTMLButtonElement>('.vp-trigger')!
    act(() => { trigger.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true })) })
    expect(items().map(item => item.textContent)).toEqual(['2XL', '3XL', 'M', 'XL'])
    expect(items().some(item => item.getAttribute('aria-selected') === 'true')).toBe(false)
    expect(trigger.textContent).toBe('Değer Seçin')
    const search = document.querySelector<HTMLInputElement>('.vp-menu input')!
    act(() => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(search, 'xl'); search.dispatchEvent(new Event('input', { bubbles: true })) })
    expect(items().map(item => item.textContent)).toEqual(['XL', '2XL', '3XL'])
    act(() => { search.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true })) })
    act(() => { search.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })) })
    expect(onChange).toHaveBeenCalledWith('2xl')
  })

  // Live, 22 Dec 2026: the first open started at the top of the list, the chosen value out of view; only the second scrolled.
  it('scrolls to the chosen value on the first open and on the next one', () => {
    const scrolled: Array<string | null> = []
    const before = Element.prototype.scrollIntoView
    Element.prototype.scrollIntoView = function (this: Element) { scrolled.push(this.textContent) }
    try {
      const { host } = render(<ValuePicker value="3" options={options} label="Değer" onChange={() => undefined} />)
      const trigger = host.querySelector<HTMLElement>('.vp-trigger')!
      click(trigger)
      expect(document.querySelector('[aria-selected="true"]')!.textContent).toBe('Kadın Bluz')
      expect(scrolled).toEqual(['Kadın Bluz'])
      click(trigger)
      expect(document.querySelector('.vp-menu')).toBeNull()
      click(trigger)
      expect(scrolled).toEqual(['Kadın Bluz', 'Kadın Bluz'])
    } finally { Element.prototype.scrollIntoView = before }
  })

  // Hepsiburada Renk holds 17,254 values and the list draws 300 rows: the chosen one must not fall outside them.
  it('has the chosen value in the list and scrolls to it on the first open, however far down the alphabet it is', () => {
    const scrolled: Array<string | null> = []
    const before = Element.prototype.scrollIntoView
    Element.prototype.scrollIntoView = function (this: Element) { scrolled.push(this.textContent) }
    try {
      const many = pickerOptions(Array.from({ length: 20000 }, (_, index) => ({ externalId: String(index), name: 'Renk ' + String(index).padStart(5, '0') })))
      const onChange = vi.fn()
      for (const suggest of [undefined, () => [many[10]]]) {
        scrolled.length = 0
        const { host } = render(<ValuePicker value="15000" options={many} label="Renk" onChange={onChange} suggest={suggest} />)
        click(host.querySelector<HTMLElement>('.vp-trigger')!)
        const chosen = document.querySelector('[aria-selected="true"]')!
        expect(chosen.textContent).toBe('Renk 15000')
        expect(chosen.getAttribute('data-active')).toBe('true')
        expect(scrolled).toEqual(['Renk 15000'])
        expect(items()).toHaveLength(suggest ? 302 : 301)
        expect(new Set(items().map(item => item.textContent)).size).toBe(items().length)
        expect(document.querySelector('.vp-group')!.textContent).toBe('Seçili Değer')
        expect(document.querySelector('.vp-list')!.textContent).toContain((suggest ? '19.698' : '19.699') + ' değer daha var')
        const search = document.querySelector<HTMLInputElement>('.vp-menu input')!
        act(() => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(search, '19999'); search.dispatchEvent(new Event('input', { bubbles: true })) })
        expect(items().map(item => item.textContent)).toEqual(['Renk 19999'])
        act(() => { search.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })) })
        expect(onChange).toHaveBeenLastCalledWith('19999')
        cleanup()
      }
    } finally { Element.prototype.scrollIntoView = before }
  })

  it('names the pinned value by what is being chosen', () => {
    const many = pickerOptions(Array.from({ length: 400 }, (_, index) => ({ externalId: String(index), name: 'Kategori ' + String(index).padStart(3, '0') })))
    const { host } = render(<ValuePicker value="399" options={many} label="Kategori" noun="kategori" onChange={() => undefined} />)
    click(host.querySelector<HTMLElement>('.vp-trigger')!)
    expect(document.querySelector('.vp-group')!.textContent).toBe('Seçili Kategori')
  })

  it('names what it holds in every text, and says which row the arrow keys are on', () => {
    const { host } = render(<ValuePicker value="9" options={options} label="Kategori" noun="kategori" onChange={() => undefined} suggest={() => [options[1]]} />)
    expect(host.querySelector('.vp-trigger')!.textContent).toBe('Listede olmayan kategori')
    click(host.querySelector<HTMLElement>('.vp-trigger')!)
    expect(document.querySelector('.vp-group')!.textContent).toBe('Benzer Kategoriler')
    expect(render(<ValuePicker value="" options={options} label="Boş" noun="kategori" onChange={() => undefined} />).host.textContent).toBe('Kategori Seçin')
    const search = document.querySelector<HTMLInputElement>('.vp-menu input')!
    const activeRow = () => document.getElementById(search.getAttribute('aria-activedescendant') ?? '')
    expect(activeRow()!.textContent).toBe('Erkek > Gömlek')
    act(() => { search.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true })) })
    expect(activeRow()!.textContent).toBe('Kadın > Giyim > Bluz')
    expect(activeRow()!.getAttribute('data-active')).toBe('true')
  })
})
