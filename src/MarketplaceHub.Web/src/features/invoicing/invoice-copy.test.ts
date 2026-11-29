import { describe, expect, it } from 'vitest'
import { handSetInvoiceStatusPlatforms, localValidationNotice, platformInvoiceCheckAvailable, platformInvoiceCheckUnavailableReason, invoiceAwaitsProviderAnswer, invoiceConfirmResultLabel, invoiceReopenNote, invoiceDetailActionLabel, invoiceEnvironmentLabel, invoiceErrorText, invoiceTypeLabel, manualDeliveryIdempotencyKey, taxpayerStatusLabel, providerAnswerAwaitedStatus, workspaceInvoiceStatusFilterLabel } from './invoice-copy'
import { invoiceStatusFilterOptionLabel } from './invoice-review-copy'
import { reviewMarkFeedback } from './InvoiceReviewMark'
import { invoiceGlyphKind } from '../../shared/ui/invoice-state-glyph'

import { invoiceStatusLabel, invoiceStatusTone } from '../../shared/status-labels'

describe('invoice copy', () => {
  it('names the taxpayer lookup result and shows nothing when no lookup ran', () => {
    expect(taxpayerStatusLabel('REGISTERED')).toBe('e-Fatura Mükellefi')
    expect(taxpayerStatusLabel('NOT_REGISTERED')).toBe('e-Fatura Mükellefi Değil')
    expect(taxpayerStatusLabel('UNKNOWN')).toBe('Sorgulanamadı')
    expect(taxpayerStatusLabel(null)).toBeNull()
  })

  // Scan C-7: "Yerel Doğrula" said "tamamlandı" in green although the check failed.
  it('reads the local validation result from the returned invoice', () => {
    expect(localValidationNotice({ status: 'VALIDATIONFAILED', lastErrorCode: 'SOME_TEST_CODE' })).toEqual([expect.stringMatching(/^Yerel doğrulama başarısız: /u), 'error'])
    expect(localValidationNotice({ status: 'VALIDATION_FAILED', lastErrorCode: null })).toEqual(['Yerel doğrulama başarısız.', 'error'])
    expect(localValidationNotice({ status: 'READY', lastErrorCode: null })).toEqual(['Yerel doğrulama tamamlandı.', 'success'])
  })

  it('names the delivery action after the marketplace, not Trendyol', () => {
    expect(invoiceDetailActionLabel('DELIVER')).toBe('Pazaryerine Fatura Linkini İlet')
    expect(invoiceDetailActionLabel('CANCEL')).toBe('E-Arşiv İptal İsteği Gönder')
    expect(invoiceDetailActionLabel('SOME_NEW_ACTION')).toBe('Some new action')
  })

  it('shows an unreadable E-Faturam answer as awaited, not as an uncertain result', () => {
    expect(invoiceAwaitsProviderAnswer('FATURA_BELIRSIZ', 'EFATURAM_SUBMIT_ANSWER_UNREADABLE')).toBe(true)
    expect(invoiceAwaitsProviderAnswer('UNKNOWN_RESULT', 'EFATURAM_SUBMIT_ANSWER_UNREADABLE')).toBe(true)
    expect(invoiceAwaitsProviderAnswer('FATURA_BELIRSIZ', 'INVOICE_SUBMISSION_TRANSPORT_UNKNOWN')).toBe(false)
    expect(invoiceStatusLabel(providerAnswerAwaitedStatus)).toBe('E-Faturam Cevap Bekleniyor')
    expect(invoiceStatusTone(providerAnswerAwaitedStatus)).toBe('warning')
    expect(invoiceGlyphKind(providerAnswerAwaitedStatus)).toBe('sending')
  })

  it('says per marketplace what "Fatura Bekliyor" does to an order whose invoice was cancelled', () => {
    expect(invoiceReopenNote(['TRENDYOL', 'SHOPIFY'])).toBeNull()
    expect(invoiceReopenNote(['N11'])).toContain('eskisinin yerine geçer')
    expect(invoiceReopenNote(['PAZARAMA'])).not.toContain('PttAVM')
    expect(invoiceReopenNote(['PTTAVM'])).toContain('PttAVM satıcı panelinde')
    expect(invoiceReopenNote(['PTTAVM'])).not.toContain('N11 ve Pazarama')
    expect([...handSetInvoiceStatusPlatforms].sort()).toEqual(['N11', 'PAZARAMA', 'PTTAVM'])
  })

  it('offers a refused or stalled e-Archive cancellation again', () => {
    expect(invoiceDetailActionLabel('CANCEL', 'CANCELLATION_REJECTED')).toBe('E-Arşiv İptalini Yeniden İste')
    expect(invoiceDetailActionLabel('CANCEL', 'CANCELLATION_PENDING')).toBe('E-Arşiv İptalini Yeniden İste')
    expect(invoiceDetailActionLabel('CANCEL', 'COMPLETED')).toBe('E-Arşiv İptal İsteği Gönder')
  })

  it('shows Turkish text for the preview codes', () => {
    expect(invoiceEnvironmentLabel('PRODUCTION')).toBe('Canlı')
    expect(invoiceEnvironmentLabel('STAGE')).toBe('Test')
    expect(invoiceTypeLabel('EARSIVFATURA')).toBe('e-Arşiv Fatura')
    expect(invoiceTypeLabel('TEMELFATURA')).toBe('e-Fatura (Temel)')
    expect(invoiceConfirmResultLabel('QUEUED')).toBe('Sırada')
    expect(invoiceConfirmResultLabel('CONFLICT')).toBe('Eşzamanlı Değişiklik')
  })

  it('explains a known error code and labels an unknown one', () => {
    expect(invoiceErrorText('EFATURAM_OPERATION_FORBIDDEN')).toContain('yetkili değil')
    expect(invoiceErrorText('SOMETHING_NEW')).toBe('Hata kodu: SOMETHING_NEW')
    expect(invoiceErrorText(null)).toBe('Yok')
  })

  it('offers the adjustment state as "Düzeltme Gerekiyor" in the filter', () => {
    expect(workspaceInvoiceStatusFilterLabel('FATURA_DUZELTME_GEREKLI')).toBe('Düzeltme Gerekiyor')
    expect(workspaceInvoiceStatusFilterLabel('FATURA_BEKLIYOR')).toBe('Fatura Bekliyor')
    expect(invoiceStatusLabel('FATURA_DUZELTME_GEREKLI')).toBe('Fatura Düzeltme Gerekli')
    expect(invoiceStatusTone('FATURA_DUZELTME_GEREKLI')).toBe('warning')
  })

  it('names İncelenecekler reasons and the marked rows in its Fatura Durumu filter', () => {
    expect(invoiceStatusFilterOptionLabel('REVIEW:delivery-failed')).toBe('Fatura İletilemedi')
    expect(invoiceStatusFilterOptionLabel('REVIEW:shopify-unconfirmed')).toBe('İncelenecek')
    expect(invoiceStatusFilterOptionLabel('REVIEW:fully-returned')).toBe('İade Edildi, Fatura Kesilmez')
    expect(invoiceStatusFilterOptionLabel('REVIEW:return-document')).toBe('İade Belgesi Gerekli')
    expect(invoiceStatusFilterOptionLabel('REVIEW_MARKED')).toBe('Çözüldü Olarak İşaretlenenler')
    expect(invoiceStatusFilterOptionLabel('FATURA_DUZELTME_GEREKLI')).toBe('Düzeltme Gerekiyor')
  })

  it('tells the owner which rows moved on since he looked, instead of marking them', () => {
    expect(reviewMarkFeedback({ marked: 2, skipped: 0, changed: 0 })).toEqual(['2 satır çözüldü olarak işaretlendi. Fatura durumu değişmedi.', 'success'])
    expect(reviewMarkFeedback({ marked: 1, skipped: 0, changed: 1 })).toEqual(['1 satır çözüldü olarak işaretlendi. 1 satırın durumu değişti, yeniden bakın; işaretlenmedi.', 'info'])
  })

  it('gives every manual delivery attempt its own key, so a retry after a second failure is queued again', () => {
    const first = manualDeliveryIdempotencyKey('doc-1')
    const second = manualDeliveryIdempotencyKey('doc-1')
    expect(first).toMatch(/^manual-invoice-delivery:doc-1:[0-9a-f-]{36}$/)
    expect(second).not.toBe(first)
  })

  it('keeps the platform invoice check visible but disabled with its reason on Pazarama, which cannot read a link back', () => {
    expect(platformInvoiceCheckAvailable('PAZARAMA')).toBe(false)
    expect(platformInvoiceCheckUnavailableReason('PAZARAMA')).toContain('Pazarama')
    for (const platform of ['TRENDYOL', 'HEPSIBURADA', 'N11', 'PTTAVM', 'SHOPIFY']) expect(platformInvoiceCheckAvailable(platform)).toBe(true)
  })
})
