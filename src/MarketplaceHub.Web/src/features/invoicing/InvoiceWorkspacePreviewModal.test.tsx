import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const virtualPackage = 'order:PTTEM-UTEST0001-181026'
const draftLine = { description: 'Yün Kazak', sku: 'RV-KZK-001-S', quantity: 1, unit: 'ADET', vatRate: 20, unitPrice: 749.9, discountAmount: 0, vatAmount: 124.98, total: 749.9,
  invoiceUnitPrice: 624.916667, lineExtensionAmount: 624.92, taxableAmount: 624.92 }
const draftTotals = { lineExtensionAmount: 624.92, allowanceTotalAmount: 0, taxExclusiveAmount: 624.92, taxes: [{ vatRate: 20, taxableAmount: 624.92, vatAmount: 124.98 }], taxTotal: 124.98,
  taxInclusiveAmount: 749.9, payableAmount: 749.9, amountInWords: 'YALNIZ: YEDİYÜZKIRKDOKUZ TÜRK LİRASI DOKSAN KURUŞ' }
const hubPollMock = vi.hoisted(() => vi.fn())
const confirmAnswer = vi.hoisted(() => ({ value: null as unknown }))
const previewExtra = vi.hoisted(() => ({ value: {} as Record<string, unknown> }))
const previewRows = vi.hoisted(() => ({ value: [{}] as Array<Record<string, unknown>> }))
vi.mock('../../shared/api', () => ({
  hubPoll: hubPollMock,
  hubApi: vi.fn(async (path: string) => path === '/invoice-workspace/confirm' ? confirmAnswer.value : previewRows.value.map((row, index) => ({
    orderId: `order-${index + 1}`, packageId: `pkg-${index + 1}`, providerConnectionId: 'provider-1', orderNumber: 'PTTEM-UTEST0001-181026', platformCode: 'PTTAVM', platformName: 'PttAVM', environment: 'PRODUCTION',
    customerType: 'CORPORATE', customerName: 'PTTEM Teknoloji', taxIdentityNumber: '7330638410', invoiceAddressJson: '{"address":"Beytepe Mahallesi","city":"ANKARA"}', invoiceType: 'EARCHIVE', currency: 'TRY',
    taxExclusiveTotal: 635.45, discountTotal: 0, taxTotal: 63.55, payableTotal: 699, lines: [], canConfirm: true, blockedReason: null,
    previewDigest: 'digest', existingInvoiceId: null, existingInvoiceStatus: null, nextAction: 'CREATE_AND_SUBMIT', includeInternetSalesInfo: false,
    targetPackageNumbers: [virtualPackage], deliveryCarrierName: null, deliverySentAt: null, deliveryPackageNumber: virtualPackage, ...previewExtra.value, ...row,
  }))),
}))

import { InvoiceWorkspacePreviewModal } from './InvoiceWorkspacePreviewModal'
import { settleWhileBusy } from '../../test/render'

let busyClient: QueryClient | null = null

let container: HTMLDivElement
let root: Root

async function open(role = 'ADMINISTRATOR', onNotice: (message: string, kind: string, context?: { record?: boolean; title?: string }) => void = () => {}) {
  const client = new QueryClient()
  busyClient = client
  client.setQueryData(['me'], { id: 'user-1', email: 'u@example.invalid', displayName: 'U', role, state: 'ACTIVE', tenantId: 'tenant-1' })
  await act(async () => {
    root.render(<QueryClientProvider client={
      client
    }>
      <InvoiceWorkspacePreviewModal targets={[{ orderId: 'order-1', packageId: 'pkg-1', providerConnectionId: 'provider-1' }]} onClose={() => {}} onComplete={() => {}} onNotice={onNotice} />
    </QueryClientProvider>)
  })
  await settleWhileBusy(busyClient, 1, 15)
}

