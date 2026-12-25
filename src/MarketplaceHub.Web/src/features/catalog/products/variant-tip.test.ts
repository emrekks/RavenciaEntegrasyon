import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { closeVariantTip, keepVariantTip, openVariantTipAnchor, toggleVariantTip, variantCellActivate } from './variant-tip'

// jsdom has no popover API and no :focus-visible: the tips carry a fake one, and the focus-visible state is set by hand.
const shown = new WeakSet<Element>()
const focusVisible = new WeakSet<Element>()
const originalMatches = Element.prototype.matches
const originalMatchMedia = window.matchMedia
let touch = false

function row() {
  const td = document.createElement('td')
  td.innerHTML = '<span class="rr-vhover"><span class="rr-varcell" role="button" tabindex="0">3 seçenek</span><span class="rr-tip rr-vtip"><table><tbody><tr><td>S</td></tr></tbody></table></span></span>'
  document.body.append(td)
  const anchor = td.querySelector<HTMLElement>('.rr-vhover')!
  return { anchor, button: anchor.querySelector<HTMLElement>('.rr-varcell')!, tip: anchor.querySelector<HTMLElement>('.rr-vtip')!, isOpen: () => shown.has(anchor.querySelector('.rr-vtip')!) }
}

beforeEach(() => {
  vi.useFakeTimers()
  touch = false
  Element.prototype.matches = function (this: Element, selector: string): boolean {
    if (selector === ':popover-open') return shown.has(this)
    if (selector === ':focus-visible') return focusVisible.has(this)
    return originalMatches.call(this, selector)
  } as typeof Element.prototype.matches
  Object.assign(HTMLElement.prototype, {
    showPopover(this: HTMLElement) { shown.add(this) },
    hidePopover(this: HTMLElement) { shown.delete(this) }
  })
  window.matchMedia = (query: string) => (
    {
      matches: query === '(hover: none)' ? touch : false,
      media: query,
      onchange: null,
      addListener: () => undefined,
      removeListener: () => undefined,
      addEventListener: () => undefined,
      removeEventListener: () => undefined,
      dispatchEvent: () => false
    }
  ) as MediaQueryList
})

afterEach(() => {
  closeVariantTip()
  vi.useRealTimers()
  document.body.innerHTML = ''
  Element.prototype.matches = originalMatches
  window.matchMedia = originalMatchMedia
  delete (HTMLElement.prototype as Partial<HTMLElement>).showPopover
  delete (HTMLElement.prototype as Partial<HTMLElement>).hidePopover
})

