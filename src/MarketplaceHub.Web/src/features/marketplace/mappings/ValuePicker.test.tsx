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
})
