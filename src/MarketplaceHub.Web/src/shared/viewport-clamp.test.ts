import { afterEach, describe, expect, it } from 'vitest'
import { clampIntoViewport, unclampViewport, viewportBottomEdge } from './viewport-clamp'

function menu({ left, width, cssLeft = '6px', cssRight = 'auto' }: { left: number; width: number; cssLeft?: string; cssRight?: string }) {
  // The menu's own offsets come from a stylesheet, as in the app; the clamp writes inline ones over them.
  const sheet = document.createElement('style')
  sheet.textContent = `.menu { position: absolute; left: ${cssLeft}; right: ${cssRight}; }`
  const element = document.createElement('div')
  element.className = 'menu'
  document.body.append(sheet, element)
  Object.defineProperty(element, 'offsetParent', { configurable: true, get: () => null })
  Object.defineProperty(element, 'offsetLeft', { configurable: true, get: () => left })
  Object.defineProperty(element, 'offsetWidth', { configurable: true, get: () => width })
  Object.defineProperty(element, 'offsetHeight', { configurable: true, get: () => 40 })
  return element
}

describe('clampIntoViewport', () => {
  const view = 402
  Object.defineProperty(document.documentElement, 'clientWidth', { configurable: true, get: () => view })
  afterEach(() => { document.body.innerHTML = '' })

  it('leaves a menu that fits where it is', () => {
    const element = menu({ left: 36, width: 200 })
    clampIntoViewport(element)
    expect(element.style.left).toBe('')
    expect(element.dataset.viewportClamp).toBeUndefined()
  })

  it('moves a menu that runs past the right edge back inside, 12 px from it', () => {
    const element = menu({ left: 271, width: 200 })
    clampIntoViewport(element)
    // 271 + 200 = 471; the right edge may reach 402 - 12 = 390, so it moves 81 px left.
    expect(element.style.left).toBe('-75px')
    unclampViewport(element)
    expect(element.style.left).toBe('')
    expect(getComputedStyle(element).left).toBe('6px')
  })

  it('moves a menu that starts left of the window to the right, and moves both offsets when both are set', () => {
    const element = menu({ left: -40, width: 200, cssLeft: '-20px', cssRight: '10px' })
    clampIntoViewport(element)
    expect(element.style.left).toBe('32px')
    expect(element.style.right).toBe('-42px')
  })
})

describe('viewportBottomEdge', () => {
  const rect = (top: number, height: number) => () => ({ top, bottom: top + height, left: 35, right: 367, width: 332, height, x: 35, y: top, toJSON: () => ({}) }) as DOMRect
  afterEach(() => { document.body.innerHTML = '' })
  it('is the window height without a dock (tablets and desktops)', () => {
    expect(viewportBottomEdge()).toBe(window.innerHeight)
  })
  it('is the top of a shown dock, and the window height while the dock steps aside for a layer', () => {
    document.body.innerHTML = '<div class="rv-dock-layer"><nav class="rv-dock"></nav></div>'
    const layer = document.querySelector<HTMLElement>('.rv-dock-layer')!
    document.querySelector<HTMLElement>('.rv-dock')!.getBoundingClientRect = rect(window.innerHeight - 74, 62)
    expect(viewportBottomEdge()).toBe(window.innerHeight - 74)
    layer.setAttribute('inert', '')
    layer.style.visibility = 'hidden'
    expect(viewportBottomEdge()).toBe(window.innerHeight)
  })
})
