import { describe, expect, it } from 'vitest'
import { bulkInvoiceNotice, followPendingInvoices, invoiceReadState, jobReadState, openInvoiceNotices, type BulkInvoiceFollow, type BulkInvoiceRead, type ConfirmedInvoice } from './invoice-bulk-outcome'

describe('bulk invoice notice', () => {
  it('does not claim Kesildi while one is still going', () => {
    expect(bulkInvoiceNotice(2, 1, [], 1)).toEqual({ title: 'Toplu Fatura Gönderiliyor', text: '2 siparişin faturası: 1 kesildi, 1 devam ediyor; sonuç gelince burada güncellenecek.', kind: 'pending' })
  })

  it('says the final result once all ended', () => {
    expect(bulkInvoiceNotice(2, 2, [], 0)).toEqual({ title: 'Toplu Fatura Kesildi', text: '2 siparişin faturası kesildi.', kind: 'success' })
    expect(bulkInvoiceNotice(2, 1, [{ label: '#123', reason: 'Vergi no eksik.' }], 0)).toMatchObject({ title: 'Toplu Fatura Kısmen Kesildi', text: '1 kesildi, 1 kesilemedi — #123: Vergi no eksik.', kind: 'error' })
    expect(bulkInvoiceNotice(2, 0, [{ label: '#1' }, { label: '#2' }], 0)).toMatchObject({ title: 'Toplu Fatura Kesilemedi', kind: 'error' })
  })
})

// 16 Dec 2026: the invoices of an answer that are not final yet, one line per state and never "sıraya alındı" of one that already left.
describe('the open invoices of an answer', () => {
  const item = (packageId: string, status: string, more: Partial<ConfirmedInvoice> = {}): ConfirmedInvoice => ({ packageId, status, action: 'CREATE_AND_SUBMIT', message: '', ...more })
  const texts = (items: ConfirmedInvoice[]) => openInvoiceNotices(items, entry => `#${entry.packageId}`).map(notice => notice.text)

  it('counts the ones of the same state together', () => {
    expect(texts([item('1', 'QUEUED'), item('2', 'SUBMITTED'), item('3', 'QUEUED'), item('4', 'SUBMITTED'), item('5', 'QUEUED', { action: 'DELIVERY_ONLY' }), item('6', 'QUEUED', { action: 'DELIVERY_ONLY' })])).toEqual([
      "2 siparişin faturası E-Faturam'a gönderildi; sonucu bekleniyor.",
      '2 siparişin faturası zaten kesilmiş; pazaryerine iletimi sıraya alındı.',
      '2 siparişin faturası sıraya alındı; arka planda kesilecek. İlerlemeyi İşlem Takibi’nde görebilirsiniz.'
    ])
  })

  it('names each one that may be cut or is tried again', () => {
    const open = 'Fatura kesilmiş olabilir; sonucu henüz bilinmiyor ve kontrol ediliyor. Kontrol bitmeden yeniden kesilmez.'
    expect(texts([item('1', 'UNKNOWN_RESULT', { message: open }), item('2', 'UNKNOWN_RESULT', { message: open }),
      item('3', 'QUEUED', { errorCode: 'EFATURAM_RATE_LIMITED', message: 'Kota dolu. Fatura henüz kesilmedi; otomatik olarak yeniden denenecek.' })])).toEqual([
      '#1 nolu siparişin faturası kesilmiş olabilir; sonucu henüz bilinmiyor ve kontrol ediliyor. Kontrol bitmeden yeniden kesilmez.',
      '#2 nolu siparişin faturası kesilmiş olabilir; sonucu henüz bilinmiyor ve kontrol ediliyor. Kontrol bitmeden yeniden kesilmez.',
      '#3 nolu sipariş: Kota dolu. Fatura henüz kesilmedi; otomatik olarak yeniden denenecek.'
    ])
  })

  it('keeps the ones that may be cut in the bell history', () => {
    expect(openInvoiceNotices([item('1', 'UNKNOWN_RESULT'), item('2', 'SUBMITTED'), item('3', 'QUEUED')], () => '#').map(notice => notice.record)).toEqual([undefined, true, undefined])
  })

  it('leaves the final ones to their own notices', () => {
    expect(texts([item('1', 'COMPLETED'), item('2', 'ISSUED'), item('3', 'DELIVERY_FAILED'), item('4', 'FAILED')])).toEqual([])
  })
})

