import { act } from 'react'
import { flushSync } from 'react-dom'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { testVariant } from '../../../test/product'
import { installTouchTips } from '../../../shared/touch-tips'
import { ProductVariantCell } from './ProductVariantCell'
import { loadSaveReport } from './quick-edit-loaders'
import { closeVariantTip, openVariantTipAnchor } from './variant-tip'

const api = vi.hoisted(() => ({ calls: [] as Array<{ path: string; method?: string; rows: unknown[] }>, refuse: false, wait: null as Promise<void> | null }))
vi.mock('../../../shared/api', async importOriginal => ({ ...await importOriginal<typeof import('../../../shared/api')>(),
  hubApi: vi.fn(async (path: string, init?: RequestInit) => {
    const rows = (JSON.parse(String(init?.body ?? '{}')) as { rows: Array<{ variantId: string }> }).rows
    api.calls.push({ path, method: init?.method, rows })
    await api.wait
    return { rows: rows.map(row => ({ variantId: row.variantId, stock: api.refuse ? { id: row.variantId, status: 409, code: 'STOCK_CHANGED', message: 'Stok başka bir işlemle değişti.' } : { id: row.variantId, status: 200, version: 2 } })) }
  }) }))
vi.mock('./quick-edit-loaders', async importOriginal => { const loaders = await importOriginal<typeof import('./quick-edit-loaders')>(); return { ...loaders, loadSaveReport: vi.fn(loaders.loadSaveReport) } })
const saved = vi.fn(async () => undefined)
const results = vi.fn()

// The owner counts the shelf with this window and corrects a stock in it (24 Dec 2026).
// jsdom has no popover API: the tips carry a fake one (display: jsdom does not focus an element its own style sheet hides).
const shown = new WeakSet<Element>()
const originalMatches = Element.prototype.matches
const originalMatchMedia = window.matchMedia
let touch = false
let container: HTMLDivElement
let root: Root
let uninstall = () => {}

// Bordo in L (3) and XL (0), Gri in L (12) only.
const stock = { 'bordo-l': 3, 'bordo-xl': 0, 'gri-l': 12 }
const variants = (onHand: Record<string, number> = stock) => Object.entries(onHand).map(([id, quantity]) => {
  const [color, size] = id.startsWith('gri-') ? ['Gri', id.slice(4).toUpperCase()] : ['Bordo', id.startsWith('bordo-l') ? 'L' : 'XL']
  return testVariant({ id, sku: id, modelCode: 'MZ1', optionSignature: `Renk: ${color} | Beden: ${size}`, options: { Renk: color, Beden: size }, onHand: quantity })
})
const tree = (onHand?: Record<string, number>) => <table><tbody>
    <tr><td><ProductVariantCell title="Kazak" productId="p1" variants={variants(onHand)} modelCode="MZ1" onSaved={saved} onResult={results} /></td></tr>
    <tr><td><ProductVariantCell title="Elbise" productId="p2" variants={variants()} modelCode="MZ2" onSaved={saved} /></td></tr>
  </tbody></table>
const draw = (onHand?: Record<string, number>) => act(async () => { root.render(tree(onHand)) })
// The list read again while a save waits for it (no act: the save itself runs outside one).
const listReads = (onHand: Record<string, number>) => saved.mockImplementationOnce(async () => { flushSync(() => root.render(tree(onHand))) })
// The save is over when its button is back.
const settled = () => vi.waitFor(() => expect(button('Kaydet')).toBeDefined())

