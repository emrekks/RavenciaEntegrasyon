import { describe, expect, it } from 'vitest'
import { testConnection } from '../../../test/connection'
import { connectionCreatedFeedback, connectionStateLabel, firstSendLabel, waitingWriteState } from './connection-opening'
import { priceStockWriteState } from './integration-helpers'

const store = (overrides: Partial<ReturnType<typeof testConnection>>) => testConnection({ id: 'c1', platformCode: 'N11', ...overrides })
const failed = (fields: string[], retriesItself: boolean) => ({ passed: false, code: 'N11_CREDENTIALS_REJECTED', message: 'N11 anahtarı reddetti.', fields, retriesItself })

describe('connection opening texts', () => {
  it('says where a store that opens by itself stands, and leaves every other status as it is', () => {
    expect(connectionStateLabel(store({ status: 'DRAFT', opensItself: true, hasCredential: false }))).toBe('API Bilgisi Bekleniyor')
    expect(connectionStateLabel(store({ status: 'DRAFT', opensItself: true }))).toBe('Deneniyor')
    expect(connectionStateLabel(store({ status: 'DRAFT', opensItself: true, lastErrorCode: 'REMOTE_TIMEOUT' }))).toBe('Henüz Açılmadı')
    expect(connectionStateLabel(store({ status: 'VERIFIED', opensItself: true }))).toBe('Açılıyor')
    expect(connectionStateLabel(store({ status: 'DRAFT' }))).toBe('Test Edilmedi')
    expect(connectionStateLabel(store({}))).toBeNull()
  })

  it('tells after Bağlantıyı Oluştur what happened and what is left to do', () => {
    expect(connectionCreatedFeedback('Trendyol', store({ status: 'DRAFT', hasCredential: false })).message).toContain('API bilgilerini girip kaydedin')
    expect(connectionCreatedFeedback('N11', store({ check: { passed: true, code: null, message: null, fields: [], retriesItself: false } })))
      .toMatchObject({ kind: 'success', title: 'Mağaza Bağlandı', message: expect.stringContaining('ürünleri Ürünler sayfasından') })
    expect(connectionCreatedFeedback('N11', store({ status: 'VERIFIED', check: { passed: true, code: null, message: null, fields: [], retriesItself: false } })).message).toContain('birazdan kendiliğinden açılır')
    expect(connectionCreatedFeedback('N11', store({ status: 'DRAFT', check: failed(['credential'], true) })))
      .toMatchObject({ kind: 'warning', message: 'N11 anahtarı reddetti. İşaretli kutuları kontrol edin; yanlışsa düzeltip kaydedin. Panel ilk 24 saat kendisi de yeniden dener.' })
    expect(connectionCreatedFeedback('N11', store({ status: 'DRAFT', check: failed([], false) })).message).toBe('N11 anahtarı reddetti.')
    // A missing permission points at no box; it is retried like any refusal, not every quarter hour.
    expect(connectionCreatedFeedback('Shopify', store({ status: 'DRAFT', check: { ...failed([], true), code: 'SHOPIFY_REQUIRED_READ_SCOPE' } })).message).toContain('Panel ilk 24 saat kendisi de yeniden dener.')
    expect(connectionCreatedFeedback('N11', store({ status: 'DRAFT', check: { ...failed([], true), code: 'REMOTE_TIMEOUT' } })).message).toContain('15 dakikada bir')
  })

  it('shows the waiting switch as on, with what it waits for', () => {
    const off = { configuredEnabled: false, enabled: false, partiallyEnabled: false, blocked: true, disabled: true, label: 'Kapalı' }
    expect(waitingWriteState(off, firstSendLabel({ firstSendState: 'PRODUCTS', firstSendAt: null }))).toMatchObject({ configuredEnabled: true, enabled: true, blocked: false, disabled: false, label: 'İlk okuma bitince başlar' })
    expect(waitingWriteState(off, firstSendLabel({ firstSendState: null, firstSendAt: null }))).toBe(off)
    expect(waitingWriteState(off, firstSendLabel({ firstSendState: 'OFF', firstSendAt: null }))).toBe(off)
    expect(firstSendLabel({ firstSendState: 'SCHEDULED', firstSendAt: '2026-12-31T21:05:00Z' })).toBe('Saat 00:05 başlar')
    expect(firstSendLabel({ firstSendState: 'SCHEDULED', firstSendAt: null })).toBe('Onayınızı bekliyor')
    expect(priceStockWriteState({ masterSwitchOn: true, priceWriteEnabled: false, stockWriteEnabled: false, automaticWritesOpen: false, firstSendWaits: true })).toEqual({ label: 'Bekletiliyor (İlk Gönderim)', tone: 'partial' })
  })
})
