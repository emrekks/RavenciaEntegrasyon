import { act } from 'react'
import { MemoryRouter, useLocation } from 'react-router'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render } from '../test/render'
import { BottomDock } from './BottomDock'

// Tapping the dock slot of the page that is already open scrolls that page to its top (owner, 12 Dec 2026); it never navigates.
let where = ''
function Where() { const location = useLocation(); where = location.pathname + location.search; return null }
const mount = (path: string) => render(<MemoryRouter initialEntries={[path]}><Where />
  <BottomDock menuOpen={false} menuCount={0} slotCounts={{}} taskActive={false} hasInfo={false} setActionsEl={() => undefined} setStripEl={() => undefined} menuSlotRef={{ current: null }} onToggleMenu={() => undefined} onNavigate={() => undefined} />
  <div className="app-shell"><main><div className="rv-page"><div id="list" style={{ overflowY: 'auto' }} /></div></main></div></MemoryRouter>)
const slot = (label: string) => document.querySelector<HTMLElement>(`.rv-dock-slot[aria-label^="${label}"]`)!
const click = (element: Element) => act(() => { (element as HTMLElement).click() })
const reduced = (on: boolean) => { window.matchMedia = ((query: string) => ({ matches: on && query.includes('reduce'), media: query, addEventListener: () => undefined, removeEventListener: () => undefined, addListener: () => undefined, removeListener: () => undefined })) as unknown as typeof window.matchMedia }

afterEach(() => { cleanup(); vi.restoreAllMocks() })

describe('dock slot of the open page', () => {
  it('scrolls the window and the scrolled list up smoothly and does not navigate', () => {
    reduced(false)
    const win = vi.spyOn(window, 'scrollTo').mockImplementation(() => undefined)
    mount('/orders?tab=open')
    const list = document.getElementById('list')!
    Object.defineProperty(list, 'scrollTop', { value: 300, configurable: true })
    const listScroll = vi.fn()
    list.scrollTo = listScroll as unknown as typeof list.scrollTo
    click(slot('Siparişler'))
    expect(win).toHaveBeenCalledWith(expect.objectContaining({ top: 0, behavior: 'smooth' }))
    expect(listScroll).toHaveBeenCalledWith(expect.objectContaining({ top: 0, behavior: 'smooth' }))
    expect(where).toBe('/orders?tab=open')
  })
  it('jumps at once under reduced motion', () => {
    reduced(true)
    const win = vi.spyOn(window, 'scrollTo').mockImplementation(() => undefined)
    mount('/products')
    click(slot('Ürünler'))
    expect(win).toHaveBeenCalledWith(expect.objectContaining({ top: 0, behavior: 'instant' }))
  })
  it('a slot of another page navigates as before, without scrolling', () => {
    reduced(false)
    const win = vi.spyOn(window, 'scrollTo').mockImplementation(() => undefined)
    mount('/orders')
    click(slot('Ürünler'))
    expect(where).toBe('/products')
    expect(win).not.toHaveBeenCalled()
  })
  it('a sub-page still goes to the section root', () => {
    reduced(false)
    const win = vi.spyOn(window, 'scrollTo').mockImplementation(() => undefined)
    mount('/products/123')
    click(slot('Ürünler'))
    expect(where).toBe('/products')
    expect(win).not.toHaveBeenCalled()
  })
})