beforeEach(async () => {
  vi.useFakeTimers()
  touch = false
  saved.mockClear(); results.mockClear(); api.calls.length = 0; api.refuse = false; api.wait = null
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
const number = (label: string) => [...tip().querySelectorAll<HTMLElement>('.rr-vt-n')].find(item => item.getAttribute('aria-label')!.startsWith(`${label},`))!
const rowButton = (colour: string) => [...tip().querySelectorAll<HTMLElement>('.rr-vt-r')].find(item => item.getAttribute('aria-label')!.startsWith(`${colour},`))!
const marked = () => [...tip().querySelectorAll('tr.rr-vt-on th')].map(item => item.textContent)
const total = (colour: string) => rowButton(colour).closest('tr')!.querySelector<HTMLElement>('.rr-vt-tot')!
const input = () => tip().querySelector<HTMLInputElement>('.rr-vt-in')
const button = (text: string) => [...tip().querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent === text || item.getAttribute('aria-label') === text)!
const isOpen = (row = 0) => shown.has(tip(row))
const fire = (target: EventTarget, event: Event) => act(async () => { target.dispatchEvent(event) })
const hover = (target: Element, on = true) => fire(target, new MouseEvent(on ? 'mouseover' : 'mouseout', { bubbles: true, relatedTarget: document.body }))
// A whole mouse press: down, then the click that follows it.
const press = async (target: Element) => { await fire(target, new MouseEvent('pointerdown', { bubbles: true })); await fire(target, new MouseEvent('click', { bubbles: true })) }
const key = (target: Element, name: string) => fire(target, new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true }))
const wait = (ms: number) => act(async () => { vi.advanceTimersByTime(ms) })
const type = (field: HTMLInputElement, value: string) => act(async () => {
  Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(field, value)
  field.dispatchEvent(new Event('input', { bubbles: true }))
})
const pointer = (target: Element, name: string, x = 50) => {
  const event = new MouseEvent(name, { bubbles: true, clientX: x, clientY: 50 })
  Object.defineProperties(event, { pointerType: { value: 'touch' }, pointerId: { value: 1 } })
  return fire(target, event)
}
const tap = async (target: Element) => { await pointer(target, 'pointerdown'); await pointer(target, 'pointerup'); await fire(target, new MouseEvent('click', { bubbles: true })) }
const longPress = async (target: Element) => { await pointer(target, 'pointerdown'); await wait(500); await pointer(target, 'pointerup') }
// Kaydet asks in the head first; its own Kaydet writes.
const saveNow = async () => { await press(button('Kaydet')); await press(tip().querySelector('.rr-vt-ask .rr-primary')!) }
// A count typed into a cell and left there (the focus moves on).
const change = async (label: string, value: string) => { await press(number(label)); await type(input()!, value); await act(async () => input()!.blur()) }

describe('the variant stock window of a products row', () => {
  it('"N seçenek" counts the colours of the card, not the product cards (owner, 17 Dec 2026)', () => {
    expect(cell().querySelector('b')?.textContent).toBe('2 seçenek')
    expect(cell().querySelector('small')?.textContent).toBe('3 varyant')
  })

  it('a press on a number or on the total marks nothing; only the colour name marks its whole row, and a second press takes it off', async () => {
    await press(cell())
    await press(number('Bordo L'))
    await press(total('Gri'))
    expect(marked()).toEqual([])
    expect(tip().querySelectorAll('.rr-vt-n[aria-pressed], .rr-vt-tot[data-counted]')).toHaveLength(0)
    await press(rowButton('Bordo'))
    expect(marked()).toEqual(['Bordo'])
    expect(rowButton('Bordo').getAttribute('aria-pressed')).toBe('true')
    expect(rowButton('Bordo').getAttribute('aria-label')).toBe('Bordo, toplam 3 adet')
    expect(rowButton('Gri').getAttribute('aria-pressed')).toBe('false')
    await press(rowButton('Bordo'))
    expect(marked()).toEqual([])
  })

  it('hover opens nothing; a click opens the window and it stays when the pointer leaves; another row\'s click moves it', async () => {
    await hover(cell())
    expect(isOpen()).toBe(false)
    await press(cell())
    expect(isOpen()).toBe(true)
    expect(cell().getAttribute('aria-expanded')).toBe('true')
    await hover(cell(), false)
    await press(rowButton('Gri'))
    await wait(1000)
    expect(isOpen()).toBe(true)
    await press(cell(1))
    expect(isOpen(1)).toBe(true)
    expect(isOpen()).toBe(false)
    expect(marked()).toEqual([])
  })

  it('a mouse press on the pill takes no focus, so no ring stays around it', async () => {
    const down = new MouseEvent('mousedown', { bubbles: true, cancelable: true })
    await fire(cell(), down)
    expect(down.defaultPrevented).toBe(true)
  })

  it('a press outside, Esc, a second click on the cell and the close button close it; opened again it is clean', async () => {
    for (const close of [() => press(document.body), () => key(document.body, 'Escape'), () => press(cell()), () => press(button('Kapat'))]) {
      await press(cell())
      await press(rowButton('Bordo'))
      expect(marked()).toEqual(['Bordo'])
      await close()
      expect(isOpen()).toBe(false)
      expect(marked()).toEqual([])
    }
  })

  it('with a mark the window stays when the browser loses the focus, is resized or its row scrolls away; without one it closes', async () => {
    await press(cell())
    await fire(window, new Event('blur'))
    expect(isOpen()).toBe(false)
    await press(cell())
    await press(rowButton('Bordo'))
    cell().parentElement!.getBoundingClientRect = () => ({ top: -400, bottom: -370, left: 10, right: 90, width: 80, height: 30, x: 10, y: -400, toJSON: () => ({}) })
    for (const event of ['blur', 'resize']) await fire(window, new Event(event))
    await fire(document.body, new Event('scroll'))
    expect(isOpen()).toBe(true)
    expect(tip().style.top).toBe('8px')
    await press(rowButton('Bordo'))
    await fire(document.body, new Event('scroll'))
    expect(isOpen()).toBe(false)
  })

  it('a click opens a number with the old count faded behind an empty box; leaving it untouched changes nothing', async () => {
    await press(cell())
    await press(number('Bordo L'))
    expect(document.activeElement).toBe(input())
    expect(input()!.value).toBe('')
    expect(input()!.placeholder).toBe('3')
    expect(button('Kaydet').disabled).toBe(true)
    await act(async () => input()!.blur())
    expect(input()).toBeNull()
    expect(number('Bordo L').textContent).toBe('3')
    expect(button('Kaydet').disabled).toBe(true)
  })

})