describe('variant stock table open and close', () => {
  it('opens on a click and closes on a second click on the cell, with aria-expanded', () => {
    const a = row()
    variantCellActivate(a.button)
    expect(a.isOpen()).toBe(true)
    expect(a.button.getAttribute('aria-expanded')).toBe('true')
    variantCellActivate(a.button)
    expect(a.isOpen()).toBe(false)
    expect(a.button.getAttribute('aria-expanded')).toBe('false')
  })

  it('does not open or close on the pointer or the keyboard focus', () => {
    const a = row()
    a.button.dispatchEvent(new MouseEvent('mouseover', { bubbles: true }))
    focusVisible.add(a.button)
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Tab' }))
    a.button.dispatchEvent(new FocusEvent('focusin', { bubbles: true }))
    expect(a.isOpen()).toBe(false)
    variantCellActivate(a.button)
    a.button.dispatchEvent(new MouseEvent('mouseout', { bubbles: true }))
    a.button.dispatchEvent(new FocusEvent('focusout', { bubbles: true }))
    vi.advanceTimersByTime(5000)
    expect(a.isOpen()).toBe(true)
  })

  it('keeps one table open: another row\'s click closes the first at once', () => {
    const a = row(), b = row()
    variantCellActivate(a.button)
    variantCellActivate(b.button)
    expect(a.isOpen()).toBe(false)
    expect(b.isOpen()).toBe(true)
    expect(openVariantTipAnchor()).toBe(b.anchor)
  })

  it('closes on Esc, a press outside, a resize and the window losing focus', () => {
    const a = row()
    const events: Array<() => void> = [
      () => document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' })),
      () => document.body.dispatchEvent(new MouseEvent('pointerdown', { bubbles: true })),
      () => window.dispatchEvent(new Event('resize')),
      () => window.dispatchEvent(new Event('blur'))
    ]
    for (const fire of events) {
      toggleVariantTip(a.anchor)
      expect(a.isOpen()).toBe(true)
      fire()
      expect(a.isOpen()).toBe(false)
      expect(a.button.getAttribute('aria-expanded')).toBe('false')
    }
  })

  it('stays open on a scroll inside the table and a press on its own cell, and follows its row on a scroll elsewhere', () => {
    const a = row()
    toggleVariantTip(a.anchor)
    a.tip.dispatchEvent(new Event('scroll'))
    a.anchor.dispatchEvent(new MouseEvent('pointerdown', { bubbles: true }))
    expect(a.isOpen()).toBe(true)
    // jsdom lays nothing out: a row with no box counts as out of the window and closes it
    document.body.dispatchEvent(new Event('scroll'))
    expect(a.isOpen()).toBe(false)
  })

  it('a press on the table itself keeps it open (text inside can be selected)', () => {
    const a = row()
    toggleVariantTip(a.anchor)
    a.tip.dispatchEvent(new MouseEvent('pointerdown', { bubbles: true }))
    expect(a.isOpen()).toBe(true)
  })

  it('is shown again when a refresh moved its row in the list (a moved element leaves the top layer)', () => {
    const a = row()
    toggleVariantTip(a.anchor)
    keepVariantTip()
    expect(a.isOpen()).toBe(true)
    shown.delete(a.tip)
    keepVariantTip()
    expect(a.isOpen()).toBe(true)
    closeVariantTip()
    keepVariantTip()
    expect(a.isOpen()).toBe(false)
  })

  it('leaves touch screens to touch-tips (tap to toggle)', () => {
    touch = true
    const a = row()
    variantCellActivate(a.button)
    expect(a.isOpen()).toBe(false)
  })
})

describe('variant stock table height', () => {
  const content = (tip: HTMLElement, scrollHeight: number) => {
    Object.defineProperty(tip, 'scrollHeight', { configurable: true, value: scrollHeight })
    Object.assign(tip.style, { boxSizing: 'border-box', borderTop: '1px solid red', borderBottom: '1px solid red' })
  }
  it('adds the borders to the content height so a table that fits has no inner scroll', () => {
    const a = row()
    content(a.tip, 200)
    toggleVariantTip(a.anchor)
    expect(a.tip.style.maxHeight).toBe('202px')
  })
  it('cuts a long table at 360 px, or near the window height when the window is lower', () => {
    const a = row()
    content(a.tip, 5000)
    toggleVariantTip(a.anchor)
    expect(a.tip.style.maxHeight).toBe(`${Math.min(360, window.innerHeight - 16)}px`)
  })
  it('never opens over the bar pinned to the top: without room above it, it opens below', () => {
    const bar = document.createElement('div')
    bar.className = 'rv-topbar'
    bar.style.position = 'fixed'
    bar.getBoundingClientRect = () => ({ top: 0, bottom: 64, height: 64, left: 0, right: 1000, width: 1000, x: 0, y: 0, toJSON: () => ({}) })
    document.body.append(bar)
    const height = window.innerHeight
    Object.defineProperty(window, 'innerHeight', { configurable: true, value: 400 })
    try {
      // Above its row there are 186 px to the window's top, but only 124 to the bar; below 150.
      const a = row()
      a.anchor.getBoundingClientRect = () => ({ top: 200, bottom: 236, height: 36, left: 40, right: 120, width: 80, x: 40, y: 200, toJSON: () => ({}) })
      Object.defineProperty(a.tip, 'scrollHeight', { configurable: true, value: 260 })
      toggleVariantTip(a.anchor)
      expect(a.anchor.hasAttribute('data-up')).toBe(false)
      expect(parseFloat(a.tip.style.top)).toBeGreaterThanOrEqual(70)
    } finally {
      Object.defineProperty(window, 'innerHeight', { configurable: true, value: height })
    }
  })

  it('keeps the 96 px minimum', () => {
    const a = row()
    content(a.tip, 40)
    toggleVariantTip(a.anchor)
    expect(a.tip.style.maxHeight).toBe('96px')
  })
})
