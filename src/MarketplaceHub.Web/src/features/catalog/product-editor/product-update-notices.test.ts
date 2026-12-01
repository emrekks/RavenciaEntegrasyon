import { afterEach, describe, expect, it } from 'vitest'
import { readNotificationHistory } from '../../../shared/notifications'
import { recordProductUpdateNotices } from './product-update-notices'

describe('product update notices', () => {
  afterEach(() => localStorage.clear())

  it('keeps each card value the update sent in the notification center, naming product and marketplace', () => {
    const notice = 'RYP003T (Kadın Haki Kazak) · Trendyol: pazaryerinden oluşturulan yayın profilinde Teslimat Süresi yok; ürün kartındaki 3 gün gönderildi.'
    const count = recordProductUpdateNotices({ jobId: 'job-1', notices: [notice, '  '], skippedVariants: [] }, { productId: 'p-1', productName: 'Kadın Haki Kazak', modelCode: 'RYP003T', platformCode: 'TRENDYOL', connectionId: 'c-1' })
    expect(count).toBe(1)
    const [entry] = readNotificationHistory()
    expect(entry.message).toBe(notice)
    expect(entry.title).toBe('Ürün Kartındaki Değer Gönderildi')
    expect(entry.kind).toBe('info')
    expect(entry.platformCode).toBe('TRENDYOL')
    expect(entry.jobId).toBe('job-1')
    expect(entry.subject?.id).toBe('p-1')
  })

  it('records nothing when the server raised no notice', () => {
    expect(recordProductUpdateNotices(null, { productId: 'p-1', productName: 'Kazak', connectionId: 'c-1' })).toBe(0)
    expect(recordProductUpdateNotices({ jobId: 'job-3', notices: [], skippedVariants: [] }, { productId: 'p-1', productName: 'Kazak', connectionId: 'c-1' })).toBe(0)
    expect(readNotificationHistory()).toHaveLength(0)
  })

  it('names the variants the update left out in one warning, by their options or stock code', () => {
    const message = "Hepsiburada'da henüz ürün olarak yok (HB kodu bağlantısı yok); bu güncellemeye alınmadı. Önce Yayınla ile Hepsiburada'ya gönderin."
    const skippedVariants = [
      { sku: 'RYP003T-04', options: 'Lacivert / 2XL', code: 'HEPSIBURADA_VARIANT_NOT_LISTED', message },
      { sku: 'RYP003T11', options: null, code: 'HEPSIBURADA_VARIANT_NOT_LISTED', message }
    ]
    recordProductUpdateNotices({ jobId: 'job-4', notices: [], skippedVariants }, { productId: 'p-1', productName: 'Kadın Lacivert Kazak', modelCode: 'RYP003T', platformCode: 'HEPSIBURADA', connectionId: 'c-2' })
    const history = readNotificationHistory()
    expect(history).toHaveLength(1)
    expect(history[0].title).toBe('Bazı Varyantlar Gönderilmedi')
    expect(history[0].kind).toBe('warning')
    expect(history[0].message).toBe(`Lacivert / 2XL, RYP003T11: ${message}`)
    expect(history[0].jobId).toBe('job-4')
    expect(history[0].platformCode).toBe('HEPSIBURADA')
  })
})
