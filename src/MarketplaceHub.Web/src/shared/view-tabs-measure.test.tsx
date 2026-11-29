import { afterEach, describe, expect, it, vi } from 'vitest'
import { act } from 'react'
import { cleanup, render } from '../test/render'
import { ViewTabsWithMore } from './view-tabs'

const items = (counts: Record<string, number> = {}) => ['a', 'b', 'c', 'd', 'e'].map(value => ({ value, label: value.toUpperCase(), count: counts[value] ?? 3 }))
const names = () => [...document.querySelectorAll('[role=tablist] > [role=tab]:not(.rv-view-tabs-more)')].map(tab => tab.textContent)
const rect = (width: number) => ({ width, height: 36, top: 0, left: 0, right: width, bottom: 36, x: 0, y: 0, toJSON: () => ({}) })

// Layout mock: the row is `row.width` px wide; a tab and the Diğer button are 100 px, plus 10 px per extra character of the count.
function layout(row: { width: number }) {
  vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockImplementation(function (this: HTMLElement) { return this.getAttribute('role') === 'tablist' ? row.width : 0 })
  const original = HTMLElement.prototype.getBoundingClientRect
  return vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (this: HTMLElement) {
    if (this.getAttribute('role') !== 'tab') return original.call(this)
    return rect(100 + ((this.querySelector('.rv-tab-count')?.textContent?.length ?? 1) - 1) * 10)
  })
}
const ui = (value = 'a', counts?: Record<string, number>) => <ViewTabsWithMore items={items(counts)} value={value} onChange={() => undefined} ariaLabel="Ölçüm" />

afterEach(() => { cleanup(); vi.restoreAllMocks(); localStorage.clear() })

describe('ViewTabsWithMore measuring', () => {
  it('shows every tab and no Diğer button when their summed widths fit', () => {
    layout({ width: 520 })
    render(ui())
    expect(names()).toEqual(['A3', 'B3', 'C3', 'D3', 'E3'])
    expect(document.querySelector('.rv-view-tabs-more')).toBeNull()
  })

  it('moves only the tabs that do not fit into Diğer, last first, leaving room for the Diğer button', () => {
    layout({ width: 420 }) // five tabs need 500; three tabs + Diğer need 400, four + Diğer 500
    render(ui())
    expect(names()).toEqual(['A3', 'B3', 'C3'])
    expect(document.querySelector('.rv-view-tabs-more')).not.toBeNull()
    act(() => { document.querySelector<HTMLElement>('.rv-view-tabs-more')!.click() })
    expect([...document.querySelectorAll('[role=menuitemradio]')].map(item => item.textContent)).toEqual(['D3', 'E3'])
  })

  it('keeps the selected tab in the row: it swaps in for the last one that fits', () => {
    layout({ width: 420 })
    render(ui('e'))
    expect(names()).toEqual(['A3', 'B3', 'E3'])
    expect(document.querySelector('.rv-view-tabs-more')?.classList.contains('is-active')).toBe(false)
  })

  it('measures again when the row gets wider or narrower', () => {
    const row = { width: 420 }
    layout(row)
    render(ui())
    expect(names()).toEqual(['A3', 'B3', 'C3'])
    row.width = 520
    act(() => { window.dispatchEvent(new Event('resize')) })
    expect(names()).toEqual(['A3', 'B3', 'C3', 'D3', 'E3'])
    row.width = 320
    act(() => { window.dispatchEvent(new Event('resize')) })
    expect(names()).toEqual(['A3', 'B3'])
  })

  it('measures again when a count grows wider (99 -> 1.000)', () => {
    layout({ width: 510 })
    const view = render(ui('a', { a: 99 }))
    expect(names()).toEqual(['A99', 'B3', 'C3', 'D3', 'E3'])
    expect(document.querySelector('.rv-view-tabs-more')).toBeNull()
    view.rerender(ui('a', { a: 1000 }))
    expect(names()).toEqual(['A1000', 'B3', 'C3'])
    expect(document.querySelector('.rv-view-tabs-more')).not.toBeNull()
  })

  it('does not read the layout again for a plain re-render', () => {
    const spy = layout({ width: 420 })
    const view = render(ui())
    const reads = spy.mock.calls.length
    for (let index = 0; index < 5; index += 1) view.rerender(ui())
    expect(spy.mock.calls.length).toBe(reads)
  })

  it('moves focus along the row with the arrow keys, Home and End', () => {
    layout({ width: 520 })
    render(ui())
    const tabs = [...document.querySelectorAll<HTMLElement>('[role=tab]')]
    tabs[0].focus()
    act(() => { tabs[0].dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true })) })
    expect(document.activeElement).toBe(tabs[1])
    act(() => { tabs[1].dispatchEvent(new KeyboardEvent('keydown', { key: 'End', bubbles: true })) })
    expect(document.activeElement).toBe(tabs[4])
    act(() => { tabs[4].dispatchEvent(new KeyboardEvent('keydown', { key: 'Home', bubbles: true })) })
    expect(document.activeElement).toBe(tabs[0])
  })
})