function confirmButton() {
  return Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === 'Onayla ve Faturayı Kes')!
}

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  previewExtra.value = {}
  previewRows.value = [{}]
  container = document.createElement('div')
  document.body.appendChild(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

describe('InvoiceWorkspacePreviewModal', () => {
  it('never shows a virtual package key: no chip and no package fact for it', async () => {
    previewExtra.value = { lines: [draftLine], totals: draftTotals }
    await open()

    expect(document.body.querySelector('.invoice-workspace-preview-package')).toBeNull()
    expect(document.body.querySelector('.inv-draft')).not.toBeNull()
    expect(document.body.textContent).not.toContain('Gönderi Paketi')
    expect(document.body.textContent).not.toContain('order:')
  })

  // L51-5: a record in review or with an unknown result is not called an issued invoice.
  it('says an invoice was issued only when it was', async () => {
    previewExtra.value = { existingInvoiceId: 'invoice-1', existingInvoiceStatus: 'MANUALREVIEW', totals: null, lines: [] }
    await open()
    expect(document.body.textContent).toContain('Bu siparişte bir fatura kaydı var; alıcısı')
    expect(document.body.textContent).not.toContain('daha önce kesildi')
    act(() => root.unmount())
    root = createRoot(container)
    previewExtra.value = { existingInvoiceId: 'invoice-1', existingInvoiceStatus: 'ACCEPTED', totals: null, lines: [] }
    await open()
    expect(document.body.textContent).toContain('Bu siparişin faturası daha önce kesildi; alıcısı')
  })

  it('says of the locked internet sale option that a record exists, not that an invoice was made', async () => {
    previewExtra.value = { existingInvoiceId: 'invoice-1', existingInvoiceStatus: 'UNKNOWNRESULT', nextAction: 'WAIT', canConfirm: false, totals: null, lines: [] }
    await open()
    expect(document.body.querySelector('.invoice-workspace-internet-sales-toggle')?.getAttribute('title')).toBe('Bu siparişte bir fatura kaydı var; seçenek onu değiştirmez.')
  })

  // L51-8: an approval that only delivers an issued invoice never speaks of issuing one; one that issues always does.
  it('speaks of delivering when the approval only delivers', async () => {
    previewExtra.value = { existingInvoiceId: 'invoice-1', existingInvoiceStatus: 'ACCEPTED', nextAction: 'DELIVERY_ONLY', totals: null, lines: [] }
    confirmAnswer.value = { items: [{ packageId: 'pkg-1', invoiceId: 'invoice-1', jobId: null, status: 'COMPLETED', action: 'DELIVERY_ONLY', message: 'Fatura iletildi.' }] }
    const notices: string[] = []
    await open('ADMINISTRATOR', message => notices.push(message))
    expect(document.body.textContent).toContain('onayladığınızda kesilmiş fatura pazaryerine iletilir')
    expect(document.body.textContent).toContain('Kesilmiş fatura 1 pakete iletilir')
    expect(confirmButton()).toBeUndefined()
    const deliver = Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === 'Platforma İletimi Başlat')!
    await act(async () => { deliver.click() })
    expect(notices[0]).toBe('#PTTEM-UTEST0001-181026 nolu siparişin faturası pazaryerine iletiliyor…')
  })

  it.each([
    [[{ nextAction: 'DELIVERY_ONLY' }, { nextAction: 'DELIVERY_ONLY' }], 'Platforma İletimi Başlat (2)'],
    [[{ nextAction: 'DELIVERY_ONLY' }, {}], 'Onayla ve Faturayı Kes (2)'],
    // The one order the approval acts on is issued, whatever stands first in the list.
    [[{ nextAction: 'DELIVERY_ONLY', canConfirm: false }, {}], 'Onayla ve Faturayı Kes']
  ])('names the button after what the approval does to the selection %#', async (rows, label) => {
    previewRows.value = rows
    await open()
    expect(document.body.querySelector('.invoice-detail-footer button:last-child')?.textContent).toBe(label)
  })

  // B14A-09 (audit 6 Dec 2026): when the sent date is not a recorded "shipped" status, the preview says which time the
  // e-Archive will carry and why, right under the date.
  it('says which time stands in for the sent date of a package not handed to the carrier yet', async () => {
    const note = 'Paket henüz kargoya verilmedi; gönderim tarihi olarak paketin son durum tarihi (05.12.2026) kullanılacak.'
    previewExtra.value = { lines: [draftLine], totals: draftTotals, deliveryCarrierName: 'Yurtiçi Kargo', deliverySentAt: '2026-12-05T09:00:00Z', deliverySentAtNote: note }
    await open()
    expect(document.body.querySelector('[aria-label="Gönderim Bilgileri"] dd small')?.textContent).toBe(note)
  })

  // Owner, 18 Dec 2026: the preview is the invoice draft; every figure is the server's (the E-Faturam request's), the
  // buyer reads "Sayın" with the number the invoice carries, and the internet sale info shows when it is added.
  it('lays the preview out as the invoice draft with the request figures as the server sent them', async () => {
    previewExtra.value = {
      lines: [draftLine], providerName: 'Trendyol E-Faturam', issueDate: '2026-12-18', orderDate: '2026-12-15', invoiceTypeCode: 'SATIS', invoiceType: 'EARSIVFATURA',
      recipient: { buyerType: { kind: 'Individual', reason: 'TC kimlik numarası var' }, partyKind: 'PERSON', firstName: 'Zeynep', surname: 'Kaya', identityKind: 'CONSUMER', identityNumber: '11111111111',
        addressLine: 'Bağdat Cad. No:214', district: 'Kadıköy', city: 'İstanbul', postalCode: '34740', countryCode: 'TR', invoiceType: 'EARSIVFATURA', taxpayerStatus: 'NOT_REQUIRED', stopCode: null },
      totals: { lineExtensionAmount: 624.92, allowanceTotalAmount: 0, taxExclusiveAmount: 624.92, taxes: [{ vatRate: 20, taxableAmount: 624.92, vatAmount: 124.98 }], taxTotal: 124.98, taxInclusiveAmount: 749.9,
        payableAmount: 749.9, amountInWords: 'YALNIZ: YEDİYÜZKIRKDOKUZ TÜRK LİRASI DOKSAN KURUŞ' },
      internetSale: { purchaseUrl: 'https://www.trendyol.com', paymentAgentName: 'Trendyol', paymentMeans: 'MEDIATOR', paymentDate: '2026-12-15T07:15:00Z' },
    }
    await open()
    const text = document.body.textContent ?? ''
    expect(text).toContain('Sayın')
    expect(text).toContain('11111111111')
    expect(text).toContain('nihai tüketici')
    expect(text).toContain('Trendyol E-Faturam')
    expect(text).toContain('Satış')
    expect(document.body.querySelector('.inv-draft-lines td[data-l="Birim Fiyat"]')?.textContent).toMatch(/624,916667/)
    expect(document.body.querySelector('.inv-draft-lines td[data-l="Mal Hizmet Tutarı"]')?.textContent).toMatch(/624,92/)
    expect(document.body.querySelector('.inv-draft-totals .is-payable dd')?.textContent).toMatch(/749,90/)
    expect(text).toContain('Hesaplanan KDV (%20)')
    expect(text).toContain('YALNIZ: YEDİYÜZKIRKDOKUZ')
    expect(text).toContain('İnternet Satış Bilgileri')
    expect(text).toContain('Aracı Hizmet Sağlayıcı')
  })

  // 25 Dec 2026: the invoice carries a person's name and surname as two fields; a wrong split must show before the approval.
  it("shows a person's name and surname on their own labelled lines, a company's title on one", async () => {
    const buyer = { identityKind: 'TCKN', identityNumber: '10000000146', invoiceType: 'EARSIVFATURA', taxpayerStatus: 'NOT_REGISTERED', stopCode: null, buyerType: { kind: 'Corporate', reason: 'Vergi numarası var' } }
    const lines = () => [...document.body.querySelectorAll('.inv-draft-person > div')].map(row => [row.querySelector('dt')?.textContent, row.querySelector('dd')?.firstChild?.textContent])
    const show = async (recipient: object) => {
      act(() => root.unmount())
      root = createRoot(container)
      previewExtra.value = { lines: [draftLine], totals: draftTotals, recipient: { ...buyer, ...recipient } }
      await open()
    }
    await show({ partyKind: 'PERSON', firstName: 'örnek ticaret', surname: 'Pazarlama' })
    expect(lines()).toEqual([['Ad', 'Örnek Ticaret'], ['Soyad', 'Pazarlama']])
    expect(document.body.querySelectorAll('.is-buyer .rr-buyer-tag')).toHaveLength(1)
    await show({ partyKind: 'PERSON', firstName: 'Örnek', surname: null })
    expect(lines()).toEqual([['Ad', 'Örnek'], ['Soyad', '—']])
    await show({ partyKind: 'PERSON', firstName: null, surname: null })
    expect(lines()).toEqual([])
    expect(document.body.querySelector('.is-buyer .inv-draft-name')?.textContent).toContain('Ad bilgisi yok')
    await show({ partyKind: 'COMPANY', companyTitle: 'Örnek Ticaret Ltd. Şti.' })
    expect(lines()).toEqual([])
    expect(document.body.querySelector('.is-buyer .inv-draft-name')?.firstChild?.textContent).toBe('Örnek Ticaret Ltd. Şti.')
  })

  it('says in plain Turkish when the recipient would stop the invoice', async () => {
    previewExtra.value = { lines: [draftLine], totals: draftTotals, recipient: { buyerType: { kind: 'CorporateTaxIdMissing', reason: 'Şirket adı var, vergi numarası yok' }, partyKind: 'COMPANY', companyTitle: 'Numarasız Ltd',
      identityKind: null, identityNumber: null, invoiceType: null, taxpayerStatus: null, stopCode: 'EFATURAM_CORPORATE_TAX_ID_REQUIRED' } }
    await open()
    expect(document.body.querySelector('.inv-draft-stop')?.textContent).toContain('Kurumsal alıcının geçerli vergi numarası')
    expect(document.body.querySelector('.inv-draft .rr-buyer-tag')?.textContent).toBe('Kurumsal (Vergi No Yok)')
  })

  // Owner, 16 Nov 2026: the selection is kept across pages, so the approval window says up front how many orders the
  // server read again, how many it will invoice and what they come to.
  it('sums up every previewed order before the approval', async () => {
    await open()
    expect(document.body.querySelector('[role="status"].invoice-detail-muted')?.textContent).toMatch(/^1 sipariş okundu, 1 sipariş faturalanacak, Fatura Toplamı .*699,00/)
  })

  // Issuing the previewed invoices is for the owner and administrators; the preview itself stays open to the others.
  it('lets an administrator issue the previewed invoice', async () => {
    await open('ADMINISTRATOR')
    expect(confirmButton().disabled).toBe(false)
  })

  it.each(['OPERATIONS', 'ACCOUNTING'])('shows %s the preview but keeps issuing closed with the reason', async role => {
    await open(role)
    expect(document.body.querySelector('.invoice-workspace-preview-package')).toBeNull()
    expect(confirmButton().disabled).toBe(true)
    expect(document.body.textContent).toContain('yalnız sahip ve yöneticiler içindir')
  })

  // Owner, 14 Nov 2026: the single-order "Fatura İşleniyor" never said how the invoice ended.
  it('follows a single invoice that is still going and turns the pending notice into its result', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      confirmAnswer.value = { items: [{ packageId: 'pkg-1', invoiceId: 'inv-1', jobId: null, status: 'SUBMITTING', action: 'CREATE_AND_SUBMIT', message: 'Fatura gönderiliyor.' }] }
      hubPollMock.mockResolvedValueOnce({ status: 'SUBMITTING', lastErrorCode: null }).mockResolvedValue({ status: 'COMPLETED', lastErrorCode: null })
      const notices: Array<[string, string]> = []
      await open('ADMINISTRATOR', (message, kind) => notices.push([kind, message]))
      await act(async () => { confirmButton().click() })
      await act(async () => { await vi.advanceTimersByTimeAsync(2100) })
      await act(async () => { await vi.advanceTimersByTimeAsync(2100) })
      expect(notices[0][0]).toBe('pending')
      expect(notices[notices.length - 1]).toEqual(['success', '#PTTEM-UTEST0001-181026 nolu siparişin faturası kesildi.'])
      expect(hubPollMock).toHaveBeenCalledWith('/invoices/inv-1')
    } finally { vi.useRealTimers() }
  })

  // L102-1: E-Faturam answered a state the panel does not know, at once or while the invoice is followed.
  const unrecognised = 'E-Faturam panelin tanımadığı bir durum bildirdi; faturanın sonucu bilinmiyor. E-Faturam portalında kontrol edin.'
  it.each([
    ['in the answer', { status: 'UNKNOWN_RESULT', errorCode: 'REMOTE_STATUS_MAPPING_REQUIRED', message: unrecognised }, 0],
    ['while followed', { status: 'SUBMITTED', message: "Fatura E-Faturam'a gönderildi; sonucu bekleniyor." }, 1]
  ])('says an unrecognised E-Faturam state %s as unknown, not as cut or refused', async (_when, answer, reads) => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      confirmAnswer.value = { items: [{ packageId: 'pkg-1', invoiceId: 'inv-1', jobId: null, action: 'CREATE_AND_SUBMIT', errorCode: null, ...answer }] }
      hubPollMock.mockReset().mockResolvedValue({ status: 'MANUAL_REVIEW', lastErrorCode: 'REMOTE_STATUS_MAPPING_REQUIRED', issuedAtProvider: true })
      const notices: Array<[string, string, string | undefined, boolean | undefined]> = []
      await open('ADMINISTRATOR', (text, kind, context) => notices.push([kind, text, context?.title, context?.record]))
      await act(async () => { confirmButton().click() })
      await act(async () => { await vi.advanceTimersByTimeAsync(4200) })
      expect(notices[notices.length - 1]).toEqual(['info', `#PTTEM-UTEST0001-181026 nolu sipariş: ${unrecognised}`, 'Fatura Durumu Tanınmadı', true])
      expect(hubPollMock.mock.calls.filter(call => call[0] === '/invoices/inv-1')).toHaveLength(reads)
    } finally { vi.useRealTimers() }
  })

  // Owner, 29 Nov 2026: "kesildi, iletiliyor" is not reported as done and is not followed in the browser (the bell tells
  // how it ends); a cut invoice that was not delivered is not "oluşturulamadı"; a code reads through the reasons table.
  it.each([
    ['ISSUED', null, 'Fatura kesildi, pazaryerine iletiliyor; sonuç bildirimlerde görünecek.', ['info', '#PTTEM-UTEST0001-181026 nolu siparişin faturası kesildi, pazaryerine iletiliyor; sonuç bildirimlerde görünecek.']],
    ['DELIVERY_FAILED', 'REMOTE_INVOICE_REJECTED', 'Fatura kesildi ama pazaryerine iletilemedi.', ['error', '#PTTEM-UTEST0001-181026 nolu siparişin faturası kesildi ama pazaryerine iletilemedi: Pazaryeri faturayı reddetti.']],
    ['FAILED', 'EFATURAM_REQUEST_REJECTED', 'Fatura oluşturulamadı; hiçbir fatura kesilmedi.', ['error', '#PTTEM-UTEST0001-181026 nolu siparişin faturası oluşturulamadı: E-Faturam isteği reddetti.']],
    ['FAILED', 'SOMETHING_NEW', 'Fatura oluşturulamadı; hiçbir fatura kesilmedi.', ['error', '#PTTEM-UTEST0001-181026 nolu siparişin faturası oluşturulamadı: Fatura işlemi tamamlanamadı (SOMETHING_NEW).']]
  ])('reports a %s answer honestly', async (status, errorCode, message, expected) => {
    confirmAnswer.value = { items: [{ packageId: 'pkg-1', invoiceId: 'inv-1', jobId: null, status, action: 'CREATE_AND_SUBMIT', message, errorCode }] }
    hubPollMock.mockClear()
    const notices: Array<[string, string]> = []
    await open('ADMINISTRATOR', (text, kind) => notices.push([kind, text]))
    await act(async () => { confirmButton().click() })
    await settleWhileBusy(busyClient, 1, 15)
    expect(notices[notices.length - 1]).toEqual(expected)
    expect(hubPollMock).not.toHaveBeenCalledWith('/invoices/inv-1')
  })

  // 16 Dec 2026: the true sentence of every state that is not final. "Sıraya alındı; arka planda kesilecek" was said of an invoice already
  // at E-Faturam, of one whose outcome was open and of one long cut that only waited for its delivery.
  it.each([
    ['queued', { status: 'QUEUED', message: 'Fatura sağlayıcıya güvenli kuyruğa alındı.' }, 'info', 'nolu siparişin faturası sıraya alındı; arka planda kesilecek. İlerlemeyi İşlem Takibi’nde görebilirsiniz.'],
    ['tried again later', { status: 'QUEUED', errorCode: 'INLINE_EXECUTION_FAILED', message: 'Geçici bir sunucu hatası oluştu. Fatura henüz gönderilmedi; otomatik olarak yeniden denenecek.' }, 'pending',
      'nolu sipariş: Geçici bir sunucu hatası oluştu. Fatura henüz gönderilmedi; otomatik olarak yeniden denenecek.'],
    ['at E-Faturam', { status: 'SUBMITTED', message: "Fatura E-Faturam'a gönderildi (GIB2026000000001); sonucu bekleniyor." }, 'pending', "nolu siparişin faturası E-Faturam'a gönderildi (GIB2026000000001); sonucu bekleniyor."],
    ['being checked', { status: 'UNKNOWN_RESULT', errorCode: 'EFATURAM_REMOTE_TIMEOUT', message: 'Fatura kesilmiş olabilir; sonucu henüz bilinmiyor ve kontrol ediliyor. Kontrol bitmeden yeniden kesilmez.' }, 'pending',
      'nolu siparişin faturası kesilmiş olabilir; sonucu henüz bilinmiyor ve kontrol ediliyor. Kontrol bitmeden yeniden kesilmez.'],
    ['only to be delivered', { status: 'QUEUED', action: 'DELIVERY_ONLY', message: 'Mali fatura mevcut. Yalnızca pazaryeri iletimi kuyruğa alındı.' }, 'info', 'nolu siparişin faturası zaten kesilmiş; pazaryerine iletimi sıraya alındı.']
  ])('says the true thing of an invoice that is %s', async (_state, answer, kind, text) => {
    confirmAnswer.value = { items: [{ packageId: 'pkg-1', invoiceId: 'inv-1', jobId: 'job-1', action: 'CREATE_AND_SUBMIT', errorCode: null, ...answer }] }
    const notices: Array<[string, string]> = []
    let recorded: boolean | undefined
    await open('ADMINISTRATOR', (message, noticeKind, context) => { notices.push([noticeKind, message]); recorded = context?.record })
    await act(async () => { confirmButton().click() })
    await settleWhileBusy(busyClient, 1, 15)
    expect(notices.slice(1)).toEqual([[kind, `#PTTEM-UTEST0001-181026 ${text}`]])
    // Only the one that may be cut stays in the bell's history (it is no final result).
    expect(recorded).toBe(answer.status === 'UNKNOWN_RESULT' ? true : undefined)
  })

  // 16 Dec 2026: a request without an answer may have cut the invoice; only a refusal the server wrote says it did not.
  const mayBeCut = ['info', '#PTTEM-UTEST0001-181026 nolu siparişin faturası kesilmiş olabilir; sonucu henüz bilinmiyor. Yeniden kesmeden önce Faturalar sayfasından kontrol edin.']
  const done = ['info', '#PTTEM-UTEST0001-181026 nolu siparişin fatura isteği tamamlandı ama yanıtı saklanmadı; sonucu Faturalar sayfasında görün.']
  it.each([
    ['a server error', { status: 500 }, mayBeCut],
    ['the server going away', { status: 503, code: 'INLINE_BUDGET_EXHAUSTED' }, mayBeCut],
    ['no answer in time', { status: 0, code: 'CLIENT_TIMEOUT' }, mayBeCut],
    ['a broken connection', {}, mayBeCut],
    ['a repeat of a request still running', { status: 409, code: 'IDEMPOTENCY_IN_PROGRESS' }, mayBeCut],
    ['a repeat of a request whose end is not known', { status: 409, code: 'IDEMPOTENCY_RESULT_UNKNOWN' }, mayBeCut],
    ['a refused resend of a lost answer', { status: 429, code: 'RATE_LIMITED', resent: true }, mayBeCut],
    ['a rate limit on the only attempt', { status: 429, code: 'RATE_LIMITED' }, ['error', '#PTTEM-UTEST0001-181026 nolu siparişin faturası oluşturulamadı: Sunucunun cümlesi.']],
    ['a save conflict of the whole request, which may come after earlier orders were queued', { status: 409, code: 'SAVE_CONFLICT_RETRY' }, mayBeCut],
    ['a concurrent change of the whole request, likewise', { status: 409, code: 'CONCURRENCY_CONFLICT' }, mayBeCut],
    ['a repeat of a request that is done but whose answer was not kept', { status: 409, code: 'IDEMPOTENCY_RESPONSE_NOT_KEPT' }, done],
    ['a refusal', { status: 422, code: 'INVOICE_CONFIRM_ITEMS_INVALID' }, ['error', '#PTTEM-UTEST0001-181026 nolu siparişin faturası oluşturulamadı: Sunucunun cümlesi.']]
  ])('never says "oluşturulamadı" of %s unless nothing was cut', async (_name, failure, expected) => {
    const error = Object.assign(new Error('Sunucunun cümlesi.'), failure)
    confirmAnswer.value = { then: (_done: unknown, fail: (reason: unknown) => void) => fail(error) }
    const notices: Array<[string, string]> = []
    let recorded: boolean | undefined
    await open('ADMINISTRATOR', (text, kind, context) => { notices.push([kind, text]); recorded = context?.record })
    await act(async () => { confirmButton().click() })
    await settleWhileBusy(busyClient, 1, 15)
    expect(notices[notices.length - 1]).toEqual(expected)
    // The bell's history keeps it: an information is otherwise only a toast (an error is kept anyway).
    expect(recorded).toBe(expected === mayBeCut || expected === done ? true : undefined)
  })
})
