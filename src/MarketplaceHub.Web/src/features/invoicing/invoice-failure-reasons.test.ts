import { describe, expect, it } from 'vitest'
import { hasInvoiceFailureReason, invoiceFailureGuidance, invoiceFailureReason } from './invoice-failure-reasons'
import { reviewReasonLabel } from './invoice-review-copy'

describe('invoice failure reasons', () => {
  // 17 Dec 2026 (second review): a read whose tries are used up leaves the invoice as it is, so "wait" alone would have the owner wait for nothing.
  it('tells an invoice that is being read to wait, and what to do when the read never answers', () => {
    expect(invoiceFailureReason('INVOICE_SUBMISSION_OUTCOME_BEING_READ')).toContain('kontrol bitmeden yeniden kesmeyin')
    const guidance = invoiceFailureGuidance('INVOICE_SUBMISSION_OUTCOME_BEING_READ')
    expect(guidance).toContain('kendiliğinden güncellenir')
    expect(guidance).toContain('İşlem Takibi’nde bu faturanın “Fatura Durumu” işini yeniden deneyin')
    expect(guidance).not.toMatch(/yeniden (gönder|kes)/iu)
  })

  it('explains the fiscal gates that stop an invoice before it reaches the provider', () => {
    expect(invoiceFailureReason('EINVOICE_RECIPIENT_REQUIRES_EFATURA')).toContain('e-Fatura mükellefi')
    expect(invoiceFailureReason('INVOICE_EXPORT_FLOW_REQUIRED')).toContain('Mikro ihracat')
    expect(invoiceFailureReason('INVOICE_ADJUSTMENT_FLOW_UNAVAILABLE')).toBe('Panel iade ya da düzeltme faturası kesmez.')
    expect(invoiceFailureReason('EFATURAM_RECIPIENT_TAX_ID_INVALID')).toContain('kontrol hanesi')
    expect(invoiceFailureGuidance('INVOICE_REPLACED_DRAFT_AT_PROVIDER', true)).toContain('Eski Faturayı Kullan')
    expect(invoiceFailureGuidance('INVOICE_REPLACED_DRAFT_AT_PROVIDER', false)).not.toContain('Eski Faturayı Kullan')
    expect(invoiceFailureGuidance('EINVOICE_RECIPIENT_REQUIRES_EFATURA')).toContain('manuel fatura')
    expect(invoiceFailureReason('EINVOICE_RECIPIENT_REVIEW_REQUIRED')).toContain('mükellef sorgusu yapılamadı')
    expect(invoiceFailureReason('EINVOICE_TARGET_ALIAS_UNRESOLVED')).toContain('etiket')
    expect(invoiceFailureReason('EINVOICE_TAXPAYER_CONFLICT')).toContain('kesilmedi')
    expect(invoiceFailureReason('EINVOICE_TAXPAYER_STATUS_CHANGED')).toContain('gönderilmedi')
    expect(invoiceFailureGuidance('EINVOICE_RECIPIENT_REVIEW_REQUIRED')).toContain('manuel fatura')
    // 16 Nov 2026: an unclear Hepsiburada buyer, and a company VKN sent to 11111111111, stop the invoice.
    expect(invoiceFailureReason('EFATURAM_RECIPIENT_KIND_UNKNOWN')).toContain('fatura kesilmedi')
    expect(invoiceFailureReason('EFATURAM_RECIPIENT_PLACEHOLDER_FOR_CORPORATE')).toContain('11111111111')
    expect(invoiceFailureGuidance('EFATURAM_RECIPIENT_KIND_UNKNOWN')).toContain('manuel belge')
    expect(invoiceFailureGuidance('EFATURAM_RECIPIENT_PLACEHOLDER_FOR_CORPORATE')).toContain('manuel belge')
    // 27 Nov 2026: an order whose micro-export kind is unknown waits; its type is not guessed.
    expect(invoiceFailureReason('INVOICE_MICRO_EXPORT_UNKNOWN')).toContain('tahmin edilmedi')
    expect(invoiceFailureGuidance('INVOICE_MICRO_EXPORT_UNKNOWN')).toContain('manuel belge')
  })

  it('explains provider refusals that left nothing at the provider', () => {
    expect(invoiceFailureReason('EFATURAM_SIGNIN_UNAVAILABLE')).toContain('fatura gönderilmedi')
    expect(invoiceFailureReason('EFATURAM_OPERATION_FORBIDDEN')).toContain('yetkili değil')
    expect(invoiceFailureReason('CAPABILITY_NOT_VERIFIED')).toContain('izni kapalı')
  })

  // 8 Dec 2026: E-Faturam status 105, the buyer rejected the commercial invoice; no retry, a manual document is the way on.
  it('says what the owner can do with a commercial invoice the buyer rejected', () => {
    expect(invoiceFailureReason('REMOTE_STATUS_105')).toContain('alıcı ticari faturaya ret yanıtı verdi')
    expect(hasInvoiceFailureReason('REMOTE_STATUS_105')).toBe(true)
    expect(invoiceFailureGuidance('REMOTE_STATUS_105')).toContain('Manuel Fatura Ekle')
    expect(invoiceFailureGuidance('REMOTE_STATUS_105')).toContain('Panel bu sipariş için yeni fatura kesmez.')
    expect(invoiceFailureGuidance('REMOTE_STATUS_105')).not.toMatch(/tekrar dene/i)
    // İncelenecekler's one-line reason: issued and rejected, never "Hiçbir Fatura Kesilmedi"; other refusals keep theirs.
    expect(reviewReasonLabel('creation-refused', 'REMOTE_STATUS_105')).toBe('Kesildi, Alıcı Reddetti')
    expect(reviewReasonLabel('creation-refused', 'REMOTE_STATUS_405')).toBe('Hiçbir Fatura Kesilmedi')
    expect(reviewReasonLabel('creation-refused')).toBe('Hiçbir Fatura Kesilmedi')
  })

  it('says an invoice number or ETTN another invoice holds stopped the invoice without sending it again (VERITABANI-DAGITIM-11)', () => {
    expect(invoiceFailureReason('INVOICE_PROVIDER_IDENTITY_TAKEN')).toContain('yeniden gönderilmedi')
  })

  it('says why an issued invoice was not sent to the marketplace by itself', () => {
    for (const code of ['PLATFORM_UNSUPPORTED', 'LINK_MISSING', 'WRITES_OFF', 'CONNECTION_NOT_LIVE', 'CONNECTION_WRITES_OFF', 'PACKAGE_MISSING', 'SHOPIFY_SCOPE_MISSING'])
      expect(invoiceFailureReason(`INVOICE_AUTO_DELIVERY_${code}`)).toMatch(/^Pazaryerine gönderilmedi: /)
    expect(invoiceFailureReason('INVOICE_AUTO_DELIVERY_CONNECTION_WRITES_OFF')).toContain('dış yazma kapalı')
  })

  // Owner, 29 Nov 2026: an unknown code may be a creation failure as well as a delivery one, so the fallback is neutral.
  it('keeps the raw code visible for codes without a text, neutrally', () => {
    expect(invoiceFailureReason('SOMETHING_NEW')).toBe('Fatura işlemi tamamlanamadı (SOMETHING_NEW).')
    expect(hasInvoiceFailureReason('SOMETHING_NEW')).toBe(false)
    expect(hasInvoiceFailureReason('EFATURAM_REQUEST_REJECTED')).toBe(true)
    expect(hasInvoiceFailureReason(null)).toBe(false)
    expect(invoiceFailureReason(null)).toBe('Ayrıntılar için faturayı açın.')
  })
})
