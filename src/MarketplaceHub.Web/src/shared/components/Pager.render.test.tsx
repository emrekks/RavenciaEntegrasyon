import { act } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render } from '../../test/render'
import { jumpTarget, Pager, pagerSummary } from './Pager'

afterEach(cleanup)

const nav = (host: HTMLElement) => host.querySelector<HTMLElement>('nav.rr-pager')
const numbers = (host: HTMLElement) => [...host.querySelectorAll('.rr-pages > button:not([aria-label="Önceki"]):not([aria-label="Sonraki"]), .rr-pages-gap')].map(item => item.textContent)
const arrow = (host: HTMLElement, label: 'Önceki' | 'Sonraki') => host.querySelector<HTMLButtonElement>(`button[aria-label="${label}"]`)!
const input = (host: HTMLElement) => host.querySelector<HTMLInputElement>('input[aria-label="Sayfa numarası"]')!
const goButton = (host: HTMLElement) => [...host.querySelectorAll<HTMLButtonElement>('.rr-jump button')].find(item => item.textContent === 'Git')!

function type(field: HTMLInputElement, value: string) {
  act(() => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(field, value)
    field.dispatchEvent(new Event('input', { bubbles: true }))
  })
}

describe('pagerSummary', () => {
  it('names the rows of the page and the total with Turkish thousands', () => {
    expect(pagerSummary({ page: 1, pageSize: 20, shown: 20, total: 2638 })).toBe('1–20 / 2.638 kayıt')
    expect(pagerSummary({ page: 132, pageSize: 20, shown: 18, total: 2638, noun: 'ürün' })).toBe('2.621–2.638 / 2.638 ürün')
  })

  it('without a total names only the rows, and an empty page says 0', () => {
    expect(pagerSummary({ page: 3, pageSize: 50, shown: 50, total: null })).toBe('101–150 kayıt')
    expect(pagerSummary({ page: 1, pageSize: 20, shown: 0, total: 0, noun: 'sipariş' })).toBe('0 sipariş')
  })
})

describe('jumpTarget', () => {
  it('takes a whole page within the list and caps it at the last page', () => {
    expect(jumpTarget('4', 12)).toBe(4)
    expect(jumpTarget(' 7 ', 12)).toBe(7)
    expect(jumpTarget('99', 12)).toBe(12)
    expect(jumpTarget('3.7', 12)).toBe(3)
  })

  it('refuses what is not a page', () => {
    for (const value of ['', ' ', '0', '-2', 'abc', 'NaN']) expect(jumpTarget(value, 12)).toBeNull()
  })

  it('does not cap a list whose end is not known yet', () => {
    expect(jumpTarget('40', 3, true)).toBe(40)
  })
})

