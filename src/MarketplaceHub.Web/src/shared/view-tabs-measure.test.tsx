import { afterEach, describe, expect, it, vi } from 'vitest'
import { act } from 'react'
import { cleanup, render } from '../test/render'
import { ViewTabsWithMore, viewTabLabel } from './view-tabs'

const items = (counts: Record<string, number> = {}) => ['a', 'b', 'c', 'd', 'e'].map(value => ({ value, label: value.toUpperCase(), count: counts[value] ?? 3 }))
const names = () => [...document.querySelectorAll('[role=tablist] > [role=tab]:not(.rv-view-tabs-more)')].map(tab => tab.textContent)
// node:fs without @types/node, as bottom-nav-motion.test.tsx does.
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: string, encoding: 'utf8'): string }
const tabStyles = fs.readFileSync(`${(globalThis as unknown as { process: { cwd(): string } }).process.cwd()}/src/shared/view-tabs.css`, 'utf8')
const rect = (width: number) => ({ width, height: 36, top: 0, left: 0, right: width, bottom: 36, x: 0, y: 0, toJSON: () => ({}) })

// Layout mock (a tab is 100 px, compact 80, compact without icons 60): the row is `row.width` px wide; a tab and the Diğer button are 100 px, plus 10 px per extra character of the count.
function layout(row: { width: number }) {
  vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockImplementation(function (this: HTMLElement) { return this.getAttribute('role') === 'tablist' ? row.width : 0 })
  const original = HTMLElement.prototype.getBoundingClientRect
  return vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (this: HTMLElement) {
    if (this.getAttribute('role') !== 'tab') return original.call(this)
    const row = this.closest('[role=tablist]')
    const base = row?.classList.contains('is-short-labels') ? 50 : row?.classList.contains('is-no-icons') ? 60 : row?.classList.contains('is-compact') ? 80 : 100
    return rect(base + ((this.querySelector('.rv-tab-count')?.textContent?.length ?? 1) - 1) * 10)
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
    layout({ width: 270 }) // no look fits five tabs (300 at best); three tabs + Diğer need 240, four + Diğer 300
    render(ui())
    expect(names()).toEqual(['A3', 'B3', 'C3'])
    expect(document.querySelector('.rv-view-tabs-more')).not.toBeNull()
    act(() => { document.querySelector<HTMLElement>('.rv-view-tabs-more')!.click() })
    expect([...document.querySelectorAll('[role=menuitemradio]')].map(item => item.textContent)).toEqual(['D3', 'E3'])
  })

  it('keeps the selected tab in the row: it swaps in for the last one that fits', () => {
    layout({ width: 270 })
    render(ui('e'))
    expect(names()).toEqual(['A3', 'B3', 'E3'])
    expect(document.querySelector('.rv-view-tabs-more')?.classList.contains('is-active')).toBe(false)
  })

  it('measures again when the row gets wider or narrower', () => {
    const row = { width: 270 }
    layout(row)
    render(ui())
    expect(names()).toEqual(['A3', 'B3', 'C3'])
    row.width = 520
    act(() => { window.dispatchEvent(new Event('resize')) })
    expect(names()).toEqual(['A3', 'B3', 'C3', 'D3', 'E3'])
    row.width = 200
    act(() => { window.dispatchEvent(new Event('resize')) })
    expect(names()).toEqual(['A3', 'B3'])
  })

  it('measures again when a count grows wider (99 -> 1.000)', () => {
    layout({ width: 320 })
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
  // Normal, compact and compact-without-icons are tried in this order, all tabs in one look; Diğer only when none fits.
  describe('looks before overflow', () => {
    const look = () => document.querySelector('[role=tablist]')!.className
    it('stays normal when the tabs fit as they are', () => {
      layout({ width: 500 })
      render(ui())
      expect(look()).not.toContain('is-compact')
      expect(names()).toHaveLength(5)
    })
    it('goes compact (no Diğer) when only the compact look fits', () => {
      layout({ width: 420 }) // normal 500 > 420, compact 400 <= 420
      render(ui())
      expect(look()).toContain('is-compact')
      expect(look()).not.toContain('is-no-icons')
      expect(names()).toHaveLength(5)
      expect(document.querySelector('.rv-view-tabs-more')).toBeNull()
    })
    it('drops the icons (no Diğer) when only that look fits', () => {
      layout({ width: 320 }) // compact 400 > 320, no icons 300 <= 320
      render(ui())
      expect(look()).toContain('is-compact')
      expect(look()).toContain('is-no-icons')
      expect(names()).toHaveLength(5)
      expect(document.querySelector('.rv-view-tabs-more')).toBeNull()
    })
    it('uses Diğer for exactly the overflow, measured in the most compact look, when nothing fits', () => {
      layout({ width: 270 }) // 60 px tabs: four + Diğer = 300 > 270, three + Diğer = 240
      render(ui())
      expect(look()).toContain('is-no-icons')
      expect(names()).toEqual(['A3', 'B3', 'C3'])
      expect(document.querySelector('.rv-view-tabs-more')).not.toBeNull()
    })
    it('shows a tab\'s shorter label as the last look, before Diğer, only when a tab carries one', () => {
      layout({ width: 250 }) // no icons 300 > 250; shorter labels 250 <= 250
      const shortItems = items().map(item => item.value === 'c' ? { ...item, label: viewTabLabel('all', 'LONG', 'S') } : item)
      const view = render(<ViewTabsWithMore items={shortItems} value="a" onChange={() => undefined} ariaLabel="Kısa" />)
      expect(look()).toContain('is-short-labels')
      expect(document.querySelector('.rv-view-tabs-more')).toBeNull()
      expect(document.querySelectorAll('.rv-tab-short')).toHaveLength(1)
      view.rerender(ui())
      expect(look()).not.toContain('is-short-labels')
      expect(document.querySelector('.rv-view-tabs-more')).not.toBeNull()
    })
    it('goes back to the normal look when the row grows', () => {
      const row = { width: 320 }
      layout(row)
      render(ui())
      expect(look()).toContain('is-no-icons')
      row.width = 600
      act(() => { window.dispatchEvent(new Event('resize')) })
      expect(look()).not.toContain('is-compact')
    })
  })

  // Tabs always keep their own (natural) width, left-aligned, however wide the bar is.
  describe('natural widths', () => {
    const row = () => document.querySelector<HTMLElement>('[role=tablist]')!
    it('keeps every tab at its intrinsic width, left-aligned, in a very wide bar', () => {
      layout({ width: 1638 })
      render(ui('a', { a: 1000 })) // that tab is 130 px, the others 100
      expect(names()).toHaveLength(5)
      expect(document.querySelector('.rv-view-tabs-more')).toBeNull()
      expect(row().className).not.toMatch(/is-compact|is-no-icons|is-equal/)
      expect(row().getAttribute('style')).toBeNull()
      expect([...row().querySelectorAll<HTMLElement>(':scope > [role=tab]')].map(tab => tab.getBoundingClientRect().width)).toEqual([130, 100, 100, 100, 100])
      // No rule of the tab styles lets a tab grow or centres the row's content.
      const rules = [...tabStyles.matchAll(/([^{}]+)\{([^{}]*)\}/g)].filter(match => /rv-view-tabs/.test(match[1]) && !/rv-view-tabs-menu|ss-seg/.test(match[1]))
      for (const [, selector, body] of rules) { expect(body, selector).not.toMatch(/flex:\s*1|flex-grow:\s*[1-9]/); if (!selector.includes('>')) expect(body, selector).not.toMatch(/justify-content/) }
    })
    it('goes through the looks with natural widths when the normal look does not fit', () => {
      layout({ width: 420 })
      render(ui())
      expect(row().className).toContain('is-compact')
      expect(names()).toHaveLength(5)
    })
    it('keeps the selected tab when Diğer is needed', () => {
      layout({ width: 270 })
      render(ui('e'))
      expect(names()).toEqual(['A3', 'B3', 'E3'])
      expect(document.querySelector('.rv-view-tabs-more')).not.toBeNull()
    })
    // Reference (tab 100 / 80 / 60 px plus 10 px per extra count digit, Diğer as wide as a tab).
    function reference(width: number, counts: Record<string, number>) {
      const digits = (value: string) => String(counts[value] ?? 3).length
      const stageWidth = (value: string, stage: number) => [100, 80, 60][stage] + (digits(value) - 1) * 10
      const keys = ['a', 'b', 'c', 'd', 'e']
      for (let stage = 0; stage < 3; stage += 1) if (keys.reduce((sum, key) => sum + stageWidth(key, stage), 0) <= width) return { stage, shown: 5 }
      let shown = 1
      for (let count = 4; count >= 1; count -= 1) if (keys.slice(0, count).reduce((sum, key) => sum + stageWidth(key, 2), 0) + 60 <= width) { shown = count; break }
      return { stage: 2, shown }
    }
    it('moves a tab under Diğer or tightens the look only when the natural widths need it', () => {
      for (const counts of [{}, { a: 1000 }, { c: 99, e: 1000 }, { b: 12345 }] as Record<string, number>[]) {
        for (let width = 180; width <= 800; width += 20) {
          cleanup(); vi.restoreAllMocks()
          layout({ width })
          render(ui('a', counts))
          const expected = reference(width, counts)
          const className = row().className
          const stage = className.includes('is-no-icons') ? 2 : className.includes('is-compact') ? 1 : 0
          const message = `${JSON.stringify(counts)} at ${width}`
          expect(stage, message).toBe(expected.stage)
          expect(names().length, message).toBe(expected.shown)
        }
      }
    })
  })

  // The selected tab differs by colour, weight (its width is reserved by the data-text ghost) and underline, never by size.
  it('declares no font-size for the active tab in the tab styles', () => {
    const css = tabStyles
    const rules = [...css.matchAll(/([^{}]+)\{([^{}]*)\}/g)].filter(match => /is-active|aria-selected/.test(match[1]) && !/rv-view-tabs-menu/.test(match[1]))
    expect(rules.length).toBeGreaterThan(0)
    for (const [, selector, body] of rules) expect(body, selector).not.toMatch(/font-size/)
  })
})