describe('saving from the variant stock window', () => {
  it('the window is as wide as its sizes need, and stays inside the screen', async () => {
    const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: string, encoding: 'utf8'): string }
    const css = fs.readFileSync('src/features/catalog/products-sade.css', 'utf8')
    expect(css).toMatch(/\.rr-vtip \{ width: max-content;[^}]*max-width: min\(720px, calc\(100vw - 32px\)\);/)
    Object.defineProperty(tip(), 'offsetWidth', { configurable: true, value: 600 })
    cell().parentElement!.getBoundingClientRect = () => ({ left: window.innerWidth - 50, top: 100, bottom: 136, right: window.innerWidth, width: 50, height: 36, x: 0, y: 100, toJSON: () => ({}) })
    await press(cell())
    expect(tip().style.left).toBe(`${window.innerWidth - 600 - 8}px`)
  })

  it('Kaydet asks first, in the head, with the quick edit\'s words; Vazgeç writes nothing and keeps the count', async () => {
    await press(cell())
    await change('Bordo L', '7')
    await press(button('Kaydet'))
    expect(api.calls).toEqual([])
    expect(tip().querySelector('.rr-vt-ask span')!.textContent).toBe('1 stok kaydedilsin mi? Otomatik gönderimi açık pazaryerlerine de gider.')
    await press(button('Vazgeç'))
    expect(tip().querySelector('.rr-vt-ask')).toBeNull()
    expect(api.calls).toEqual([])
    expect(number('Bordo L').textContent).toBe('7')
    // A finger has no tooltip: the saved count stays on the cell.
    expect(number('Bordo L').getAttribute('data-old')).toBe('3')
  })

  it('Kaydet writes the changed stock against the count on screen, leaves the window open and shows the new count', async () => {
    await press(cell())
    await change('Bordo L', '7')
    expect(number('Bordo L').getAttribute('aria-label')).toBe('Bordo L, 7 adet, kaydedilmedi')
    listReads({ 'bordo-l': 7, 'bordo-xl': 0, 'gri-l': 12 })
    await saveNow()
    expect(api.calls).toEqual([{ path: '/variants/bulk-writes', method: 'POST', rows: [{ variantId: 'bordo-l', stock: { onHand: 7, expectedOnHand: 3 } }] }])
    await vi.waitFor(() => expect(saved).toHaveBeenCalled())
    await wait(0)
    expect(isOpen()).toBe(true)
    expect(number('Bordo L').getAttribute('aria-label')).toBe('Bordo L, 7 adet')
    expect(total('Bordo').textContent).toBe('7')
    expect(tip().querySelector('[role="status"]')!.textContent).toBe('1 varyantın stoğu kaydedildi.')
    expect(results).toHaveBeenCalledWith('Stok Kaydedildi', expect.any(String), 'success', expect.objectContaining({ operation: 'Hızlı Düzenleme' }))
    expect(button('Kaydet').disabled).toBe(true)
  })

  it('a save whose bell text cannot be downloaded still says it was written', async () => {
    vi.mocked(loadSaveReport).mockResolvedValueOnce(null)
    await press(cell())
    await change('Bordo L', '7')
    await saveNow()
    await vi.waitFor(() => expect(results).toHaveBeenCalledWith('Stok Kaydedildi', '1 varyantın stoğu kaydedildi.', 'success', undefined))
  })

  it('a refused save keeps the typed count, marks the cell and says why', async () => {
    api.refuse = true
    await press(cell())
    await change('Bordo L', '7')
    await saveNow()
    await vi.waitFor(() => expect(saved).toHaveBeenCalled())
    await settled()
    expect(number('Bordo L').textContent).toBe('7')
    expect(number('Bordo L').classList).toContain('rr-bad')
    expect(number('Bordo L').title).toBe('Stok başka bir işlemle değişti.')
    expect(tip().querySelector('[role="status"]')!.textContent).toContain('Bordo L: Stok başka bir işlemle değişti.')
    expect(isOpen()).toBe(true)
  })

  it('the list read after a save wins, also when a sale already took it back to the old number', async () => {
    listReads({ 'bordo-l': 3, 'bordo-xl': 0, 'gri-l': 12 })
    await press(cell())
    await change('Bordo L', '7')
    await saveNow()
    await vi.waitFor(() => expect(saved).toHaveBeenCalled())
    await settled()
    expect(number('Bordo L').textContent).toBe('3')
  })

  it('more than three refused counts say how many are not named', async () => {
    api.refuse = true
    await draw({ 'bordo-l': 3, 'bordo-xl': 0, 'gri-l': 12, 'gri-xl': 1 })
    await press(cell())
    for (const label of ['Bordo L', 'Bordo XL', 'Gri L', 'Gri XL']) await change(label, '9')
    await saveNow()
    await vi.waitFor(() => expect(saved).toHaveBeenCalled())
    await settled()
    expect(tip().querySelector('[role="status"]')!.textContent).toMatch(/^4 stok kaydedilemedi\. .* \(ve 1 beden daha\)$/)
  })

  it('a list that could not be read keeps the saved number until it is read', async () => {
    saved.mockRejectedValueOnce(new Error('offline'))
    await press(cell())
    await change('Bordo L', '7')
    await saveNow()
    await vi.waitFor(() => expect(saved).toHaveBeenCalled())
    await settled()
    expect(number('Bordo L').textContent).toBe('7')
    await draw({ 'bordo-l': 7, 'bordo-xl': 0, 'gri-l': 12 })
    await draw({ 'bordo-l': 3, 'bordo-xl': 0, 'gri-l': 12 })
    expect(number('Bordo L').textContent).toBe('3')
    expect(total('Bordo').textContent).toBe('3')
  })

  it('the box lies over its number, which keeps the column\'s width', async () => {
    await press(cell())
    await press(number('Bordo L'))
    const spacer = input()!.previousElementSibling!
    expect(spacer.classList).toContain('rr-vt-w')
    expect(spacer.textContent).toBe('3')
    // One frame inside its cell (no halo), and small buttons on a wider screen.
    expect([input()!.style.height, input()!.style.boxShadow]).toEqual(['28px', 'none'])
    expect([tip().querySelector<HTMLElement>('.rr-vt-save')!.style.height, button('Kapat').style.width]).toEqual(['28px', '28px'])
    const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: string, encoding: 'utf8'): string }
    const css = fs.readFileSync('src/features/catalog/products-sade.css', 'utf8')
    expect(css).toMatch(/\.rr-vtab \.rr-vt-in \{[^}]*position: absolute;/)
    expect(css).toMatch(/\.rr-vt-n, \.rr-vt-w, \.rr-vt-edit \{ width: 52px;/)
  })

  it('keeps the finger sizes on a touch screen as wide as a tablet', async () => {
    const media = window.matchMedia
    window.matchMedia = ((query: string) => ({ matches: query === '(pointer: coarse)', media: query, addEventListener: () => {}, removeEventListener: () => {}, addListener: () => {}, removeListener: () => {} })) as unknown as typeof window.matchMedia
    try {
      await press(cell())
      await press(number('Bordo L'))
      expect(input()!.style.height).toBe('36px')
      expect([tip().querySelector<HTMLElement>('.rr-vt-save')!.style.height, button('Kapat').style.width]).toEqual(['', ''])
    } finally {
      window.matchMedia = media
    }
  })

  it('while a save runs nothing is edited and nothing closes the window, and no question is put', async () => {
    let finish = () => {}
    api.wait = new Promise<void>(resolve => { finish = resolve })
    await press(cell())
    await change('Bordo L', '7')
    await press(number('Gri L'))
    await saveNow()
    expect(input()!.readOnly).toBe(true)
    expect(tip().querySelector('.rr-vt-save')!.textContent).toBe('Kaydediliyor…')
    expect(button('Kapat').disabled).toBe(true)
    await act(async () => input()!.blur())
    await press(number('Bordo L'))
    expect(input()).toBeNull()
    for (const leave of [() => press(document.body), () => key(document.body, 'Escape'), () => press(cell())]) {
      await leave()
      expect(isOpen()).toBe(true)
      expect(tip().querySelector('[role="alert"]')).toBeNull()
    }
    await act(async () => { finish() })
    await vi.waitFor(() => expect(saved).toHaveBeenCalled())
    await wait(0)
    expect(button('Kapat').disabled).toBe(false)
  })

  it('placing the window again keeps the rows scrolled into view, and a new height alone moves nothing', async () => {
    await press(cell())
    await press(rowButton('Bordo'))
    const list = tip().querySelector<HTMLElement>('.rr-vt-scroll')!
    let scrolled = 40
    Object.defineProperty(list, 'scrollTop', { configurable: true, get: () => scrolled, set: (value: number) => { scrolled = value } })
    // As a browser does when the window is opened to its full height to be measured.
    Object.defineProperty(tip(), 'scrollHeight', { configurable: true, get: () => { scrolled = 0; return 200 } })
    await fire(document.body, new Event('scroll'))
    expect(scrolled).toBe(40)
    tip().style.top = '123px'
    await fire(window, new Event('resize'))
    expect(tip().style.top).toBe('123px')
  })

  it('a question in the head gives the window its height again', async () => {
    let needed = 200
    await press(cell())
    Object.defineProperty(tip(), 'scrollHeight', { configurable: true, get: () => needed })
    await change('Bordo L', '7')
    needed = 260
    await press(button('Kaydet'))
    expect(tip().style.maxHeight).toBe('260px')
    expect(tip().querySelector('.rr-vt-ask')).not.toBeNull()
    needed = 200
    await press(button('Vazgeç'))
    expect(tip().style.maxHeight).toBe('200px')
  })

  it('a count over 999.999 says so', async () => {
    await press(cell())
    await change('Bordo L', '1000000')
    expect(tip().querySelector('[role="status"]')!.textContent).toBe('Stok en çok 999.999 olabilir.')
    expect(button('Kaydet').disabled).toBe(true)
  })

  it('a count that is no whole number from 0 cannot be saved', async () => {
    await press(cell())
    await change('Bordo L', '-1')
    expect(button('Kaydet').disabled).toBe(true)
    expect(number('Bordo L').classList).toContain('rr-bad')
  })

  it('with a count not saved every way out asks first and does nothing else; Sil ve Kapat drops it', async () => {
    await press(cell())
    await change('Bordo L', '7')
    for (const leave of [() => press(document.body), () => key(document.body, 'Escape'), () => press(cell()), () => press(cell(1)), () => press(button('Kapat'))]) {
      await leave()
      expect(isOpen()).toBe(true)
      expect(isOpen(1)).toBe(false)
      expect(tip().querySelector('[role="alert"]')!.textContent).toContain('Kapatırsanız 1 değişiklik silinir.')
      await press(button('Düzenlemeye Dön'))
      expect(tip().querySelector('[role="alert"]')).toBeNull()
    }
    await press(button('Kapat'))
    await press(button('Sil ve Kapat'))
    expect(isOpen()).toBe(false)
    expect(api.calls).toEqual([])
    await press(cell())
    expect(number('Bordo L').textContent).toBe('3')
  })

})

