import { act } from 'react'
import { afterEach, describe, expect, it } from 'vitest'
import { cleanup, render } from '../../test/render'
import { StatusRing } from '../ui/invoice-state-glyph'
import { RowTip } from './RowTip'

afterEach(cleanup)

// 28 Nov 2026: the tags and status chips of the Siparişler, İadeler and Faturalar rows explain themselves with the same
// card as the marks (drawn on the page body, so a table's scroll box cannot cut it), not with the browser's title.
const cardOf = (trigger: Element) => document.getElementById(trigger.getAttribute('aria-describedby')!)!

describe('row tip', () => {
  it('keeps the tag as it is and draws its tip as a body-level tooltip', () => {
    const { host } = render(<RowTip named tip="Açıklama" className="rr-buyer-tag">Etiket</RowTip>)
    const tag = host.querySelector<HTMLElement>('.rr-buyer-tag')!
    expect(tag.tagName).toBe('SPAN')
    expect(tag.textContent).toBe('Etiket')
    expect(tag.tabIndex).toBe(0)
    expect(tag.hasAttribute('title')).toBe(false)
    expect(tag.hasAttribute('aria-label')).toBe(false)
    const card = cardOf(tag)
    expect(card.getAttribute('role')).toBe('tooltip')
    expect(card.parentElement).toBe(document.body)
    expect(host.contains(card)).toBe(false)
    expect(card.hidden).toBe(true)
    act(() => tag.click())
    expect(card.hidden).toBe(false)
    expect(card.textContent).toBe('Açıklama')
    act(() => tag.click())
    expect(card.hidden).toBe(true)
  })

  it('opens under the element with its left edge at the element, inside the window, or above it near the bottom', () => {
    const { host } = render(<RowTip named tip="Açıklama" className="rr-buyer-tag">Etiket</RowTip>)
    const tag = host.querySelector<HTMLElement>('.rr-buyer-tag')!
    const rect = (left: number, top: number) => { tag.getBoundingClientRect = () => ({ left, top, right: left + 60, bottom: top + 20, width: 60, height: 20, x: left, y: top, toJSON: () => ({}) }) }
    const card = cardOf(tag)
    rect(300, 100)
    act(() => tag.click())
    expect(card.style.left).toBe('300px')
    expect(card.style.top).toBe('128px')
    expect(card.className).not.toContain('is-above')
    act(() => tag.click())
    rect(2, window.innerHeight - 40)
    act(() => tag.click())
    expect(card.style.left).toBe('12px')
    expect(card.className).toContain('is-above')
  })

  it('opens from the keyboard (Enter) and closes with Escape', () => {
    const { host } = render(<RowTip tip="Açıklama" className="rr-omark">i</RowTip>)
    const mark = host.querySelector<HTMLElement>('.rr-omark')!
    act(() => { mark.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })) })
    expect(cardOf(mark).hidden).toBe(false)
    act(() => { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) })
    expect(cardOf(mark).hidden).toBe(true)
  })

  it('gives a failed invoice status ring its reason as a body-level tooltip and keeps the ring\'s own name', () => {
    const { host } = render(<StatusRing kind="failed" progress={0.66} label="Fatura İletilemedi" title="Sağlayıcı yanıt vermedi" detail="Hata" />)
    const ring = host.querySelector<HTMLElement>('.status-ring')!
    expect(ring.className).toContain('is-failed')
    expect(ring.getAttribute('role')).toBe('status')
    expect(ring.getAttribute('aria-label')).toBe('Fatura İletilemedi')
    expect(ring.hasAttribute('title')).toBe(false)
    expect(ring.querySelector('strong')?.textContent).toBe('Fatura İletilemedi')
    expect(cardOf(ring).textContent).toBe('Sağlayıcı yanıt vermedi')
    expect(host.contains(cardOf(ring))).toBe(false)
    // Without a reason there is no card at all.
    const plain = render(<StatusRing kind="done" progress={1} label="Faturası Mevcut" />).host.querySelector('.status-ring')!
    expect(plain.hasAttribute('aria-describedby')).toBe(false)
  })
})
