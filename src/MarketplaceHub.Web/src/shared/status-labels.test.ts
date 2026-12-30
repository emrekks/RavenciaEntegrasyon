import { describe, expect, it } from 'vitest'
import { buyerRejectedInvoiceStatus, invoiceStatusLabel, invoiceStatusTone, statusLabel } from './status-labels'

describe('raw lower-case status words', () => {
  it('find their key with plain upper casing (an "i" is not turned into "İ") and name no marketplace', () => {
    expect(statusLabel('waitinginaction')).toBe('Pazaryerinde Karar Bekliyor')
    expect(statusLabel('WaitingInAction')).toBe('Pazaryerinde Karar Bekliyor')
    expect(invoiceStatusLabel('fatura_iptal')).toBe('Fatura İptal')
    expect(invoiceStatusTone('fatura_bekliyor')).toBe('warning')
  })
})

describe('package status enum names', () => {
  it('read the same as their underscored codes', () => {
    expect(statusLabel('READYTOSHIP')).toBe('Kargoya Hazır')
    expect(statusLabel('ONHOLD')).toBe('Beklemede')
    expect(statusLabel('RETURNINTRANSIT')).toBe('İade Taşımada')
    expect(statusLabel('PARTIALLYCANCELLED')).toBe('Kısmi İptal')
  })
})

describe('invoice status labels', () => {
  it('groups invoice states into creating, delivering and failed labels', () => {
    expect(invoiceStatusLabel('FATURA_BEKLIYOR')).toBe('Fatura Bekliyor')
    expect(invoiceStatusLabel('FATURA_ISLENIYOR')).toBe('Fatura İletiliyor')
    expect(invoiceStatusLabel('FATURA_PLATFORMA_BEKLIYOR')).toBe('Fatura İletiliyor')
    expect(invoiceStatusLabel('FATURA_PLATFORMA_AKTARILMADI')).toBe('Fatura İletilemedi')
    // An issued invoice stopped for review is not a refusal; a Shopify order without our invoice link is to be reviewed.
    expect(invoiceStatusLabel('FATURA_INCELEME_GEREKLI')).toBe('İnceleme Gerekli')
    expect(invoiceStatusLabel('FATURA_INCELENECEK')).toBe('İncelenecek')
    // Fatura Takibi off: the order waits for nothing.
    expect(invoiceStatusLabel('FATURA_PANEL_DISINDA')).toBe('Fatura Panel Dışında')
    expect(invoiceStatusTone('FATURA_PANEL_DISINDA')).toBe('neutral')
    expect(invoiceStatusTone('FATURA_INCELEME_GEREKLI')).toBe('warning')
    expect(invoiceStatusTone('FATURA_INCELENECEK')).toBe('warning')
    // 38-2: as the list colours it.
    expect(invoiceStatusTone('FATURA_YENIDEN_DENENECEK')).toBe('info')
    expect(invoiceStatusLabel('MARKETPLACE_FAILED')).toBe('Fatura İletilemedi')
    expect(invoiceStatusLabel('MANUAL_REVIEW')).toBe('Fatura Oluşturulamadı')
    expect(invoiceStatusLabel('REJECTED')).toBe('Fatura Oluşturulamadı')
    expect(invoiceStatusLabel('FATURA_KESILDI')).toBe('Faturası Mevcut')
    expect(invoiceStatusTone('FATURA_PLATFORMA_AKTARILMADI')).toBe('danger')
    expect(invoiceStatusTone('FATURA_REDDEDILDI')).toBe('danger')
    // E-Faturam 105 (display only): issued, rejected by the buyer.
    expect(invoiceStatusLabel(buyerRejectedInvoiceStatus)).toBe('Alıcı Reddetti')
    expect(invoiceStatusTone(buyerRejectedInvoiceStatus)).toBe('danger')
    expect(invoiceStatusTone('FATURA_ISLENIYOR')).toBe('info')
  })

  it('shows a lost provider answer as uncertain, not as a failed invoice', () => {
    expect(invoiceStatusLabel('FATURA_BELIRSIZ')).toBe('Fatura Sonucu Belirsiz')
    expect(invoiceStatusLabel('UNKNOWN_RESULT')).toBe('Fatura Sonucu Belirsiz')
    expect(invoiceStatusTone('FATURA_BELIRSIZ')).toBe('warning')
    expect(statusLabel('FATURA_BELIRSIZ')).toBe('Fatura Sonucu Belirsiz')
  })

  it('names invoices that need an adjustment and links that must be removed', () => {
    expect(invoiceStatusLabel('ADJUSTMENT_REQUIRED')).toBe('Fatura Düzeltme Gerekli')
    expect(invoiceStatusTone('ADJUSTMENT_REQUIRED')).toBe('warning')
    expect(statusLabel('REVOCATION_REQUIRED')).toBe('Pazaryerinden Kaldırılmalı')
  })

  it('shows a marketplace invoice awaiting reconciliation as issued and successful', () => {
    expect(invoiceStatusLabel('FATURA_KONTROLDE')).toBe('Faturası Mevcut')
    expect(invoiceStatusTone('FATURA_KONTROLDE')).toBe('success')
  })

  it('translates invoice workspace values returned in English', () => {
    expect(statusLabel('None')).toBe('Yok')
    expect(statusLabel('NotInvoiced')).toBe('Fatura Kesilmedi')
    expect(statusLabel('Not Sent')).toBe('Gönderilmedi')
    expect(statusLabel('Invoiced')).toBe('Fatura Kesildi')
    expect(statusLabel('Remote Present Unmatched')).toBe('Pazaryerinde Mevcut, Eşleşmedi')
    expect(statusLabel('REMOTE_PRESENT_UNMATCHED')).toBe('Pazaryerinde Mevcut, Eşleşmedi')
    expect(statusLabel('Delivered')).toBe('Teslim Edildi')
  })

  it('cases an English code without a label in English, so its I stays an I', () => {
    expect(statusLabel('SOME_IMPORT_SUBMITTED')).toBe('Some Import Submitted')
    expect(statusLabel('ÜRÜN_BİLGİLERİ_EKSİK_YENİ')).toBe('Ürün Bilgileri Eksik Yeni')
  })
})

describe('one name per invoice and return state', () => {
  it('names a package invoice state as the invoice screens do, wherever statusLabel shows it', () => {
    for (const code of ['FATURA_ISLENIYOR', 'FATURA_DOGRULANAMADI', 'FATURA_KESILDI', 'FATURA_REDDEDILDI', 'FATURA_IPTAL', 'FATURA_PLATFORMA_AKTARILMADI'])
      expect(statusLabel(code)).toBe(invoiceStatusLabel(code))
    expect(statusLabel('FATURA_ISLENIYOR')).toBe('Fatura İletiliyor')
    expect(statusLabel('FATURA_DOGRULANAMADI')).toBe('Fatura Bekliyor')
  })

  it('labels a return waiting for the customer to ship it', () => {
    expect(statusLabel('AWAITING_SHIPMENT')).toBe('Kargo Bekliyor')
  })
})
