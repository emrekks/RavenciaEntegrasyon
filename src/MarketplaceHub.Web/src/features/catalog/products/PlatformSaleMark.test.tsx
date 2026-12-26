import { act } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, click, key, render } from '../../../test/render'
import { endLinkSearch, startLinkSearch } from './link-wait'
import { PlatformSaleMark, type PlatformMark } from './PlatformSaleMark'

afterEach(cleanup)

const closedMark: PlatformMark = { code: 'PTTAVM', name: 'PttAVM', state: 'off', tip: '**PttAVM** {{off|Satışa Kapalı}}\n24 varyant: 24 eşleşti\nSatış Durumu: 24 kapalı', sale: { open: true, close: false } }
const mount = (mark: PlatformMark) => {
  const onSale = vi.fn()
  const onRow = vi.fn()
  const onLink = vi.fn()
  const { host } = render(<PlatformSaleMark productIds={['p1']} mark={mark} onSale={onSale} onLink={onLink} />)
  host.parentElement!.addEventListener('click', onRow, { once: true })
  return { host, onSale, onLink, onRow, logo: host.querySelector<HTMLElement>('.rr-pm')!, menu: () => host.querySelector<HTMLElement>('[role="menu"]'), tip: () => document.body.querySelector<HTMLElement>(':scope > [role="tooltip"]')! }
}
const hover = (element: HTMLElement) => act(() => { element.dispatchEvent(new PointerEvent('pointerover', { bubbles: true, pointerType: 'mouse' })) })

