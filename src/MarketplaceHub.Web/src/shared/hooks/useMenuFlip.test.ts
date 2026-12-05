import { describe, expect, it } from 'vitest'
import { placeMenu } from './useMenuFlip'

// A desktop window of 800 px, or a phone of 874 px whose bottom dock starts at 800 px.
const open = { top: 16, bottom: 800, under: Infinity, spare: 2000, sticky: 0 }

describe('placeMenu', () => {
  it('opens under its trigger when it fits, above when only that side holds it', () => {
    expect(placeMenu({ top: 300, bottom: 336 }, 192, open, false)).toEqual({ up: false, maxHeight: null, scrollBy: 0 })
    expect(placeMenu({ top: 700, bottom: 736 }, 192, open, false)).toEqual({ up: true, maxHeight: null, scrollBy: 0 })
  })

  it('counts the room under the trigger to the dock, not to the window edge', () => {
    // 800 - 16 - 560 = 224 px under the trigger: a 240 px menu flips up although the 874 px window would have held it.
    expect(placeMenu({ top: 524, bottom: 560 }, 240, open, true).up).toBe(true)
  })

  it('keeps a menu inside the box that clips it: a phone scrolls the page instead of flipping it under the box edge', () => {
    // The questions inbox (overflow: hidden) starts at 601 px; its status trigger at 662-698 px. Above it there are 61 px
    // inside the inbox, under it 102 px to the dock: the 192 px list opens under it once the page scrolls 106 px.
    const inbox = { top: 601, bottom: 800, under: 1506, spare: 900, sticky: 56 }
    expect(placeMenu({ top: 662, bottom: 698 }, 192, inbox, true)).toEqual({ up: false, maxHeight: null, scrollBy: 106 })
  })

  it('cuts the height on the roomier side when the page cannot scroll far enough, and never scrolls on a desktop', () => {
    const stuck = { top: 601, bottom: 800, under: 1506, spare: 20, sticky: 56 }
    expect(placeMenu({ top: 662, bottom: 698 }, 192, stuck, true)).toEqual({ up: false, maxHeight: 160, scrollBy: 0 })
    expect(placeMenu({ top: 662, bottom: 698 }, 192, { ...stuck, spare: 900 }, false).scrollBy).toBe(0)
  })
})
