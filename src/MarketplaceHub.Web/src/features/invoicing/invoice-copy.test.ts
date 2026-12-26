import { describe, expect, it } from 'vitest'
import {
  handSetInvoiceStatusPlatforms,
  localValidationNotice,
  platformInvoiceCheckAvailable,
  platformInvoiceCheckUnavailableReason,
  invoiceAwaitsProviderAnswer,
  invoiceReopenNote,
  invoiceDetailActionLabel,
  invoiceDeliveryTypeLabel,
  invoiceDocumentTypeLabel,
  invoiceSequencePurposeLabel,
  invoiceEnvironmentLabel,
  invoiceErrorText,
  invoiceTypeLabel,
  manualDeliveryIdempotencyKey,
  providerAnswerAwaitedStatus,
  uncertainManualDeliveryNote,
  workspaceInvoiceStatusFilterLabel
} from './invoice-copy'
import { manualInvoiceDeliveryActionLabel } from './invoice-workspace-model'
import { invoiceStatusFilterOptionLabel, reviewReasonLabel, reviewReasonLabels, reviewReasonTable } from './invoice-review-copy'
import { invoiceWorkspaceStatus } from './invoice-workspace-status'
import { reviewMarkFeedback } from './InvoiceReviewMark'
import { invoiceGlyphKind } from '../../shared/ui/invoice-state-glyph'

import { invoiceStatusLabel, invoiceStatusTone } from '../../shared/status-labels'