describe('the variant stock window on touch screens and the keyboard', () => {
  it('on a touch screen a tap on a number does nothing; a long press opens it, with the old count faded', async () => {
    touch = true
    await tap(cell())
    await tap(number('Bordo L'))
    expect(input()).toBeNull()
    // A finger that moved is a scroll, not a long press.
    await pointer(number('Bordo L'), 'pointerdown')
    await pointer(number('Bordo L'), 'pointermove', 80)
    await wait(500)
    await pointer(number('Bordo L'), 'pointerup', 80)
    expect(input()).toBeNull()
    await longPress(number('Bordo L'))
    expect(document.activeElement).toBe(input())
    expect(input()!.value).toBe('')
    expect(input()!.placeholder).toBe('3')
    // The phone's keyboard resizes the window: the table keeps the box.
    await fire(window, new Event('resize'))
    expect(input()).not.toBeNull()
    expect(document.activeElement).toBe(input())
    await type(input()!, '5')
    await act(async () => input()!.blur())
    await tap(document.body)
    expect(cell().parentElement!.hasAttribute('data-touch-tip-open')).toBe(true)
    expect(tip().querySelector('[role="alert"]')).not.toBeNull()
  })

  it('on a touch screen the question in the head places the window again', async () => {
    touch = true
    await tap(cell())
    await longPress(number('Bordo L'))
    await type(input()!, '5')
    await act(async () => input()!.blur())
    const measured = vi.spyOn(tip(), 'getBoundingClientRect')
    await tap(button('Kaydet'))
    expect(tip().querySelector('.rr-vt-ask')).not.toBeNull()
    expect(measured).toHaveBeenCalled()
  })

  it('a number that adds up two variants is not edited, and says why', async () => {
    await draw({ 'bordo-l': 3, 'bordo-xl': 0, 'gri-l': 12, 'bordo-l-2': 4 })
    await press(cell())
    await press(number('Bordo L'))
    expect(input()).toBeNull()
    expect(tip().querySelector('[role="status"]')!.textContent).toBe('2 varyantın toplamı, Ürünü Düzenle\'den değiştirin.')
  })

  it('a refresh of the list keeps the window open and the row marked', async () => {
    await press(cell())
    await press(rowButton('Bordo'))
    await draw({ 'gri-l': 11, 'bordo-xl': 1, 'bordo-l': 2 })
    expect(isOpen()).toBe(true)
    expect(marked()).toEqual(['Bordo'])
    expect(total('Bordo').textContent).toBe('3')
  })

  it('a press on a scrollbar is no press on an empty place: the marks stay', async () => {
    await press(cell())
    await press(rowButton('Bordo'))
    const page = document.documentElement
    const sizes = { scrollHeight: 2000, clientHeight: 700, clientWidth: 1000 }
    for (const [name, value] of Object.entries(sizes)) Object.defineProperty(page, name, { configurable: true, value })
    try {
      await fire(page, new MouseEvent('pointerdown', { bubbles: true, clientX: 1005, clientY: 300 }))
      expect(marked()).toEqual(['Bordo'])
      await fire(page, new MouseEvent('pointerdown', { bubbles: true, clientX: 500, clientY: 300 }))
      expect(isOpen()).toBe(false)
    } finally { for (const name of Object.keys(sizes)) delete (page as unknown as Record<string, unknown>)[name] }
  })

  it('works from the keyboard: the arrows move between names and numbers, Enter opens a number, Escape takes it back', async () => {
    await key(cell(), 'Enter')
    expect(isOpen()).toBe(true)
    const first = number('Bordo L')
    expect(first.tabIndex).toBe(0)
    expect(tip().querySelectorAll('[tabindex="0"]')).toHaveLength(1)
    await act(async () => first.focus())
    await key(first, 'ArrowLeft')
    expect(document.activeElement).toBe(rowButton('Bordo'))
    await key(rowButton('Bordo'), ' ')
    expect(marked()).toEqual(['Bordo'])
    await key(rowButton('Bordo'), 'ArrowDown')
    expect(document.activeElement).toBe(rowButton('Gri'))
    await key(rowButton('Gri'), 'ArrowRight')
    expect(document.activeElement).toBe(number('Gri L'))
    await key(number('Gri L'), 'Enter')
    expect(document.activeElement).toBe(input())
    await type(input()!, '9')
    await key(input()!, 'Escape')
    expect(isOpen()).toBe(true)
    expect(document.activeElement).toBe(number('Gri L'))
    expect(number('Gri L').textContent).toBe('12')
    await key(number('Gri L'), 'Escape')
    expect(isOpen()).toBe(false)
    expect(document.activeElement).toBe(cell())
  })

  it('a press inside the window never reaches the cell\'s own button, which stands beside it', async () => {
    await press(cell())
    expect(openVariantTipAnchor()).not.toBeNull()
    expect(number('Bordo L').parentElement!.closest('[role="button"]')).toBeNull()
  })

  it('a last column "Toplam" adds up each colour\'s quantities; a size the colour lacks counts as nothing; no bottom row', async () => {
    await press(cell())
    expect([...tip().querySelectorAll('thead th')].map(item => item.textContent)).toEqual(['', 'L', 'XL', 'Toplam'])
    expect(total('Bordo').textContent).toBe('3')
    expect(total('Gri').textContent).toBe('12')
    expect(total('Gri').closest('tr')!.cells).toHaveLength(4)
    expect(tip().querySelector('td.rr-none')!.textContent).toBe('—')
    expect(tip().querySelectorAll('tfoot')).toHaveLength(0)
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
})
