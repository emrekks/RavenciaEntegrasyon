import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { installKeyboardRoom } from './keyboard-room'

// A 402x874 phone; the keyboard takes 336 px, so what is seen ends at 538.
const SCREEN = 874
let phone = true
let view: EventTarget & { height: number; offsetTop: number; scale: number }
let uninstall = () => {}

const keyboard = (height: number, offsetTop = 0, type = 'resize') => {
  view.height = SCREEN - height; view.offsetTop = offsetTop
  view.dispatchEvent(new Event(type))
}

/** A fixed layer with a field: at the bottom edge with its own height, or held at the top of the screen. */
function layer(anchor: 'bottom' | 'top', height: number) {
  const box = document.createElement('div')
  box.style.position = 'fixed'
  box.innerHTML = '<input><footer><button>Gir</button></footer>'
  document.body.append(box)
  box.getBoundingClientRect = () => {
    const tall = Math.min(height, parseFloat(/[\d.]+/.exec(box.style.maxHeight)?.[0] ?? '') || Infinity)
    const bottom = anchor === 'top' ? tall : SCREEN - (parseFloat(box.style.bottom) || 0)
    return { top: bottom - tall, bottom, height: tall } as DOMRect
  }
  return { box, field: box.querySelector('input')! }
}

beforeEach(() => {
  phone = true
  view = Object.assign(new EventTarget(), { height: SCREEN, offsetTop: 0, scale: 1 })
  vi.stubGlobal('visualViewport', view)
  vi.stubGlobal('matchMedia', () => ({ matches: phone }))
  vi.spyOn(document.documentElement, 'clientHeight', 'get').mockReturnValue(SCREEN)
  uninstall = installKeyboardRoom()
})
afterEach(() => { uninstall(); document.body.innerHTML = ''; vi.unstubAllGlobals(); vi.restoreAllMocks() })

describe('room above the phone keyboard', () => {
  it('lifts the sheet of the focused field onto the keyboard and puts it back when the keyboard closes', () => {
    const { box, field } = layer('bottom', 400)
    box.style.maxHeight = '700px'
    field.focus()
    expect(box.style.bottom).toBe('')
    keyboard(336)
    expect(box.getBoundingClientRect().bottom).toBe(538)
    expect(box.style.maxHeight).toContain('482px')
    expect(box.style.getPropertyValue('--m-safe-bottom')).toBe('0px')
    field.blur()
    expect(box.getBoundingClientRect().bottom).toBe(538)
    keyboard(0)
    expect(box.style.cssText).toBe('position: fixed; max-height: 700px;')
  })

  it('follows the view as the browser moves it, without adding up', () => {
    const { box, field } = layer('bottom', 400)
    field.focus()
    keyboard(336)
    keyboard(336, 100, 'scroll')
    expect(box.getBoundingClientRect().bottom).toBe(638)
    keyboard(336, 0, 'scroll')
    expect(box.getBoundingClientRect().bottom).toBe(538)
  })

  it('shortens a window held at the top of the screen', () => {
    const { box, field } = layer('top', SCREEN)
    field.focus()
    keyboard(336)
    expect(box.getBoundingClientRect()).toMatchObject({ top: 0, bottom: 538 })
  })

  it('moves to the sheet that gets the focus next and gives the first one back', () => {
    const first = layer('bottom', 400), second = layer('bottom', 300)
    first.field.focus()
    keyboard(336)
    second.field.focus()
    expect(first.box.style.bottom).toBe('')
    expect(second.box.getBoundingClientRect().bottom).toBe(538)
  })

  it('leaves everything alone without a keyboard, on a wide screen, while zoomed in and for a field of the page', () => {
    const { box, field } = layer('bottom', 400)
    field.focus()
    keyboard(80)
    expect(box.style.bottom).toBe('')
    view.scale = 2
    keyboard(SCREEN / 2)
    expect(box.style.bottom).toBe('')
    view.scale = 1
    phone = false
    keyboard(336)
    expect(box.style.bottom).toBe('')
    phone = true
    const plain = document.createElement('input')
    document.body.append(plain)
    plain.focus()
    keyboard(336)
    expect(box.style.bottom).toBe('')
  })
})