describe('reading the invoice and job states', () => {
  it('maps statuses', () => {
    expect(invoiceReadState('Completed').state).toBe('done')
    expect(invoiceReadState('SUBMITTING').state).toBe('pending')
    expect(invoiceReadState('REJECTED', 'Reddedildi.')).toEqual({ state: 'failed', reason: 'Reddedildi.' })
    expect(jobReadState('SUCCEEDED').state).toBe('done')
    expect(jobReadState('LEASED').state).toBe('pending')
    expect(jobReadState('BLOCKED', 'Neden').state).toBe('failed')
  })

  // Owner, 29 Nov 2026: an invoice cut at the provider is never read as "oluşturulamadı", and one still on its way to the
  // marketplace is not read as delivered.
  it('reads a cut invoice as issued or undelivered, never as failed', () => {
    expect(invoiceReadState('ACCEPTED').state).toBe('issued')
    expect(invoiceReadState('MARKETPLACE_PENDING').state).toBe('issued')
    expect(invoiceReadState('MARKETPLACE_FAILED', 'Pazaryeri faturayı reddetti.')).toEqual({ state: 'undelivered', reason: 'Pazaryeri faturayı reddetti.' })
    // The provider's reference decides (as on the server), not the invoice number: an invoice whose clashing number was
    // dropped (INVOICE_PROVIDER_IDENTITY_TAKEN) is still issued.
    expect(invoiceReadState('MANUAL_REVIEW', 'İnceleme', true).state).toBe('undelivered')
    expect(invoiceReadState('MANUAL_REVIEW', 'İnceleme', false).state).toBe('failed')
  })

  // L102-1: a state of E-Faturam the panel does not know says neither "kesildi" nor "kesilemedi".
  it('reads an unrecognised E-Faturam state as unknown, with or without a provider reference', () => {
    for (const issued of [true, false]) expect(invoiceReadState('MANUAL_REVIEW', 'Tanınmadı.', issued, 'REMOTE_STATUS_MAPPING_REQUIRED')).toEqual({ state: 'unknown', reason: 'Tanınmadı.' })
  })

  it('counts an unrecognised one apart from the cut and the refused ones', () => {
    const unknown = [{ label: '#3', reason: 'Tanınmadı.' }]
    expect(bulkInvoiceNotice(2, 1, [], 0, [], unknown)).toEqual({ title: 'Toplu Faturada Sonucu Bilinmeyen Var', text: '1 kesildi; 1 sonucu bilinmiyor — #3: Tanınmadı.', kind: 'info' })
    expect(bulkInvoiceNotice(2, 0, [{ label: '#1' }], 0, [], unknown)).toMatchObject({ text: '1 kesilemedi — #1; 1 sonucu bilinmiyor — #3: Tanınmadı.', kind: 'error' })
    expect(bulkInvoiceNotice(3, 1, [], 1, [], unknown).text).toBe('3 siparişin faturası: 1 kesildi, 1 sonucu bilinmiyor, 1 devam ediyor; sonuç gelince burada güncellenecek.')
  })

  it('counts an undelivered invoice as cut, apart from the ones that could not be cut', () => {
    expect(bulkInvoiceNotice(3, 1, [{ label: '#1', reason: 'E-Faturam isteği reddetti.' }], 0, [{ label: '#2', reason: 'Pazaryeri faturayı reddetti.' }])).toEqual({
      title: 'Toplu Fatura Kısmen Kesildi', text: '2 kesildi, 1 kesilemedi — #1: E-Faturam isteği reddetti.; 1 kesildi ama pazaryerine iletilemedi — #2: Pazaryeri faturayı reddetti.', kind: 'error'
    })
    expect(bulkInvoiceNotice(2, 1, [], 0, [{ label: '#2' }])).toMatchObject({ title: 'Toplu Fatura Kesildi, Bir Kısmı İletilemedi', text: '2 kesildi; 1 kesildi ama pazaryerine iletilemedi — #2', kind: 'error' })
  })
})

describe('following the pending invoices', () => {
  const item = (id: string): BulkInvoiceFollow => ({ packageId: id, label: `#${id}`, invoiceId: `inv-${id}`, jobId: null })

  it('reads again until each is final and reports each once', async () => {
    const reads: string[] = []
    let round = 0
    const settled: Array<[string, string]> = []
    const left = await followPendingInvoices([item('a'), item('b')], async pending => {
      reads.push(pending.packageId)
      round++
      return pending.packageId === 'a' ? { state: 'done' } : round > 3 ? { state: 'failed', reason: 'Neden' } : { state: 'pending' }
    }, (pending, result) => settled.push([pending.packageId, result.state]), { sleep: async () => undefined })
    expect(left).toEqual([])
    expect(settled).toEqual([['a', 'done'], ['b', 'failed']])
    expect(reads.filter(id => id === 'a')).toHaveLength(1)
  })

  it('gives up after maxMs and returns what is still open', async () => {
    let time = 0
    const left = await followPendingInvoices([item('a')], async (): Promise<BulkInvoiceRead> => ({ state: 'pending' }), () => undefined, { sleep: async ms => { time += ms }, now: () => time, maxMs: 30_000 })
    expect(left.map(entry => entry.packageId)).toEqual(['a'])
  })
})
