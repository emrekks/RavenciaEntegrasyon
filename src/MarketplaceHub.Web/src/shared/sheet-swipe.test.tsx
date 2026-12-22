import { act } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render } from '../test/render'
import { RrAnchor, RrFilterCard } from './ui/rr-components'
import { installSheetSwipeClose } from './sheet-swipe'

let uninstall = () => {}
let added: ReturnType<typeof vi.spyOn>
const frame = () => act(async () => { await vi.advanceTimersByTimeAsync(20) })
const touch = (target: Element, type: string, clientY: number) => {
  const event = Object.assign(new Event(type, { bubbles: true, cancelable: true }), { touches: type === 'touchend' ? [] : [{ clientY }] })
  act(() => { target.dispatchEvent(event) })
  return event
}
const blocking = (calls: unknown[][]) => calls.filter(([type, , options]) => type === 'touchmove' && !(options as AddEventListenerOptions | undefined)?.passive)

beforeEach(() => {
  vi.useFakeTimers()
  vi.stubGlobal('matchMedia', (query: string) => ({ matches: query.includes('max-width: 760px'), media: query, addEventListener() {}, removeEventListener() {} }))
  added = vi.spyOn(document, 'addEventListener')
  uninstall = installSheetSwipeClose()
})
afterEach(() => { uninstall(); cleanup(); vi.useRealTimers(); vi.unstubAllGlobals(); vi.restoreAllMocks() })

const filterCard = () => render(<RrFilterCard active={0}><div className="rr-filters"><p>Alanlar</p><button type="button">İç Düğme</button></div></RrFilterCard>).host
const menu = () => render(<RrAnchor trigger={(_open, toggle) => <button type="button" onClick={event => { event.stopPropagation(); toggle() }}>Aç</button>}>{() => <div className="rr-menu"><p>Kalem</p></div>}</RrAnchor>).host

describe('pulling a bottom sheet down', () => {
  it('leaves the page free to scroll: no blocking touchmove on the document, and none on a closed sheet', async () => {
    const host = filterCard()
    expect(blocking(added.mock.calls)).toEqual([])
    expect(touch(host.querySelector('p')!, 'touchmove', 40).defaultPrevented).toBe(false)
  })

  it('has the open sheet listening before its first touch, and no longer once it closed', async () => {
    const host = filterCard()
    const sheet = host.querySelector<HTMLElement>('.rr-filters')!
    const on = vi.spyOn(sheet, 'addEventListener')
    const off = vi.spyOn(sheet, 'removeEventListener')
    click(byText(host, 'button', 'Filtre'))
    await frame()
    expect(blocking(on.mock.calls)).toHaveLength(1)
    click(host.querySelector<HTMLElement>('.rr-fscrim')!)
    await frame()
    expect(off.mock.calls.filter(([type]) => type === 'touchmove')).toHaveLength(1)
  })

  for (const [name, open, selector] of [['the filter sheet', filterCard, '.rr-filters'], ['a menu whose button stops the click', menu, '.rr-menu']] as const) {
    it(`closes ${name} after a long pull and springs back after a short one`, async () => {
      const host = open()
      click(host.querySelector('button')!)
      await frame()
      const sheet = host.querySelector<HTMLElement>(selector)!
      const isOpen = () => Boolean(host.querySelector('.rr-fscrim, .rr-anchor-scrim'))
      const grip = sheet.querySelector('p')!
      touch(grip, 'touchstart', 10)
      expect(touch(grip, 'touchmove', 50).defaultPrevented).toBe(true)
      expect(sheet.style.transform).toBe('translateY(40px)')
      touch(grip, 'touchend', 50)
      expect(sheet.style.transform).toBe('')
      await act(async () => { await vi.advanceTimersByTimeAsync(300) })
      expect(isOpen()).toBe(true)

      touch(grip, 'touchstart', 10)
      touch(grip, 'touchmove', 90)
      touch(grip, 'touchend', 90)
      expect(sheet.style.transform).toBe('translateY(100%)')
      await act(async () => { await vi.advanceTimersByTimeAsync(300) })
      expect(isOpen()).toBe(false)
    })
  }

  it('lets the sheet’s own content scroll when the touch starts below the handle strip', async () => {
    const host = filterCard()
    click(byText(host, 'button', 'Filtre'))
    await frame()
    const field = host.querySelector('.rr-filters p')!
    touch(field, 'touchstart', 200)
    expect(touch(field, 'touchmove', 260).defaultPrevented).toBe(false)
  })
})
