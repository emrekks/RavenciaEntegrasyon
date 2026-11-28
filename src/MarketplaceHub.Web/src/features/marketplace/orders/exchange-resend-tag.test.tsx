import { afterEach, describe, expect, it } from 'vitest'
import { cleanup, render } from '../../../test/render'
import { ExchangeResendTag, exchangeNoPackageNote, exchangeResendStatus, exchangeResendTitle } from './exchange-resend-tag'
import { exchangeShipText, exchangeUnshipText } from './ExchangeResendShipDialog'

afterEach(cleanup)

// Owner, 18 Nov 2026: an order the Yeniden Gönderimler tab lists for an exchange reads "Değişim"; others show nothing.
describe('exchange resend tag', () => {
  it('tags an exchange resend with its package in the hover, and nothing for another order', () => {
    const { host } = render(<><ExchangeResendTag resend={{ packageId: '28717254', cargoProviderName: 'Aras Kargo', cargoTrackingNumber: '7260', shipped: false }} /><ExchangeResendTag resend={null} /></>)
    const tags = host.querySelectorAll('.rr-return-exchange')
    expect(tags).toHaveLength(1)
    expect(tags[0].textContent).toBe('Değişim')
    // The tip is the shared card on the page body (a table's scroll box cannot cut it), not the browser's title.
    expect(tags[0].hasAttribute('title')).toBe(false)
    const card = document.getElementById(tags[0].getAttribute('aria-describedby')!)!
    expect(card.textContent).toBe('Değişim paketi 28717254 · Aras Kargo · 7260')
    expect(card.getAttribute('role')).toBe('tooltip')
    expect(host.contains(card)).toBe(false)
  })

  it('says when only the owner\'s mark lists it, and when the package is with the carrier', () => {
    expect(exchangeResendTitle({ packageId: null, shipped: false })).toContain('Trendyol değişim paketini bildirmedi')
    expect(exchangeResendTitle({ packageId: '1', shipped: true })).toBe('Değişim paketi 1 · kargoya verildi')
  })
})

// Owner, 23 Nov 2026: a tracking number alone is not "handed to the carrier"; the link or the owner's mark is.
describe('exchange resend status', () => {
  it('waits for the carrier until the link comes or the owner marks it', () => {
    expect(exchangeResendStatus({ packageId: '1', cargoTrackingNumber: '7330', shipped: false })).toBe('Kargoya Verilmesi Bekleniyor')
    expect(exchangeResendStatus({ packageId: '1', shipped: true, shippedSource: 'MANUAL' })).toBe('Kargoya Verildi (Elle)')
    expect(exchangeResendStatus({ packageId: '1', shipped: true, shippedSource: 'MARKETPLACE' })).toBe('Kargoya Verildi')
    expect(exchangeResendTitle({ packageId: '1', shipped: true, shippedSource: 'MANUAL' })).toBe('Değişim paketi 1 · kargoya verildi (elle işaretlendi)')
  })
})

// Scan O3 (23 Nov 2026): a Hepsiburada exchange's texts read "Trendyol" (no package note, hover, the mark's dialog).
describe('exchange texts name the marketplace', () => {
  it('names Hepsiburada on a Hepsiburada exchange and keeps Trendyol on a Trendyol one', () => {
    expect(exchangeNoPackageNote('HEPSIBURADA')).toBe('Hepsiburada değişim paketini talepte bildirmez; değişim ürünü kargoya verilince kapanır')
    expect(exchangeNoPackageNote('TRENDYOL')).toBe('Değişim paketi bilgisi Trendyol\'dan gelmedi')
    expect(exchangeResendTitle({ packageId: null, shipped: false }, 'HEPSIBURADA')).not.toContain('Trendyol')
    expect(exchangeResendTitle({ packageId: null, shipped: true, shippedSource: 'MARKETPLACE' }, 'HEPSIBURADA')).toBe('Değişim onaylandı; Hepsiburada değişim paketini talepte bildirmez · kargoya verildi.')
    expect(exchangeShipText('HEPSIBURADA')).toMatch(/^Bu işlem Hepsiburada'ya hiçbir şey göndermez/)
    expect(exchangeUnshipText('TRENDYOL')).toMatch(/^Bu işlem Trendyol'a hiçbir şey göndermez/)
  })
})
