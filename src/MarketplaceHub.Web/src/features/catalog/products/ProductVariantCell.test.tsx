import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { testVariant } from '../../../test/product'
import { installTouchTips } from '../../../shared/touch-tips'
import { ProductVariantCell } from './ProductVariantCell'
import { CLOSE_DELAY, closeVariantTip, openVariantTipAnchor } from './variant-tip'

// Owner, 16 Dec 2026: he counts the shelf with this window, so a press on a number marks it as counted.
// jsdom has no popover API: the tips carry a fake one (display: jsdom does not focus an element its own style sheet hides).
const shown = new WeakSet<Element>()
const originalMatches = Element.prototype.matches
const originalMatchMedia = window.matchMedia
let touch = false
let container: HTMLDivElement
let root: Root
let uninstall = () => {}
const rowClick = vi.fn()

// Bordo in L (3) and XL (0), Gri in L (12) only.
const stock = { 'bordo-l': 3, 'bordo-xl': 0, 'gri-l': 12 }
const variants = (onHand: Record<string, number> = stock) => Object.entries(onHand).map(([id, quantity]) => {
  const [color, size] = id === 'gri-l' ? ['Gri', 'L'] : ['Bordo', id === 'bordo-l' ? 'L' : 'XL']
  return testVariant({ id, sku: id, modelCode: 'MZ1', optionSignature: `Renk: ${color} | Beden: ${size}`, options: { Renk: color, Beden: size }, onHand: quantity })
})
const draw = (onHand?: Record<string, number>) => act(async () => {
  root.render(<table><tbody>
    <tr onClick={rowClick}><td><ProductVariantCell title="Kazak" productCount={2} variants={variants(onHand)} modelCode="MZ1" /></td></tr>
    <tr><td><ProductVariantCell title="Elbise" productCount={1} variants={variants()} modelCode="MZ2" /></td></tr>
  </tbody></table>)
})

beforeEach(async () => {
  vi.useFakeTimers()
  touch = false
  rowClick.mockClear()
  Element.prototype.matches = function (this: Element, selector: string): boolean { return selector === ':popover-open' ? shown.has(this) : originalMatches.call(this, selector) } as typeof Element.prototype.matches
  Object.assign(HTMLElement.prototype, { showPopover(this: HTMLElement) { shown.add(this); this.style.display = 'grid' }, hidePopover(this: HTMLElement) { shown.delete(this); this.style.display = '' } })
  window.matchMedia = (query: string) => ({ matches: query.includes('(hover: none)') ? touch : false, media: query,
    onchange: null, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined, dispatchEvent: () => false }) as MediaQueryList
  uninstall = installTouchTips()
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  await draw()
})
afterEach(async () => {
  closeVariantTip()
  await act(async () => root.unmount())
  uninstall()
  container.remove()
  vi.useRealTimers()
  Element.prototype.matches = originalMatches
  window.matchMedia = originalMatchMedia
  delete (HTMLElement.prototype as Partial<HTMLElement>).showPopover
  delete (HTMLElement.prototype as Partial<HTMLElement>).hidePopover
})

const cell = (row = 0) => container.querySelectorAll<HTMLElement>('.rr-varcell')[row]
const tip = (row = 0) => container.querySelectorAll<HTMLElement>('.rr-vtip')[row]
const number = (label: string) => [...tip().querySelectorAll<HTMLElement>('[role="button"]')].find(item => item.getAttribute('aria-label')!.startsWith(`${label},`))!
const counted = () => [...container.querySelectorAll('.rr-vt-n[aria-pressed="true"]')].map(item => item.getAttribute('aria-label'))
const rowButton = (colour: string) => [...tip().querySelectorAll<HTMLElement>('.rr-vt-r')].find(item => item.getAttribute('aria-label')!.startsWith(`${colour},`))!
const total = (colour: string) => rowButton(colour).closest('tr')!.querySelector<HTMLElement>('.rr-vt-tot')!
const isOpen = (row = 0) => shown.has(tip(row))
const fire = (target: EventTarget, event: Event) => act(async () => { target.dispatchEvent(event) })
const hover = (target: Element, on = true) => fire(target, new MouseEvent(on ? 'mouseover' : 'mouseout', { bubbles: true, relatedTarget: document.body }))
// A whole mouse press: down, then the click that follows it.
const press = async (target: Element) => { await fire(target, new MouseEvent('pointerdown', { bubbles: true })); await fire(target, new MouseEvent('click', { bubbles: true })) }
const key = (target: Element, name: string) => fire(target, new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true }))
const wait = (ms: number) => act(async () => { vi.advanceTimersByTime(ms) })