describe('a platform mark that takes a sale request', () => {
  it('shows the same tip on hover, and gives it up for the menu a click opens', () => {
    const { logo, menu, tip, onRow } = mount(closedMark)
    hover(logo)
    expect(tip().hidden).toBe(false)
    expect(tip().textContent).toBe('PttAVM Satışa Kapalı\n24 varyant: 24 eşleşti\nSatış Durumu: 24 kapalı')
    click(logo)
    expect(tip().hidden).toBe(true)
    expect(logo.getAttribute('aria-expanded')).toBe('true')
    // The head: the marketplace and its state as a badge in its tone; then the tip's facts as label and value rows.
    expect(menu()!.querySelector('.rr-sale-name')!.textContent).toBe('PttAVM')
    expect(menu()!.querySelector<HTMLElement>('.rr-sale-state')!.textContent).toBe('Satışa Kapalı')
    expect(menu()!.querySelector<HTMLElement>('.rr-sale-state')!.style.color).toBe('var(--rv-color-warning)')
    expect(Array.from(menu()!.querySelectorAll('.rr-sale-row'), row => Array.from(row.children, cell => cell.textContent))).toEqual([['24 Varyant', '24 eşleşti'], ['Satış Durumu', '24 kapalı']])
    // The press stays with the mark: the row under it does not open.
    expect(onRow).not.toHaveBeenCalled()
  })

  it('offers one action, Satış Durumunu Güncelle, which hands the marketplace over and closes the card', () => {
    const { logo, menu, onSale } = mount({ ...closedMark, sale: { open: true, close: true } })
    click(logo)
    const items = Array.from(menu()!.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
    expect(items.map(item => [item.textContent, item.disabled])).toEqual([['Satış Durumunu Güncelle', false]])
    click(items[0])
    expect(onSale.mock.calls).toEqual([['PTTAVM']])
    expect(menu()).toBeNull()
  })

  // Owner, 25 Dec 2026: a product the marketplace no longer finds is asked about again, or its link is cut, from the mark itself.
  it('offers Eşleştirmeyi Dene and Bağlantıyı Kopar only while variants are lost there', () => {
    const lost = mount({ ...closedMark, lost: 24, sale: { open: false, close: false, reason: 'Trendyol bulamadı.' } })
    click(lost.logo)
    const items = () => Array.from(lost.menu()!.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
    expect(items().map(item => [item.textContent, item.disabled])).toEqual([['Eşleştirmeyi Dene', false], ['Bağlantıyı Kopar', false], ['Satış Durumunu Güncelle', true]])
    click(items()[0])
    click(lost.logo)
    click(items()[1])
    expect(lost.onLink.mock.calls).toEqual([['PTTAVM', 'retry'], ['PTTAVM', 'unlink']])
    expect(lost.menu()).toBeNull()
    cleanup()
    const healthy = mount({ ...closedMark, lost: 0 })
    click(healthy.logo)
    expect(healthy.menu()!.textContent).not.toContain('Eşleştirmeyi Dene')
    expect(healthy.menu()!.textContent).not.toContain('Bağlantıyı Kopar')
  })

  // Owner, 25 Dec 2026: also on a product that was never matched there.
  it('offers Eşleştirmeyi Dene alone while variants are unmatched there, and keeps the reason under Satış Durumunu Güncelle', () => {
    const none = mount({ ...closedMark, code: 'N11', name: 'N11', lost: 0, unmatched: 24, sale: { open: false, close: false, reason: 'Bu ürün N11’e bağlı değil.' } })
    click(none.logo)
    const items = Array.from(none.menu()!.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
    expect(items.map(item => [item.textContent, item.disabled])).toEqual([['Eşleştirmeyi Dene', false], ['Satış Durumunu Güncelle', true]])
    expect(none.menu()!.textContent).toContain('Bu ürün N11’e bağlı değil.')
    click(items[0])
    expect(none.onLink.mock.calls).toEqual([['N11', 'match']])
  })

  it('is one button where some variants are lost and others unmatched, and says why it is closed', () => {
    const both = mount({ ...closedMark, lost: 2, unmatched: 3 })
    click(both.logo)
    const items = Array.from(both.menu()!.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
    expect(items.map(item => item.textContent)).toEqual(['Eşleştirmeyi Dene', 'Bağlantıyı Kopar', 'Satış Durumunu Güncelle'])
    click(items[0])
    expect(both.onLink.mock.calls).toEqual([['PTTAVM', 'match']])
    cleanup()
    const blocked = mount({ ...closedMark, unmatched: 3, matchBlocked: 'Önce ürünü panelde satışa aç.' })
    click(blocked.logo)
    expect(blocked.menu()!.querySelector<HTMLButtonElement>('[role="menuitem"]')!.disabled).toBe(true)
    expect(blocked.menu()!.textContent).toContain('Önce ürünü panelde satışa aç.')
    cleanup()
    // Lost ones are still asked about when the unmatched ones cannot be.
    const lostOnly = mount({ ...closedMark, lost: 2, unmatched: 3, matchBlocked: 'Önce ürünü panelde satışa aç.' })
    click(lostOnly.logo)
    click(lostOnly.menu()!.querySelector<HTMLButtonElement>('[role="menuitem"]')!)
    expect(lostOnly.onLink.mock.calls).toEqual([['PTTAVM', 'retry']])
  })

  it('offers Bağlantıyı Geri Al while variants are cut there, and nothing else about the link', () => {
    const cut = mount({ ...closedMark, lost: 0, unlinked: 24, sale: { open: false, close: false, reason: 'Bu ürünün PttAVM bağlantısını sen kopardın.' } })
    click(cut.logo)
    const items = Array.from(cut.menu()!.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
    expect(items.map(item => [item.textContent, item.disabled])).toEqual([['Bağlantıyı Geri Al', false], ['Satış Durumunu Güncelle', true]])
    click(items[0])
    expect(cut.onLink.mock.calls).toEqual([['PTTAVM', 'relink']])
  })

  it('offers Eşleştirmeyi Dene again on links that search cut, never on ones the owner cut, and not while it runs', () => {
    const labels = (at: { host: HTMLElement }) => [...at.host.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')].map(item => [item.textContent, item.disabled])
    const cut = { ...closedMark, state: 'none', lost: 0, unlinked: 24, sale: { open: false, close: false } }
    const own = mount(cut)
    click(own.logo)
    expect(labels(own).map(([text]) => text)).toEqual(['Bağlantıyı Geri Al', 'Satış Durumunu Güncelle'])
    const tried = mount({ ...cut, notHeld: 24 })
    click(tried.logo)
    expect(labels(tried)[0]).toEqual(['Eşleştirmeyi Dene', false])
    const search = { productIds: ['p1'], platformCode: 'PTTAVM', model: 'M', jobs: [{ jobId: 'j1', platformName: 'PttAVM', what: 'x' }], lost: [], lostJobs: [] }
    act(() => startLinkSearch(search))
    expect(labels(tried)[0]).toEqual(['Eşleştirmeyi Dene', true])
    act(() => endLinkSearch(search))
    expect(labels(tried)[0]).toEqual(['Eşleştirmeyi Dene', false])
    click(tried.host.querySelector<HTMLButtonElement>('[role="menuitem"]')!)
    expect(tried.onLink.mock.calls).toEqual([['PTTAVM', 'retry']])
  })

  it('holds Eşleştirmeyi Dene back while its wait runs and writes the minutes left, read each time the card opens', () => {
    let wait = 12
    const { host } = render(<PlatformSaleMark productIds={['p1']} mark={{ ...closedMark, lost: 2 }} onSale={() => undefined} onLink={() => undefined} retryWait={() => wait} />)
    const logo = host.querySelector<HTMLElement>('.rr-pm')!
    const first = () => host.querySelector<HTMLButtonElement>('[role="menuitem"]')!
    click(logo)
    expect([first().textContent, first().disabled]).toEqual(['Eşleştirmeyi Dene (12 dk Sonra)', true])
    click(logo)
    wait = 0
    click(logo)
    expect([first().textContent, first().disabled]).toEqual(['Eşleştirmeyi Dene', false])
  })

  it('keeps the action disabled with its reason when nothing could change, and says what an unknown sale state means', () => {
    const unlinked = mount({ ...closedMark, sale: { open: false, close: false, reason: 'Bu ürün PttAVM’ye bağlı değil.' } })
    click(unlinked.logo)
    expect(unlinked.menu()!.querySelector<HTMLButtonElement>('[role="menuitem"]')!.disabled).toBe(true)
    expect(unlinked.menu()!.textContent).toContain('Bu ürün PttAVM’ye bağlı değil.')
    cleanup()
    const unknown = mount({ ...closedMark, tip: '**Hepsiburada** {{on|Ürün Yayında}}\n24 varyant: 24 eşleşti\nSatış Durumu: 24 bilinmiyor', code: 'HEPSIBURADA', name: 'Hepsiburada' })
    click(unknown.logo)
    expect(unknown.menu()!.querySelector('.rr-sale-why')!.textContent).toBe('Bilinmiyor: Hepsiburada bu varyantların satış durumunu henüz bildirmedi; panel tahmin etmez.')
    expect(unknown.menu()!.textContent).not.toContain(' · ')
    cleanup()
    // Shopify said why (ACTIVE, not on its Online Store): no "henüz bildirmedi" for it.
    const explained = mount({ ...closedMark, tip: "**Shopify** {{none|Ürün Yayında}}\n24 varyant: 24 eşleşti\nSatış Durumu: 24 aktif (Online Store'da yayında değil)", code: 'SHOPIFY', name: 'Shopify' })
    click(explained.logo)
    expect(explained.menu()!.querySelector('.rr-sale-why')).toBeNull()
    expect(explained.menu()!.textContent).toContain("24 aktif (Online Store'da yayında değil)")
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
