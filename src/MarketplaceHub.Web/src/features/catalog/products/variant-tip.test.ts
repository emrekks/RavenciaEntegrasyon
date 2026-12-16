import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { CLOSE_DELAY, SHUT_ATTR, closeVariantTip, keepVariantTip, openVariantTipAnchor, toggleVariantTipPin, variantTipBlur, variantTipFocus, variantTipPointerEnter, variantTipPointerLeave } from './variant-tip'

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
  it('opens on hover and closes a moment after the pointer leaves', () => {
    const a = row()
    variantTipPointerEnter(a.anchor)
    expect(a.isOpen()).toBe(true)
    variantTipPointerLeave(a.anchor)
    expect(a.isOpen()).toBe(true)
    vi.advanceTimersByTime(CLOSE_DELAY)
    expect(a.isOpen()).toBe(false)
  })

  it('stays open while the pointer moves from "N seçenek" onto the table, and closes when it leaves both', () => {
    const a = row()
    variantTipPointerEnter(a.anchor)
    variantTipPointerLeave(a.anchor)
    vi.advanceTimersByTime(CLOSE_DELAY / 2)
    variantTipPointerEnter(a.anchor)
    vi.advanceTimersByTime(CLOSE_DELAY * 2)
    expect(a.isOpen()).toBe(true)
    variantTipPointerLeave(a.anchor)
    vi.advanceTimersByTime(CLOSE_DELAY)
    expect(a.isOpen()).toBe(false)
  })

  it('keeps one table open: another row closes the first at once', () => {
    const a = row(), b = row()
    variantTipPointerEnter(a.anchor)
    variantTipPointerEnter(b.anchor)
    expect(a.isOpen()).toBe(false)
    expect(b.isOpen()).toBe(true)
    expect(openVariantTipAnchor()).toBe(b.anchor)
  })

  it('does not open on a focus that is not Tab (a dialog giving focus back, the window coming to the front)', () => {
    const a = row()
    focusVisible.add(a.button)
    variantTipFocus(a.anchor)
    expect(a.isOpen()).toBe(false)
  })

  it('opens on Tab focus and closes on blur', () => {
    const a = row()
    focusVisible.add(a.button)
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Tab' }))
    variantTipFocus(a.anchor)
    expect(a.isOpen()).toBe(true)
    focusVisible.delete(a.button)
    variantTipBlur(a.anchor)
    expect(a.isOpen()).toBe(false)
  })

  it('closes on Esc, a scroll, a press outside, a resize and the window losing focus, and hides the :hover copy', () => {
    const a = row()
    const events: Array<() => void> = [
      () => document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' })),
      () => document.body.dispatchEvent(new Event('scroll')),
      () => document.body.dispatchEvent(new MouseEvent('pointerdown', { bubbles: true })),
      () => window.dispatchEvent(new Event('resize')),
      () => window.dispatchEvent(new Event('blur'))
    ]
    for (const fire of events) {
      variantTipPointerEnter(a.anchor)
      expect(a.isOpen()).toBe(true)
      expect(a.anchor.hasAttribute(SHUT_ATTR)).toBe(false)
      fire()
      expect(a.isOpen()).toBe(false)
      expect(a.anchor.hasAttribute(SHUT_ATTR)).toBe(true)
    }
  })

  it('stays open on a scroll inside the table and a press on its own cell', () => {
    const a = row()
    variantTipPointerEnter(a.anchor)
    a.tip.dispatchEvent(new Event('scroll'))
    a.anchor.dispatchEvent(new MouseEvent('pointerdown', { bubbles: true }))
    expect(a.isOpen()).toBe(true)
  })

  it('a click pins the table: the pointer leaving or the focus going does not close it, and aria-expanded says so', () => {
    const a = row()
    variantTipPointerEnter(a.anchor)
    toggleVariantTipPin(a.anchor)
    expect(a.button.getAttribute('aria-expanded')).toBe('true')
    variantTipPointerLeave(a.anchor)
    variantTipBlur(a.anchor)
    vi.advanceTimersByTime(CLOSE_DELAY * 4)
    expect(a.isOpen()).toBe(true)
    // text inside can be selected: a press on the table itself keeps it
    a.tip.dispatchEvent(new MouseEvent('pointerdown', { bubbles: true }))
    expect(a.isOpen()).toBe(true)
  })

  it('a press outside, Esc or a second click on the cell closes a pinned table', () => {
    const a = row()
    for (const close of [
      () => document.body.dispatchEvent(new MouseEvent('pointerdown', { bubbles: true })),
      () => document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' })),
      () => toggleVariantTipPin(a.anchor)
    ]) {
      toggleVariantTipPin(a.anchor)
      expect(a.isOpen()).toBe(true)
      close()
      expect(a.isOpen()).toBe(false)
      expect(a.button.getAttribute('aria-expanded')).toBe('false')
    }
  })

  it('pins one row at a time: a pointer passing another row does not take the pin, a click on it moves it', () => {
    const a = row(), b = row()
    toggleVariantTipPin(a.anchor)
    variantTipPointerEnter(b.anchor)
    expect(a.isOpen()).toBe(true)
    expect(b.isOpen()).toBe(false)
    toggleVariantTipPin(b.anchor)
    expect(a.isOpen()).toBe(false)
    expect(b.isOpen()).toBe(true)
    variantTipPointerLeave(b.anchor)
    vi.advanceTimersByTime(CLOSE_DELAY * 4)
    expect(b.isOpen()).toBe(true)
  })

  it('is shown again when a refresh moved its row in the list (a moved element leaves the top layer)', () => {
    const a = row()
    toggleVariantTipPin(a.anchor)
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
    variantTipPointerEnter(a.anchor)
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
    variantTipPointerEnter(a.anchor)
    expect(a.tip.style.maxHeight).toBe('202px')
  })
  it('still cuts a table taller than the window, near the window height', () => {
    const a = row()
    content(a.tip, 5000)
    variantTipPointerEnter(a.anchor)
    expect(a.tip.style.maxHeight).toBe(`${window.innerHeight - 16}px`)
  })
  it('keeps the 96 px minimum', () => {
    const a = row()
    content(a.tip, 40)
    variantTipPointerEnter(a.anchor)
    expect(a.tip.style.maxHeight).toBe('96px')
  })
})
