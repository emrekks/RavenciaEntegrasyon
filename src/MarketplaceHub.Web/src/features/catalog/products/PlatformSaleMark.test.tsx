import { act } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, click, key, render } from '../../../test/render'
import { PlatformSaleMark, type PlatformMark } from './PlatformSaleMark'

afterEach(cleanup)

const closedMark: PlatformMark = { code: 'PTTAVM', name: 'PttAVM', state: 'sale', tip: 'PttAVM: Satışa Kapalı\nPttAVM · 0/24 varyant aktif\n24 Satışa Kapalı', sale: { open: true, close: false } }
const mount = (mark: PlatformMark) => {
  const onSale = vi.fn()
  const onRow = vi.fn()
  const { host } = render(<PlatformSaleMark mark={mark} onSale={onSale} />)
  host.parentElement!.addEventListener('click', onRow, { once: true })
  return { host, onSale, onRow, logo: host.querySelector<HTMLElement>('.rr-pm')!, menu: () => host.querySelector<HTMLElement>('[role="menu"]'), tip: () => document.body.querySelector<HTMLElement>(':scope > [role="tooltip"]')! }
}
const hover = (element: HTMLElement) => act(() => { element.dispatchEvent(new PointerEvent('pointerover', { bubbles: true, pointerType: 'mouse' })) })

describe('a platform mark that takes a sale request', () => {
  it('shows the same tip on hover, and gives it up for the menu a click opens', () => {
    const { logo, menu, tip, onRow } = mount(closedMark)
    hover(logo)
    expect(tip().hidden).toBe(false)
    expect(tip().textContent).toBe(closedMark.tip)
    click(logo)
    expect(tip().hidden).toBe(true)
    expect(logo.getAttribute('aria-expanded')).toBe('true')
    // The head is the tip's own text, line for line.
    expect(Array.from(menu()!.querySelectorAll('.rr-sale-head > *'), line => line.textContent)).toEqual(closedMark.tip.split('\n'))
    // The press stays with the mark: the row under it does not open.
    expect(onRow).not.toHaveBeenCalled()
  })

  it('offers only what makes sense, and choosing it asks once and closes the menu', () => {
    const { logo, menu, onSale } = mount(closedMark)
    click(logo)
    const items = Array.from(menu()!.querySelectorAll<HTMLElement>('[role="menuitem"]'))
    expect(items.map(item => item.textContent)).toEqual(['PttAVM’de Satışa Aç'])
    click(items[0])
    expect(onSale.mock.calls).toEqual([['PTTAVM', false]])
    expect(menu()).toBeNull()
  })

  it('offers both while the variants differ, and a reason instead of actions when not linked', () => {
    const mixed = mount({ ...closedMark, sale: { open: true, close: true } })
    click(mixed.logo)
    expect(Array.from(mixed.menu()!.querySelectorAll('[role="menuitem"]'), item => item.textContent)).toEqual(['PttAVM’de Satışa Aç', 'PttAVM’de Satışa Kapat'])
    cleanup()
    const unlinked = mount({ ...closedMark, sale: { open: false, close: false, reason: 'Bu ürün PttAVM’ye bağlı değil.' } })
    click(unlinked.logo)
    expect(unlinked.menu()!.querySelector('[role="menuitem"]')).toBeNull()
    expect(unlinked.menu()!.textContent).toContain('Bu ürün PttAVM’ye bağlı değil.')
  })

  it('opens from the keyboard and closes on a second press, Escape or a press elsewhere', () => {
    const { logo, menu } = mount(closedMark)
    key(logo, 'Enter')
    expect(menu()).not.toBeNull()
    click(logo)
    expect(menu()).toBeNull()
    click(logo)
    key(document, 'Escape')
    expect(menu()).toBeNull()
    click(logo)
    act(() => { document.body.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true })); document.body.dispatchEvent(new MouseEvent('mousedown', { bubbles: true })) })
    expect(menu()).toBeNull()
  })

  it('leaves every other marketplace’s mark as the plain tip: no menu, a click pins it', () => {
    const { host, logo, menu, tip } = mount({ ...closedMark, code: 'TRENDYOL', name: 'Trendyol', sale: undefined })
    expect(logo.hasAttribute('aria-haspopup')).toBe(false)
    expect(host.querySelector('.rr-anchor')).toBeNull()
    click(logo)
    expect(menu()).toBeNull()
    expect(tip().hidden).toBe(false)
  })
})