describe('counting stock in the variant window', () => {
  it('a press on a number marks it as counted, a second one takes the mark off; a size a colour does not have is no button', async () => {
    await press(cell())
    expect([...tip().querySelectorAll('.rr-vt-n')].map(item => item.getAttribute('aria-label'))).toEqual(['Bordo L, 3 adet', 'Bordo XL, 0 adet', 'Gri L, 12 adet'])
    expect(tip().querySelector('td.rr-none')!.textContent).toBe('—')
    await press(number('Bordo L'))
    await press(number('Bordo XL'))
    expect(counted()).toEqual(['Bordo L, 3 adet, sayıldı', 'Bordo XL, 0 adet, sayıldı'])
    expect(number('Bordo L').textContent).toBe('3')
    await press(number('Bordo L'))
    expect(counted()).toEqual(['Bordo XL, 0 adet, sayıldı'])
    // The press stayed in the window: it did not let go of the cell's pin and reached nothing around it.
    expect(isOpen()).toBe(true)
    expect(rowClick).toHaveBeenCalledTimes(1)
  })

  it('a mark in a window open under the pointer alone pins it as a click on the cell does', async () => {
    await hover(cell())
    expect(isOpen()).toBe(true)
    await hover(cell(), false)
    await hover(tip())
    await press(number('Gri L'))
    await hover(tip(), false)
    await wait(CLOSE_DELAY * 4)
    expect(isOpen()).toBe(true)
    // Another row's window neither takes over nor is drawn beside it.
    await hover(cell(1))
    expect(isOpen(1)).toBe(false)
    expect(cell(1).parentElement!.hasAttribute('data-vtip-shut')).toBe(true)
    expect(counted()).toEqual(['Gri L, 12 adet, sayıldı'])
  })

  it('a press outside, Esc, a second click on the cell and another row close it; opened again it is clean', async () => {
    for (const close of [() => press(document.body), () => key(document.body, 'Escape'), () => press(cell()), () => press(cell(1))]) {
      await press(cell())
      await press(number('Bordo L'))
      expect(counted()).toHaveLength(1)
      await close()
      expect(isOpen()).toBe(false)
      expect(counted()).toEqual([])
      if (isOpen(1)) await press(cell(1))
    }
  })

  it('a refresh of the list keeps the window open and the marks on their variants', async () => {
    await press(cell())
    await press(number('Bordo L'))
    await draw({ 'gri-l': 11, 'bordo-xl': 1, 'bordo-l': 2 })
    expect(isOpen()).toBe(true)
    expect(counted()).toEqual(['Bordo L, 2 adet, sayıldı'])
  })

  it('with a mark the window stays when the browser loses the focus, is resized or its row scrolls away; without one it closes as before', async () => {
    await press(cell())
    await fire(window, new Event('blur'))
    expect(isOpen()).toBe(false)
    await press(cell())
    await press(number('Bordo L'))
    cell().parentElement!.getBoundingClientRect = () => ({ top: -400, bottom: -370, left: 10, right: 90, width: 80, height: 30, x: 10, y: -400, toJSON: () => ({}) })
    for (const event of ['blur', 'resize']) await fire(window, new Event(event))
    await fire(document.body, new Event('scroll'))
    expect(isOpen()).toBe(true)
    expect(counted()).toHaveLength(1)
    // Its row is above the window: the table keeps to the window's edge.
    expect(tip().style.top).toBe('8px')
    // Unmarked again, a scroll that takes the row away closes it.
    await press(number('Bordo L'))
    await fire(document.body, new Event('scroll'))
    expect(isOpen()).toBe(false)
  })

  it('a press on a scrollbar is no press on an empty place: the marks stay', async () => {
    await press(cell())
    await press(number('Bordo L'))
    const page = document.documentElement
    const sizes = { scrollHeight: 2000, clientHeight: 700, clientWidth: 1000 }
    for (const [name, value] of Object.entries(sizes)) Object.defineProperty(page, name, { configurable: true, value })
    try {
      await fire(page, new MouseEvent('pointerdown', { bubbles: true, clientX: 1005, clientY: 300 }))
      expect(counted()).toHaveLength(1)
      await fire(page, new MouseEvent('pointerdown', { bubbles: true, clientX: 500, clientY: 300 }))
      expect(isOpen()).toBe(false)
    } finally { for (const name of Object.keys(sizes)) delete (page as unknown as Record<string, unknown>)[name] }
  })

  it('works from the keyboard: Enter and Space mark, the arrows move between the numbers, Esc gives the focus back to the cell', async () => {
    await key(cell(), 'Enter')
    expect(isOpen()).toBe(true)
    const first = tip().querySelector<HTMLElement>('[role="button"][tabindex="0"]')!
    expect(first.getAttribute('aria-label')).toBe('Bordo L, 3 adet')
    expect(tip().querySelectorAll('[tabindex="0"]')).toHaveLength(1)
    await act(async () => first.focus())
    expect(isOpen()).toBe(true)
    await key(first, ' ')
    await key(first, 'ArrowRight')
    expect(document.activeElement).toBe(number('Bordo XL'))
    await key(number('Bordo XL'), 'Enter')
    // Gri has no XL: down stays, then left and down reach Gri L.
    await key(number('Bordo XL'), 'ArrowDown')
    expect(document.activeElement).toBe(number('Bordo XL'))
    await key(number('Bordo XL'), 'ArrowLeft')
    await key(number('Bordo L'), 'ArrowDown')
    expect(document.activeElement).toBe(number('Gri L'))
    expect(counted()).toHaveLength(2)
    expect(tip().getAttribute('role')).toBe('group')
    await key(number('Gri L'), 'Escape')
    expect(isOpen()).toBe(false)
    expect(document.activeElement).toBe(cell())
  })

  it('a press on a number does nothing but mark: the cell\'s own button is beside the window, not around it', async () => {
    await press(cell())
    expect(openVariantTipAnchor()).not.toBeNull()
    expect(number('Bordo L').closest('[role="button"]')).toBe(number('Bordo L'))
    expect(number('Bordo L').parentElement!.closest('[role="button"]')).toBeNull()
  })

  it('on a touch screen a tap on a number marks it, a page scroll leaves the marks, a tap elsewhere closes and clears', async () => {
    touch = true
    const tap = async (target: Element) => {
      for (const type of ['pointerdown', 'pointerup']) {
        const event = new MouseEvent(type, { bubbles: true, clientX: 50, clientY: 50 })
        Object.defineProperties(event, { pointerType: { value: 'touch' }, pointerId: { value: 1 } })
        await fire(target, event)
      }
      await fire(target, new MouseEvent('click', { bubbles: true }))
    }
    const host = cell().parentElement!
    await tap(cell())
    expect(host.hasAttribute('data-touch-tip-open')).toBe(true)
    await tap(number('Bordo L'))
    expect(counted()).toEqual(['Bordo L, 3 adet, sayıldı'])
    expect(host.hasAttribute('data-touch-tip-open')).toBe(true)
    await fire(document.body, new Event('scroll'))
    await fire(window, new Event('resize'))
    expect(host.hasAttribute('data-touch-tip-open')).toBe(true)
    await tap(document.body)
    expect(host.hasAttribute('data-touch-tip-open')).toBe(false)
    expect(counted()).toEqual([])
    await tap(cell())
    expect(counted()).toEqual([])
    await fire(document.body, new Event('scroll'))
    expect(host.hasAttribute('data-touch-tip-open')).toBe(false)
  })

  it('a last column "Top." (read and shown whole as "Toplam") adds up each colour\'s quantities; a size the colour lacks counts as nothing; no bottom row', async () => {
    await press(cell())
    expect([...tip().querySelectorAll('thead th')].map(item => item.textContent)).toEqual(['', 'L', 'XL', 'Top.'])
    const head = tip().querySelector('thead th:last-child')!
    expect([head.getAttribute('aria-label'), head.getAttribute('title')]).toEqual(['Toplam', 'Toplam'])
    // The figures share one width, the widest total's, so their digits stand under each other: 3 and 12 take two places.
    expect(tip().querySelector<HTMLElement>('.rr-vtab')!.style.getPropertyValue('--vt-digits')).toBe('2')
    expect(total('Bordo').textContent).toBe('3')
    expect(total('Gri').textContent).toBe('12')
    expect(total('Gri').closest('tr')!.cells).toHaveLength(4)
    expect(tip().querySelectorAll('tfoot')).toHaveLength(0)
    expect(tip().querySelectorAll('.rr-vtab > tbody > tr')).toHaveLength(2)
    expect(total('Bordo').closest('td')!.className).not.toContain('rr-low')
    await draw({ 'bordo-l': 0, 'bordo-xl': 0, 'gri-l': 12 })
    expect(total('Bordo').textContent).toBe('0')
    expect(total('Bordo').closest('td')!.className).toContain('rr-empty')
  })

  // Owner, 16 Dec 2026: the browser's own box with "Bordo" opened over the row below while the pointer rested on the name.
  it('a colour name carries a tooltip only while it is cut short', async () => {
    await press(cell())
    const heads = [...tip().querySelectorAll<HTMLElement>('.rr-vtab > tbody th')]
    expect(heads.map(item => item.hasAttribute('title'))).toEqual([false, false])
    await hover(rowButton('Bordo'))
    expect(heads[0].hasAttribute('title')).toBe(false)
    const widths = (scroll: number) => { for (const [name, value] of [['scrollWidth', scroll], ['clientWidth', 100]] as const) Object.defineProperty(rowButton('Bordo'), name, { configurable: true, value }) }
    widths(180)
    await hover(rowButton('Bordo'), false)
    await hover(rowButton('Bordo'))
    expect(heads[0].getAttribute('title')).toBe('Bordo')
    widths(100)
    await hover(rowButton('Bordo'), false)
    await hover(rowButton('Bordo'))
    expect(heads[0].hasAttribute('title')).toBe(false)
  })

  it('a press on the colour name or on the total marks the whole row; a second press takes the whole row off', async () => {
    await press(cell())
    await press(rowButton('Bordo'))
    expect(counted()).toEqual(['Bordo L, 3 adet, sayıldı', 'Bordo XL, 0 adet, sayıldı'])
    expect(rowButton('Bordo').getAttribute('aria-pressed')).toBe('true')
    expect(rowButton('Gri').getAttribute('aria-pressed')).toBe('false')
    expect(isOpen()).toBe(true)
    await press(total('Bordo'))
    expect(counted()).toEqual([])
    expect(rowButton('Bordo').getAttribute('aria-pressed')).toBe('false')
    await press(total('Gri'))
    expect(counted()).toEqual(['Gri L, 12 adet, sayıldı'])
    // None of these presses reached the list row around the cell, apart from the one that opened the window.
    expect(rowClick).toHaveBeenCalledTimes(1)
  })

  it('a row with some marks becomes fully marked; a number pressed inside a marked row turns the name to mixed', async () => {
    await press(cell())
    await press(number('Bordo L'))
    expect(rowButton('Bordo').getAttribute('aria-pressed')).toBe('mixed')
    expect(counted()).toEqual(['Bordo L, 3 adet, sayıldı'])
    await press(rowButton('Bordo'))
    expect(counted()).toEqual(['Bordo L, 3 adet, sayıldı', 'Bordo XL, 0 adet, sayıldı'])
    expect(rowButton('Bordo').getAttribute('aria-pressed')).toBe('true')
    await press(number('Bordo XL'))
    expect(counted()).toEqual(['Bordo L, 3 adet, sayıldı'])
    expect(rowButton('Bordo').getAttribute('aria-pressed')).toBe('mixed')
    expect(total('Bordo').getAttribute('data-counted')).toBe('mixed')
    await press(number('Bordo XL'))
    expect(total('Bordo').getAttribute('data-counted')).toBe('true')
  })

  it('the name and the total are one control: one button, the total is hidden from a screen reader and its sum is in the label', async () => {
    await press(cell())
    expect(rowButton('Bordo').getAttribute('aria-label')).toBe('Bordo, toplam 3 adet, satırı sayıldı işaretle')
    expect(rowButton('Gri').getAttribute('role')).toBe('button')
    expect(total('Bordo').getAttribute('role')).toBeNull()
    expect(total('Bordo').getAttribute('tabindex')).toBeNull()
    expect(total('Bordo').getAttribute('aria-hidden')).toBe('true')
    expect(tip().querySelectorAll('[tabindex="0"]')).toHaveLength(1)
    await press(rowButton('Bordo'))
    expect(rowButton('Bordo').getAttribute('aria-label')).toBe('Bordo, toplam 3 adet, sayıldı, işareti kaldır')
  })

  it('works from the keyboard: the arrows reach the name from the numbers and back, Enter and Space toggle the row', async () => {
    await key(cell(), 'Enter')
    const first = number('Bordo L')
    await act(async () => first.focus())
    await key(first, 'ArrowLeft')
    expect(document.activeElement).toBe(rowButton('Bordo'))
    await key(rowButton('Bordo'), 'Enter')
    expect(counted()).toHaveLength(2)
    await key(rowButton('Bordo'), ' ')
    expect(counted()).toHaveLength(0)
    await key(rowButton('Bordo'), 'ArrowDown')
    expect(document.activeElement).toBe(rowButton('Gri'))
    await key(rowButton('Gri'), 'ArrowRight')
    expect(document.activeElement).toBe(number('Gri L'))
  })

  it('row marks keep the window open like a number mark, closing clears them, and a refresh keeps them by variant id', async () => {
    await hover(cell())
    await hover(cell(), false)
    await hover(tip())
    await press(rowButton('Bordo'))
    await hover(tip(), false)
    await wait(CLOSE_DELAY * 4)
    expect(isOpen()).toBe(true)
    expect(tip().hasAttribute('data-tip-held')).toBe(true)
    await draw({ 'gri-l': 11, 'bordo-xl': 1, 'bordo-l': 2 })
    expect(counted()).toEqual(['Bordo L, 2 adet, sayıldı', 'Bordo XL, 1 adet, sayıldı'])
    expect(total('Bordo').textContent).toBe('3')
    await key(document.body, 'Escape')
    expect(isOpen()).toBe(false)
    expect(counted()).toEqual([])
    expect(tip().hasAttribute('data-tip-held')).toBe(false)
    await press(cell())
    expect(rowButton('Bordo').getAttribute('aria-pressed')).toBe('false')
  })
})