describe('invoice copy', () => {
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
    expect(uncertainManualDeliveryNote('N11')).toContain('aynı fatura linki yeniden gönderilecek')
    expect(uncertainManualDeliveryNote('TRENDYOL')).toContain('belge yeniden gönderilmeyecek')
    expect(manualInvoiceDeliveryActionLabel('UNKNOWN', 'PTTAVM')).toBe('Kontrol Et ve Tekrar İlet')
    expect(manualInvoiceDeliveryActionLabel('UNKNOWN', 'TRENDYOL')).toBe('Sonucu Denetle')
    // 73-1: a cancelled order's link is only read back, never sent again.
    expect(uncertainManualDeliveryNote('N11')).toContain('iptal edilmiş siparişte gönderilmez')
    expect(uncertainManualDeliveryNote('N11', true)).toContain('belge yeniden gönderilmeyecek')
    expect(manualInvoiceDeliveryActionLabel('UNKNOWN', 'PTTAVM', true)).toBe('Sonucu Denetle')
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
  })

  it('explains a known error code and labels an unknown one', () => {
    expect(invoiceErrorText('EFATURAM_OPERATION_FORBIDDEN')).toContain('yetkili değil')
    expect(invoiceErrorText('SOMETHING_NEW')).toBe('Hata kodu: SOMETHING_NEW')
    expect(invoiceErrorText(null)).toBe('Yok')
  })

  it('offers the adjustment state as "Düzeltme Gerekiyor" in the filter', () => {
    expect(workspaceInvoiceStatusFilterLabel('FATURA_DUZELTME_GEREKLI')).toBe('Düzeltme Gerekiyor')
    expect(workspaceInvoiceStatusFilterLabel('FATURA_BEKLIYOR')).toBe('Fatura Bekliyor')
    // 8 Dec 2026: the refused group also holds the buyer-rejected (105) rows, which show "Alıcı Reddetti" themselves.
    expect(workspaceInvoiceStatusFilterLabel('FATURA_REDDEDILDI')).toBe('Fatura Oluşturulamadı ya da Alıcı Reddetti')
    const buyer = invoiceWorkspaceStatus({ invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: false, invoiceErrorCode: 'REMOTE_STATUS_105', invoiceProblem: 'creation-refused' })
    expect([invoiceStatusLabel(buyer.value), buyer.tone, invoiceGlyphKind(buyer.value)]).toEqual(['Alıcı Reddetti', 'danger', 'failed'])
    expect(invoiceStatusLabel(invoiceWorkspaceStatus({ invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: false, invoiceErrorCode: 'REMOTE_STATUS_405' }).value)).toBe('Fatura Oluşturulamadı')
    expect(invoiceStatusLabel('FATURA_DUZELTME_GEREKLI')).toBe('Fatura Düzeltme Gerekli')
    expect(invoiceStatusTone('FATURA_DUZELTME_GEREKLI')).toBe('warning')
  })

  it('names İncelenecekler reasons and the marked rows in its Fatura Durumu filter', () => {
    // The options read as the rows' one-line reasons.
    for (const [reason, label] of Object.entries(reviewReasonLabels)) expect(invoiceStatusFilterOptionLabel(`REVIEW:${reason}`)).toBe(label)
    expect(invoiceStatusFilterOptionLabel('REVIEW:shopify-unconfirmed')).toBe('Faturalandığı Bilinmiyor')
    expect(invoiceStatusFilterOptionLabel('REVIEW_MARKED')).toBe('Çözüldü Olarak İşaretlenenler')
    expect(['TAM_IPTAL', 'KISMI_IPTAL', 'TAM_IADE', 'KISMI_IADE'].map(chip => invoiceStatusFilterOptionLabel(`CHIP:${chip}`))).toEqual(['Tam İptal', 'Kısmi İptal', 'Tam İade', 'Kısmi İade'])
    expect(invoiceStatusFilterOptionLabel('FATURA_DUZELTME_GEREKLI')).toBe('Düzeltme Gerekiyor')
  })

  // Owner, 29 Nov 2026 ("nedenini açıkça söylemiyor"): a reason never repeats a status label and never shows a raw code.
  it('gives every İncelenecekler reason a line of its own, not a status label and not a code', () => {
    // Owner, 1 Dec 2026: no 'fully-returned' reason any more; such an order is in "İptal ve İade", not in İncelenecekler.
    const reasons = ['delivery-failed', 'retries-stopped', 'result-unknown', 'review-required', 'adjustment-required', 'creation-refused', 'shopify-unconfirmed', 'return-document', 'replaced-invoice-found']
    expect(Object.keys(reviewReasonLabels).toSorted()).toEqual(reasons.toSorted())
    const statuses = [
      'FATURA_PLATFORMA_AKTARILMADI',
      'FATURA_BELIRSIZ',
      'FATURA_REDDEDILDI',
      'FATURA_DUZELTME_GEREKLI',
      'FATURA_INCELENECEK',
      'IADE_EDILDI_FATURA_KESILMEZ',
      'FATURA_KESILDI',
      'FATURA_KONTROLDE',
      'FATURA_BEKLIYOR',
      'MANUAL_REVIEW',
      'REJECTED',
      'MARKETPLACE_FAILED'
    ]
    const statusLabels = new Set(statuses.flatMap(status => [invoiceStatusLabel(status), workspaceInvoiceStatusFilterLabel(status)]).map(label => label.toLocaleLowerCase('tr-TR')))
    for (const label of ['İncelenecek', 'İade Belgesi Gerekli', 'İletim Denemeleri Durdu', 'Fatura İnceleme Gerekiyor']) statusLabels.add(label.toLocaleLowerCase('tr-TR'))
    for (const reason of reasons) {
      const line = reviewReasonLabel(reason)
      expect(statusLabels.has(line.toLocaleLowerCase('tr-TR')), `${reason}: ${line}`).toBe(false)
      expect(line).not.toMatch(/\b[A-Z]{2,}_[A-Z0-9_]{3,}\b/)
      expect(line.length).toBeLessThanOrEqual(36)
    }
  })

  // Review 29 Nov 2026: the row's status and its reason come from one table and never contradict each other.
  it('pairs each reason with a status that agrees with it', () => {
    const pairs = Object.fromEntries(Object.entries(reviewReasonTable).map(([key, row]) => [key, [invoiceStatusLabel(row.status), row.reason]]))
    expect(pairs).toEqual({
      'delivery-failed': ['Fatura İletilemedi', 'Kesildi, Pazaryerine Ulaşmadı'],
      'retries-stopped': ['Fatura İletilemedi', 'Otomatik Gönderim Denemeleri Bitti'],
      'result-unknown': ['Fatura Sonucu Belirsiz', 'Kesilip Kesilmediği Netleşmedi'],
      'review-required': ['Fatura İnceleme Gerekiyor', 'Kesildi, İncelemeniz Bekleniyor'],
      'adjustment-required': ['Fatura Düzeltme Gerekli', 'Faturadan Sonra İptal ya da İade'],
      'creation-refused': ['Fatura Oluşturulamadı', 'Hiçbir Fatura Kesilmedi'],
      'shopify-unconfirmed': ['İncelenecek', 'Faturalandığı Bilinmiyor'],
      'return-document': ['Faturası Mevcut', 'Faturalı Ürünler İade Edildi'],
      'replaced-invoice-found': ['Faturası Mevcut', 'Eski Fatura da Kesilmiş Görünüyor']
    })
    const notCreated = /Oluşturulamadı|Kesilmedi|Kesilmez/
    const created = /^Kesildi|Faturası Mevcut|Faturalı|Faturadan Sonra|İletilemedi/
    for (const [reason, [label, line]] of Object.entries(pairs)) {
      const says = `${label}, ${line}`
      expect(notCreated.test(says) && created.test(label) || notCreated.test(label) && created.test(line), `${reason}: ${says}`).toBe(false)
    }
    // The row shows exactly the table's status for a refused/review label in each problem state (display only).
    for (const raw of ['FATURA_REDDEDILDI', 'MANUAL_REVIEW']) {
      for (const problem of ['delivery-failed', 'retries-stopped', 'result-unknown', 'review-required']) {
        expect(invoiceWorkspaceStatus({ invoiceStatus: raw, canCreateInvoice: false, invoiceProblem: problem }).value, `${raw} ${problem}`).toBe(reviewReasonTable[problem].status)
      }
      expect(invoiceWorkspaceStatus({ invoiceStatus: raw, canCreateInvoice: false, invoiceProblem: 'creation-refused' }).value).toBe(raw)
    }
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

describe('the codes of the invoice record page', () => {
  it('reads every sequence purpose in words and leaves an unknown one as it is', () => {
    expect(['SALE', 'ADJUSTMENT', 'REPLACED', 'SHOPIFY_MANUAL'].map(invoiceSequencePurposeLabel)).toEqual(['Satış Faturası', 'Düzeltme Faturası', 'Yenisiyle Değiştirilen Kayıt', 'Elle Takip Edilen Shopify Faturası'])
    expect(invoiceSequencePurposeLabel('NEW_PURPOSE')).toBe('NEW_PURPOSE')
  })

  it('names the delivery and document types', () => {
    expect(invoiceDeliveryTypeLabel('LINK')).toBe('Fatura Bağlantısı')
    expect(invoiceDeliveryTypeLabel('OTHER')).toBe('OTHER')
    expect(['PDF', 'URL', 'MANUAL_UPLOAD'].map(invoiceDocumentTypeLabel)).toEqual(['PDF Belgesi', 'Fatura Bağlantısı', 'Elle Yüklenen Fatura Belgesi'])
  })
})