describe('Pager', () => {
  it('draws the summary, the page window with its gaps and marks the current page', () => {
    const { host } = render(<Pager page={6} totalPages={12} onPageChange={() => {}} summary="101–120 / 240 kayıt" />)
    expect(nav(host)!.className).toBe('rr rr-pager')
    expect(host.querySelector('.rr-pager-sum')!.textContent).toBe('101–120 / 240 kayıt')
    expect(numbers(host)).toEqual(['1', '…', '4', '5', '6', '7', '8', '…', '12'])
    const current = host.querySelector('[aria-current="page"]')!
    expect(current.textContent).toBe('6')
    expect(current.className).toBe('rr-on')
    expect(host.querySelector('button[aria-label="Sayfa 1, ilk sayfa"]')).not.toBeNull()
    expect(host.querySelector('button[aria-label="Sayfa 12, son sayfa"]')).not.toBeNull()
    expect([...host.querySelectorAll('.rr-pages-gap')].every(gap => gap.getAttribute('aria-hidden') === 'true')).toBe(true)
  })

  it('turns the arrows off at the ends', () => {
    const first = render(<Pager page={1} totalPages={3} onPageChange={() => {}} />).host
    expect(arrow(first, 'Önceki').disabled).toBe(true)
    expect(arrow(first, 'Sonraki').disabled).toBe(false)
    const last = render(<Pager page={3} totalPages={3} onPageChange={() => {}} />).host
    expect(arrow(last, 'Önceki').disabled).toBe(false)
    expect(arrow(last, 'Sonraki').disabled).toBe(true)
  })

  it('pages with the arrows and the numbers, and a click on the current page asks nothing', () => {
    const onPageChange = vi.fn()
    const { host } = render(<Pager page={2} totalPages={5} onPageChange={onPageChange} />)
    act(() => arrow(host, 'Sonraki').click())
    act(() => arrow(host, 'Önceki').click())
    act(() => [...host.querySelectorAll<HTMLButtonElement>('.rr-pages button')].find(item => item.textContent === '5')!.click())
    act(() => host.querySelector<HTMLButtonElement>('[aria-current="page"]')!.click())
    expect(onPageChange.mock.calls).toEqual([[3], [1], [5]])
  })

  it('uses the given arrow handlers (a cursor list remembers its cursor there)', () => {
    const onNext = vi.fn()
    const onPrevious = vi.fn()
    const onPageChange = vi.fn()
    const { host } = render(<Pager page={2} totalPages={3} onPageChange={onPageChange} onNext={onNext} onPrevious={onPrevious} />)
    act(() => arrow(host, 'Sonraki').click())
    act(() => arrow(host, 'Önceki').click())
    expect(onNext).toHaveBeenCalledOnce()
    expect(onPrevious).toHaveBeenCalledOnce()
    expect(onPageChange).not.toHaveBeenCalled()
  })

  it('jumps with Enter or Git, caps the page, and keeps Git off for what is not a page', () => {
    const onPageChange = vi.fn()
    const { host } = render(<Pager page={1} totalPages={12} onPageChange={onPageChange} />)
    expect(goButton(host).disabled).toBe(true)
    type(input(host), '0')
    expect(goButton(host).disabled).toBe(true)
    expect(input(host).getAttribute('aria-invalid')).toBe('true')
    type(input(host), '7')
    expect(input(host).hasAttribute('aria-invalid')).toBe(false)
    act(() => { input(host).dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })) })
    type(input(host), '40')
    act(() => goButton(host).click())
    expect(onPageChange.mock.calls).toEqual([[7], [12]])
    expect(input(host).value).toBe('')
  })

  it('keeps the typed page when Enter is pressed while the pager is held', () => {
    const onPageChange = vi.fn()
    const { host } = render(<Pager page={1} totalPages={12} held onPageChange={onPageChange} />)
    type(input(host), '7')
    act(() => { input(host).dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })) })
    act(() => goButton(host).click())
    expect(input(host).value).toBe('7')
    expect(onPageChange).not.toHaveBeenCalled()
  })

  it('a list of one page shows its summary only, and nothing without one', () => {
    const withSummary = render(<Pager page={1} totalPages={1} onPageChange={() => {}} summary="1–3 / 3 kayıt" />).host
    expect(nav(withSummary)!.textContent).toBe('1–3 / 3 kayıt')
    expect(withSummary.querySelector('.rr-pages, .rr-jump')).toBeNull()
    const bare = render(<Pager page={1} totalPages={1} onPageChange={() => {}} />).host
    expect(nav(bare)).toBeNull()
  })

  it('an open-ended list ends in a gap, keeps the next arrow and has no last page', () => {
    const onPageChange = vi.fn()
    const { host } = render(<Pager page={2} totalPages={2} openEnded onPageChange={onPageChange} />)
    expect(numbers(host)).toEqual(['1', '2', '…'])
    expect(host.querySelector('.rr-pages-gap')!.getAttribute('title')).toBe('Daha eski kayıtlar var')
    expect(host.querySelector('button[aria-label$="son sayfa"]')).toBeNull()
    expect(arrow(host, 'Sonraki').disabled).toBe(false)
    act(() => arrow(host, 'Sonraki').click())
    type(input(host), '9')
    act(() => goButton(host).click())
    expect(onPageChange.mock.calls).toEqual([[3], [9]])
  })

  it('while a page is read it says so and waits', () => {
    const { host } = render(<Pager page={1} totalPages={1} openEnded loading onPageChange={() => {}} />)
    expect(nav(host)!.getAttribute('aria-busy')).toBe('true')
    expect(host.querySelector('[role="status"]')!.textContent).toBe('Yükleniyor…')
    expect([...host.querySelectorAll<HTMLButtonElement>('.rr-pages button')].every(item => item.disabled)).toBe(true)
    expect(input(host).disabled).toBe(true)
  })

  it('shows fewer page numbers on a phone', () => {
    const none = () => {}
    const matchMedia = vi.spyOn(window, 'matchMedia').mockImplementation(query => ({
      matches: query.includes('760px'), media: query, onchange: null, addListener: none, removeListener: none, addEventListener: none, removeEventListener: none, dispatchEvent: () => false
    }))
    const { host } = render(<Pager page={6} totalPages={12} onPageChange={() => {}} />)
    expect(numbers(host)).toEqual(['1', '…', '5', '6', '7', '…', '12'])
    matchMedia.mockRestore()
  })
})
