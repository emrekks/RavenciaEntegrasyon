import { afterEach, describe, expect, it } from 'vitest'
import { cleanup, render } from '../../test/render'
import { ManualResendTag } from './orders/ManualResendShipDialog'
import { ReturnRequestTag } from './returns/return-request-tag'

afterEach(cleanup)

// 28 Nov 2026: the tags of the Siparişler and İadeler rows explain themselves with the shared card (drawn on the page body,
// so a table's scroll box cannot cut it), not with the browser's title.
describe('row tags with a tip', () => {
  it.each([
    ['the manual resend tag', <ManualResendTag key="m" resend={{ shipped: false }} />, 'Elle Eklendi', 'Elle eklenen yeniden gönderim · kargoya verilmesi bekleniyor'],
    ['the return exchange request tag', <ReturnRequestTag key="r" customerRequest="CHANGE" />, 'Değişim Talebi', 'Müşteri ürünün değişimini istedi'],
  ])('%s has its text as a body-level tooltip', (_name, element, text, tip) => {
    const { host } = render(element)
    const tag = host.querySelector('.rr-buyer-tag')!
    const card = document.getElementById(tag.getAttribute('aria-describedby')!)!
    expect(tag.textContent).toBe(text)
    expect(tag.hasAttribute('title')).toBe(false)
    expect(card.textContent).toBe(tip)
    expect(card.getAttribute('role')).toBe('tooltip')
    expect(host.contains(card)).toBe(false)
  })
})
