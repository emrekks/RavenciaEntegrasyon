import { describe, expect, it } from 'vitest'
import type { BackgroundRunDetail } from './background-runs'
import { noticeRunId } from './notice-run-id'
import { runRows, settledSentence, type RunItem } from './run-results'

const invoice = (patch: Partial<NonNullable<RunItem['invoice']>> = {}): NonNullable<RunItem['invoice']> => ({ outcome: 'DELIVERED', settledLater: false, deliveryOnly: false, amount: 1249.9, currency: 'TRY', invoiceNumber: 'ORN1', issuedAt: '2026-12-29T19:32:00Z',
  reason: null, nextStep: null, firstReason: null, markedAt: null, ...patch })
const item = (id: string, patch: Partial<RunItem> = {}): RunItem => ({ id, subjectId: `s-${id}`, label: `1040000000${id}`, platformCode: 'TRENDYOL', status: 'SUCCEEDED', jobId: `job-${id}`, message: null, completedAt: null, invoice: null, ...patch })
const detail = (items: RunItem[], kind = 'INVOICE_ISSUE') => ({ run: { id: 'r', kind, title: '', status: 'COMPLETED' }, items }) as unknown as BackgroundRunDetail

describe('the records of a bulk run', () => {
  it('reads the run id from the notice key', () => {
    expect(noticeRunId('background-run:0190a1b2c3d4e5f60718293a4b5c6d7e')).toBe('0190a1b2c3d4e5f60718293a4b5c6d7e')
    expect(noticeRunId('new-orders:1')).toBeNull()
    expect(noticeRunId('background-run:../jobs')).toBeNull()
  })

  it('puts the problem first with why, what to do and the way to its invoice, job and order', () => {
    const rows = runRows(detail([item('1', { invoice: invoice() }), item('2', { status: 'FAILED', invoice: invoice({ outcome: 'NOT_ISSUED', invoiceNumber: null, issuedAt: null,
      reason: 'Fatura oluşturulamadı, hiçbir fatura kesilmedi. Neden: E-Faturam isteği reddetti.', nextStep: 'Nedenini düzeltin.' }) })]))
    expect(rows.map(row => [row.group, row.result, row.amount])).toEqual([['failed', 'Kesilmedi', '₺1.249,90'], ['done', 'Kesildi ve İletildi', '₺1.249,90']])
    expect(rows[0].facts).toEqual([{ label: 'Neden', value: 'Fatura oluşturulamadı, hiçbir fatura kesilmedi. E-Faturam isteği reddetti.' }, { label: 'Ne Yapmalı', value: 'Nedenini düzeltin.' }])
    expect(rows[0].links).toEqual([{ label: 'Faturaya Git', href: '/invoices?tab=ALL&q=10400000002' }, { label: 'İşe Git', href: '/jobs?ara=job-2' }, { label: 'Siparişe Git', href: '/orders?search=10400000002' }])
    expect(settledSentence(rows)).toBeNull()
  })

  it('never shows an invoice issued since as failed', () => {
    const rows = runRows(detail([item('1', { invoice: invoice() }), item('2', { status: 'FAILED', message: 'Fatura kesilmedi.', invoice: invoice({ settledLater: true }) })]))
    expect(rows.map(row => [row.id, row.group, row.result])).toEqual([['2', 'done', 'Sonradan Çözüldü'], ['1', 'done', 'Kesildi ve İletildi']])
    expect(rows[0].facts.slice(0, 2)).toEqual([{ label: 'Şimdi', value: 'Fatura kesildi ve pazaryerine iletildi.' }, { label: 'İlk Denemede', value: 'Fatura kesilmedi.' }])
    // The invoice keeps the date of its first try, so the row does not call it the time it was issued.
    expect(rows[0].facts.at(-1)?.label).toBe('Fatura Tarihi')
    expect(settledSentence(rows)).toBe('1 fatura sonradan tamamlandı; bekleyen sorun yok.')
    expect(settledSentence([...rows, { ...rows[1], group: 'check' }])).toBe('1 fatura sonradan tamamlandı.')
  })

  it('keeps an unknown outcome and a marked problem out of the successes', () => {
    const rows = runRows(detail([item('1', { invoice: invoice({ outcome: 'SOMETHING_NEW' }) }), item('2', { invoice: invoice({ outcome: 'NOT_ISSUED', markedAt: '2026-12-30T09:00:00Z', nextStep: 'x' }) })]))
    expect(rows.map(row => [row.id, row.group])).toEqual([['1', 'check'], ['2', 'closed']])
    expect(rows[1].facts.map(fact => fact.label)).not.toContain('Ne Yapmalı')
  })

  it('asks for nothing where no invoice of the panel is due any more, and to check a refused cancellation', () => {
    const rows = runRows(detail(['MANUAL_DOCUMENT', 'NO_INVOICE_DUE', 'CANCELLATION_REJECTED', 'ADJUSTMENT_REQUIRED'].map((outcome, index) => item(String(index), { invoice: invoice({ outcome }) }))))
    expect(rows.map(row => [row.group, row.result])).toEqual([['check', 'İptal Reddedildi'], ['check', 'Düzeltme Gerekli'], ['closed', 'Manuel Fatura Eklendi'], ['closed', 'Fatura Gerekmiyor']])
  })

  it('names a return decision and leads to its return; no job left, no link to it', () => {
    const rows = runRows(detail([item('1'), item('2', { status: 'FAILED', message: 'İade artık karar beklemiyor.', jobId: null })], 'RETURN_BULK_APPROVE'))
    expect(rows.map(row => [row.group, row.result, row.amount])).toEqual([['failed', 'Tamamlanamadı', null], ['done', 'Kabul Edildi', null]])
    expect(rows[0].facts).toEqual([{ label: 'Neden', value: 'İade artık karar beklemiyor.' }])
    expect(rows[0].links).toEqual([{ label: 'İadeye Git', href: '/returns/s-2' }])
  })
})
