import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { bellKind } from './notification-kind'
import { clearNotificationHistory, markNotificationRead, markNotificationsUnread, readNotificationHistory, removeNotifications, syncNewOrderNotices, type NewOrderNoticeRow } from './notifications'
import { startNotificationCenterSink } from './notification-center'
import { presentNotification } from './notification-describe'

// Invented stores and order numbers only.
const many: NewOrderNoticeRow = {
  clientKey: 'new-orders:c1:r1', title: 'Yeni Sipariş', message: "Trendyol'dan 3 yeni sipariş geldi.", href: '/orders?status=NEW', actionLabel: 'Siparişlere Git',
  platformCode: 'TRENDYOL', storeName: 'Deneme Mağaza', createdAt: '2026-11-27T09:00:00Z', updatedAt: '2026-11-27T09:00:00Z', readAt: null,
  payload: JSON.stringify({ connectionId: 'c1', items: [1, 2, 3].map(n => ({ kind: 'order', id: `o${n}`, label: `TST-000${n}`, href: `/orders?search=TST-000${n}` })) })
}
const single: NewOrderNoticeRow = {
  clientKey: 'new-orders:c2:r2', title: 'Yeni Sipariş', message: "Pazarama'dan 1 yeni sipariş geldi.", href: '/orders?search=TST-0100', actionLabel: 'Siparişe Git',
  platformCode: 'PAZARAMA', storeName: 'İkinci Mağaza', createdAt: '2026-11-27T10:00:00Z', updatedAt: '2026-11-27T10:00:00Z', readAt: null,
  payload: JSON.stringify({ connectionId: 'c2', subject: { kind: 'order', id: 'o100', label: 'TST-0100', href: '/orders?search=TST-0100' } })
}
const orders = () => readNotificationHistory().filter(item => item.id.startsWith('new-orders:'))

describe('new orders in the bell', () => {
  afterEach(() => localStorage.clear())

  it('adds one unread entry per server notification, newest first, leading to the orders', () => {
    expect(syncNewOrderNotices([many, single])).toBe(true)
    const [latest, earlier] = orders()
    expect(latest).toMatchObject({
      id: single.clientKey,
      title: 'Yeni Sipariş',
      message: "Pazarama'dan 1 yeni sipariş geldi.",
      kind: 'info',
      read: false,
      href: '/orders?search=TST-0100',
      actionLabel: 'Siparişe Git',
      platformCode: 'PAZARAMA',
      storeName: 'İkinci Mağaza',
      source: 'Otomatik'
    })
    expect(latest.subject).toMatchObject({ kind: 'order', label: 'TST-0100' })
    expect(earlier).toMatchObject({ id: many.clientKey, href: '/orders?status=NEW', connectionId: 'c1' })
    expect(earlier.items?.map(item => item.label)).toEqual(['TST-0001', 'TST-0002', 'TST-0003'])
    // No burst count: three orders are "3 paket", not "3×".
    expect(earlier.count).toBeUndefined()
  })

  it('never adds the same notification twice, follows a read from another device and does not bring back a cleared one', () => {
    syncNewOrderNotices([many])
    expect(syncNewOrderNotices([many])).toBe(false)
    expect(orders()).toHaveLength(1)
    expect(syncNewOrderNotices([{ ...many, readAt: '2026-11-27T09:05:00Z' }])).toBe(true)
    expect(orders()[0].read).toBe(true)
    clearNotificationHistory()
    expect(syncNewOrderNotices([many])).toBe(false)
    expect(orders()).toHaveLength(0)
    // A later notification still comes.
    expect(syncNewOrderNotices([many, single])).toBe(true)
    expect(orders().map(item => item.id)).toEqual([single.clientKey])
  })

  it('does not bring back a notification cleared in any bell, also after a sign-out or on a new device', () => {
    const cleared = { ...many, dismissedAt: '2026-11-27T09:10:00Z', readAt: '2026-11-27T09:10:00Z' }
    // A fresh browser (the seen list is empty, as after clearPersonalStorage at sign-out): the cleared one stays away.
    expect(syncNewOrderNotices([cleared, single])).toBe(true)
    expect(orders().map(item => item.id)).toEqual([single.clientKey])
    // Read on the server: shown read.
    localStorage.clear()
    syncNewOrderNotices([{ ...single, readAt: '2026-11-27T10:01:00Z' }])
    expect(orders()[0].read).toBe(true)
  })

  it('keeps one entry per notification when two tabs wrote it at the same moment', () => {
    syncNewOrderNotices([many])
    const key = Object.keys(localStorage).find(name => name.startsWith('ravencia.notification-history') && !name.includes('.center'))!
    const stored = JSON.parse(localStorage.getItem(key)!) as unknown[]
    localStorage.setItem(key, JSON.stringify([...stored, ...stored]))
    expect(orders()).toHaveLength(1)
    // Not folded into a burst of two ("2×") either: it is the same notification.
    expect(orders()[0].count).toBeUndefined()
    expect(syncNewOrderNotices([many])).toBe(false)
    expect(readNotificationHistory().filter(item => item.id === many.clientKey)).toHaveLength(1)
  })

  it('keeps a notification read here read, and ignores rows that are not new-order notices', () => {
    syncNewOrderNotices([many, { ...single, clientKey: 'attention:x:1' }])
    expect(orders()).toHaveLength(1)
    markNotificationRead(many.clientKey)
    expect(syncNewOrderNotices([many])).toBe(false)
    expect(orders()[0].read).toBe(true)
  })

  it('is not sent to the center as the person’s own notification; reading it is', async () => {
    vi.useFakeTimers()
    try {
      const send = vi.fn().mockResolvedValue({})
      localStorage.setItem('ravencia.notification-history.center@', '1')
      const stop = startNotificationCenterSink(send)
      syncNewOrderNotices([many])
      markNotificationRead(many.clientKey)
      await vi.advanceTimersByTimeAsync(1000)
      expect(send.mock.calls.map(call => call[0])).toEqual(['/notifications/read'])
      expect(send.mock.calls[0][1]).toEqual({ clientKeys: [many.clientKey] })
      stop()
    } finally {
      vi.useRealTimers()
    }
  })
})

// Owner, 27 Dec 2026: an unread mark and a Geri Al hold against the server reads that follow them.
describe('unread again and Geri Al against the server reads', () => {
  const readAt = '2026-11-27T09:05:00Z'
  beforeEach(() => { vi.useFakeTimers({ now: new Date('2026-11-27T10:00:00Z') }); localStorage.setItem('ravencia.notification-history.center@', '1') })
  afterEach(() => { vi.useRealTimers(); localStorage.clear() })

  it('keeps an entry unread while an answer may still carry the old read mark, then follows a read elsewhere', async () => {
    const send = vi.fn().mockRejectedValueOnce(new Error('ağ')).mockResolvedValue({})
    const stop = startNotificationCenterSink(send)
    syncNewOrderNotices([{ ...many, readAt }])
    expect(orders()[0].read).toBe(true)
    markNotificationsUnread([many.clientKey])
    // The request failed; the poll still brings the old mark.
    await vi.advanceTimersByTimeAsync(700)
    syncNewOrderNotices([{ ...many, readAt }])
    expect(orders()[0].read).toBe(false)
    await vi.advanceTimersByTimeAsync(10_000)
    expect(send.mock.calls.map(call => call[0])).toEqual(['/notifications/unread', '/notifications/unread'])
    // The server took it: an answer that left before may still arrive.
    syncNewOrderNotices([{ ...many, readAt }])
    expect(orders()[0].read).toBe(false)
    syncNewOrderNotices([many])
    // Read on another device later on: read here too.
    await vi.advanceTimersByTimeAsync(120_000)
    syncNewOrderNotices([{ ...many, readAt: '2026-11-27T10:02:00Z' }])
    expect(orders()[0].read).toBe(true)
    stop()
  })

  it('sends only the last of a read and an unread, and at once when the page goes away', async () => {
    const send = vi.fn().mockResolvedValue({})
    const stop = startNotificationCenterSink(send)
    syncNewOrderNotices([many, single])
    markNotificationRead(many.clientKey)
    markNotificationsUnread([many.clientKey])
    markNotificationRead(single.clientKey)
    window.dispatchEvent(new Event('pagehide'))
    await vi.advanceTimersByTimeAsync(0)
    expect(send.mock.calls).toEqual([['/notifications/read', { clientKeys: [single.clientKey] }], ['/notifications/unread', { clientKeys: [many.clientKey] }]])
    stop()
  })

  it('does not bring a removed entry back at the next read, nor drop one that Geri Al put back', () => {
    syncNewOrderNotices([many, single])
    const removal = removeNotifications([many.clientKey])!
    expect(syncNewOrderNotices([many, single])).toBe(false)
    expect(orders().map(({ id }) => id)).toEqual([single.clientKey])
    removal.undo()
    expect(orders().map(({ id }) => id)).toEqual([single.clientKey, many.clientKey])
    expect(syncNewOrderNotices([many, single])).toBe(false)
    expect(orders()).toHaveLength(2)
    // Undone is undone: the time running out afterwards tells the server nothing.
    const send = vi.fn().mockResolvedValue({})
    const stop = startNotificationCenterSink(send)
    removal.commit()
    vi.advanceTimersByTime(5000)
    expect(send).not.toHaveBeenCalled()
    stop()
  })
})

// Queue phase 1A: the job alerts come on the same list (key "job-alert:"), read as errors or warnings and lead to the job.
describe('job alerts in the bell', () => {
  afterEach(() => localStorage.clear())
  const dead: NewOrderNoticeRow = {
    clientKey: 'job-alert:20261127:0123456789abcdef', severity: 'ERROR', title: 'Arka Plan İşi Durdu',
    message: 'Yeni İadeler işi denemeleri bittiği için durdu. Neden: Pazaryeri yanıt vermedi.',
    href: '/jobs?ara=00000000-0000-0000-0000-0000000000a1', actionLabel: 'İşe Git', platformCode: 'PTTAVM', storeName: 'Deneme Mağaza',
    createdAt: '2026-11-27T11:00:00Z', updatedAt: '2026-11-27T11:00:00Z', readAt: null,
    payload: JSON.stringify({
      connectionId: 'c3',
      operation: 'İş Takibi',
      code: 'PTTAVM_NETWORK_ERROR',
      subject: { kind: 'job', id: '00000000-0000-0000-0000-0000000000a1', label: 'Yeni İadeler', href: '/jobs?ara=00000000-0000-0000-0000-0000000000a1' }
    })
  }
  const alerts = () => readNotificationHistory().filter(item => item.id.startsWith('job-alert:'))

  it('reads finished work as the success the server calls it, not as a warning', () => {
    syncNewOrderNotices([{ ...dead, clientKey: 'job-alert:fullstock:0123:done', severity: 'SUCCESS', title: 'Stok ve Fiyat Kontrolü Tamamlandı', message: 'Stok ve fiyat kontrolü bitti: 3 uygulandı, 0 reddedildi.' }])
    expect(alerts().map(item => [item.kind, bellKind(item)])).toEqual([['success', 'INFO']])
  })

  it('adds a dead job as an error and a review as a warning, once, leading to the job', () => {
    expect(syncNewOrderNotices([dead, { ...dead, clientKey: 'job-alert:20261127:fedcba9876543210', severity: 'WARNING', title: 'İş İnceleme Bekliyor', createdAt: '2026-11-27T11:05:00Z' }])).toBe(true)
    const [review, error] = alerts()
    expect(error).toMatchObject({ id: dead.clientKey, kind: 'error', title: 'Arka Plan İşi Durdu', href: dead.href, actionLabel: 'İşe Git', operation: 'İş Takibi', code: 'PTTAVM_NETWORK_ERROR', platformCode: 'PTTAVM', read: false })
    expect(error.subject).toMatchObject({ kind: 'job', label: 'Yeni İadeler' })
    expect(review).toMatchObject({ kind: 'warning', title: 'İş İnceleme Bekliyor' })
    expect(syncNewOrderNotices([dead])).toBe(false)
    expect(alerts()).toHaveLength(2)
  })

  it('names İşlem Takibi on an alert whose card says no operation', () => {
    syncNewOrderNotices([{ ...dead, payload: JSON.stringify({ code: 'PTTAVM_NETWORK_ERROR' }) }])
    expect(alerts()[0].operation).toBe('İşlem Takibi')
  })

  it('is the server’s record: never sent to the center as the person’s own', async () => {
    vi.useFakeTimers()
    try {
      const send = vi.fn().mockResolvedValue({})
      localStorage.setItem('ravencia.notification-history.center@', '1')
      const stop = startNotificationCenterSink(send)
      syncNewOrderNotices([dead])
      await vi.advanceTimersByTimeAsync(1000)
      expect(send).not.toHaveBeenCalled()
      stop()
    } finally {
      vi.useRealTimers()
    }
  })
})

describe('cancelled orders in the bell', () => {
  afterEach(() => localStorage.clear())

  const cancellation: NewOrderNoticeRow = {
    clientKey: 'cancelled-orders:c1:r9', severity: 'WARNING', title: 'Sipariş İptal Edildi', message: '1 Trendyol siparişi iptal edildi ve 1 adet ürün stoğa geri eklendi.',
    href: '/orders?search=TST-0200', actionLabel: 'Siparişe Git', platformCode: 'TRENDYOL', storeName: 'Deneme Mağaza',
    createdAt: '2026-11-28T09:00:00Z', updatedAt: '2026-11-28T09:00:00Z', readAt: null,
    payload: JSON.stringify({ connectionId: 'c1', subject: { kind: 'order', id: 'o200', label: 'TST-0200', href: '/orders?search=TST-0200' } })
  }
  const byPrefix = (prefix: string) => readNotificationHistory().filter(item => item.id.startsWith(prefix))

  it('adds a cancellation as a warning of its own, not as a new-order notice', () => {
    expect(syncNewOrderNotices([many, cancellation])).toBe(true)
    const [entry] = byPrefix('cancelled-orders:')
    expect(entry).toMatchObject({ kind: 'warning', title: 'Sipariş İptal Edildi', href: '/orders?search=TST-0200', actionLabel: 'Siparişe Git', read: false, source: 'Otomatik' })
    expect(entry.subject).toMatchObject({ kind: 'order', label: 'TST-0200' })
    expect(byPrefix('new-orders:').map(item => item.title)).toEqual(['Yeni Sipariş'])
    // Without its own link and labels it still leads to the İptal tab.
    localStorage.clear()
    syncNewOrderNotices([{ ...cancellation, href: null, actionLabel: null, title: '' }])
    expect(byPrefix('cancelled-orders:')[0]).toMatchObject({ href: '/orders?status=CANCELLED', actionLabel: 'İptallere Git', title: 'Sipariş İptal Edildi' })
  })

  it('brings the cancelled products and the outcome from the server card, and keeps them in the history', () => {
    const stockReturns = [
      { orderNumber: 'TST-0200', lines: [{ quantity: 1, returned: 1, modelCode: 'MZ1', name: 'Bluz', variant: 'Mavi / M', barcode: '869' }, { quantity: 1, returned: 0, name: 'Eşleşmemiş', note: 'Ürün eşleşmemiş' }, { name: 'bozuk' }] }
    ]
    syncNewOrderNotices([{ ...cancellation, payload: JSON.stringify({ connectionId: 'c1', outcome: { value: 'İptal işlendi ve 1 adet stoğa eklendi', tone: 'success' }, stockReturns }) }])
    const [entry] = byPrefix('cancelled-orders:')
    expect(entry.outcome).toEqual({ value: 'İptal işlendi ve 1 adet stoğa eklendi', tone: 'success' })
    // A malformed line is left out; the rest come through as stored.
    expect(entry.stockReturns).toEqual([{ orderNumber: 'TST-0200', lines: [
      { quantity: 1, returned: 1, modelCode: 'MZ1', name: 'Bluz', variant: 'Mavi / M', barcode: '869', note: undefined },
      { quantity: 1, returned: 0, modelCode: undefined, name: 'Eşleşmemiş', variant: undefined, barcode: undefined, note: 'Ürün eşleşmemiş' }
    ] }])
    // A notice written before the list existed has none.
    localStorage.clear()
    syncNewOrderNotices([cancellation])
    expect(byPrefix('cancelled-orders:')[0].stockReturns).toBeUndefined()
    // Only a cancellation carries them.
    localStorage.clear()
    syncNewOrderNotices([{ ...many, payload: JSON.stringify({ stockReturns }) }])
    expect(orders()[0].stockReturns).toBeUndefined()
  })

  it('keeps a cancellation cleared in any bell away', () => {
    expect(syncNewOrderNotices([{ ...cancellation, dismissedAt: '2026-11-28T09:05:00Z' }])).toBe(false)
    expect(byPrefix('cancelled-orders:')).toHaveLength(0)
  })

  it('keeps 20 of each kind, so job alerts never push the order notices out', () => {
    const row = (prefix: string, index: number, extra: Partial<NewOrderNoticeRow> = {}): NewOrderNoticeRow => ({
      ...cancellation, clientKey: `${prefix}${index}`, message: `${prefix} ${index}`, createdAt: new Date(Date.parse('2026-11-28T08:00:00Z') + index * 60_000).toISOString(), ...extra
    })
    syncNewOrderNotices([
      ...Array.from({ length: 25 }, (_, index) => row('new-orders:c1:', index, { title: 'Yeni Sipariş', severity: 'INFO' })),
      ...Array.from({ length: 25 }, (_, index) => row('cancelled-orders:c1:', index)),
      ...Array.from({ length: 30 }, (_, index) => row('job-alert:20261128:', index + 100, { title: 'Arka Plan İşi Durdu', severity: 'ERROR' }))
    ])
    expect(byPrefix('new-orders:')).toHaveLength(20)
    expect(byPrefix('cancelled-orders:')).toHaveLength(20)
    expect(byPrefix('job-alert:')).toHaveLength(20)
    // The alerts of stopped invoice jobs, one per invoice, take no place from the other jobs' (17 Dec 2026).
    syncNewOrderNotices(Array.from({ length: 11 }, (_, index) => row('job-alert:20261128:invoice:', index + 300, { title: 'Arka Plan İşi Durdu', severity: 'ERROR' })))
    expect(byPrefix('job-alert:20261128:invoice:')).toHaveLength(11)
    expect(byPrefix('job-alert:')).toHaveLength(31)
    // The newest of each kind are the ones kept.
    expect(byPrefix('new-orders:')[0].id).toBe('new-orders:c1:24')
  })

  it('adds the catch-up note of a re-activated connection, a warning leading to the stopped jobs or information leading to the connection', () => {
    const note: NewOrderNoticeRow = {
      clientKey: 'connection-catchup:c1:4', severity: 'WARNING', title: 'Pasif Dönem Okuması Tamamlandı',
      message: 'Trendyol bağlantısı 01.07.2026 tarihinden beri okunmuyordu; etkinleştirmeden sonraki okuma tamamlandı. Pasifken durdurulan 2 işlem: Paket Durumu Gönderimi (2); kendiliğinden yeniden gönderilmez, İşlem Takibi\'nden elle Tekrar Gönder gerekir.',
      href: '/jobs?yon=yazma&statu=BLOCKED&aralik=tum&ara=CONNECTION_INACTIVE&platform=trendyol', actionLabel: 'İşlem Takibine Git', platformCode: 'TRENDYOL', storeName: 'Deneme Mağaza',
      createdAt: '2026-11-29T09:00:00Z', updatedAt: '2026-11-29T09:00:00Z', readAt: null, payload: null
    }
    expect(syncNewOrderNotices([note])).toBe(true)
    expect(byPrefix('connection-catchup:')[
      0
    ]).toMatchObject({
      kind: 'warning',
      title: 'Pasif Dönem Okuması Tamamlandı',
      href: note.href,
      actionLabel: 'İşlem Takibine Git',
      operation: 'Bağlantı',
      platformCode: 'TRENDYOL',
      read: false,
      source: 'Otomatik'
    })
    localStorage.clear()
    syncNewOrderNotices([{ ...note, severity: 'INFO', href: null, actionLabel: null }])
    expect(byPrefix('connection-catchup:')[0]).toMatchObject({ kind: 'info', href: '/integrations', actionLabel: 'Entegrasyona Git' })
  })

  it('gives up read entries of a kind before an unread one', () => {
    const row = (index: number, read: boolean): NewOrderNoticeRow => ({
      ...cancellation, clientKey: `cancelled-orders:c1:${index}`, message: `iptal ${index}`, readAt: read ? '2026-11-28T10:00:00Z' : null,
      createdAt: new Date(Date.parse('2026-11-28T08:00:00Z') + index * 60_000).toISOString()
    })
    // 22 cancellations: the two oldest unread, the rest read.
    syncNewOrderNotices(Array.from({ length: 22 }, (_, index) => row(index, index >= 2)))
    const kept = byPrefix('cancelled-orders:')
    expect(kept).toHaveLength(20)
    expect(kept.filter(item => !item.read).map(item => item.id).sort()).toEqual(['cancelled-orders:c1:0', 'cancelled-orders:c1:1'])
    expect(kept.some(item => item.id === 'cancelled-orders:c1:2')).toBe(false)
  })
})

// Owner, 29 Nov 2026: an invoice that went wrong in the background comes on the same list (key "invoice-problem:"), read
// by its severity, leading to the invoice list filtered on its order, and turns into a success when the server closes it.
describe('invoice problems in the bell', () => {
  afterEach(() => localStorage.clear())
  const refused: NewOrderNoticeRow = {
    clientKey: 'invoice-problem:0123456789abcdef0123456789abcdef:delivery-failed:1', severity: 'ERROR', title: 'Fatura İletilemedi',
    message: 'Hepsiburada siparişinin faturası kesildi ama pazaryerine iletilemedi. Neden: Hepsiburada fatura iletimini kabul etmedi.',
    href: '/invoices?tab=ALL&q=TST-0300', actionLabel: 'Faturaya Git', platformCode: 'HEPSIBURADA', storeName: 'Deneme Mağaza',
    createdAt: '2026-11-29T09:00:00Z', updatedAt: '2026-11-29T09:00:00Z', readAt: null,
    payload: JSON.stringify({ operation: 'Fatura takibi', code: 'HEPSIBURADA_REMOTE_ERROR', subject: { kind: 'invoice', id: 'i1', label: '#TST-0300', href: '/invoices?tab=ALL&q=TST-0300' } })
  }
  const invoices = () => readNotificationHistory().filter(item => item.id.startsWith('invoice-problem:'))

  it('adds a refused delivery as an error leading to its order on Faturalar, and its closing as a success', () => {
    expect(syncNewOrderNotices([refused, { ...refused, clientKey: 'invoice-problem:fedcba9876543210fedcba9876543210:result-unknown:1', severity: 'WARNING', title: 'Fatura Sonucu Belirsiz', createdAt: '2026-11-29T09:05:00Z' }])).toBe(true)
    const [unknown, error] = invoices()
    expect(error).toMatchObject({
      id: refused.clientKey,
      kind: 'error',
      title: 'Fatura İletilemedi',
      href: '/invoices?tab=ALL&q=TST-0300',
      actionLabel: 'Faturaya Git',
      operation: 'Fatura takibi',
      code: 'HEPSIBURADA_REMOTE_ERROR',
      read: false,
      source: 'Otomatik'
    })
    expect(error.subject).toMatchObject({ kind: 'invoice', label: '#TST-0300' })
    expect(unknown).toMatchObject({ kind: 'warning', title: 'Fatura Sonucu Belirsiz' })
    markNotificationRead(refused.clientKey, { local: true })
    // Closed by the server: the same entry, now a success, unread again with its new text.
    expect(syncNewOrderNotices([
      { ...refused, severity: 'SUCCESS', title: 'Fatura Sorunu Çözüldü', message: 'Hepsiburada siparişinin önceki fatura bildirimi (Fatura İletilemedi) artık geçerli değil. Fatura pazaryerine iletildi.', updatedAt: '2026-11-29T10:00:00Z' }
    ])).toBe(true)
    expect(invoices().find(item => item.id === refused.clientKey)).toMatchObject({ kind: 'success', title: 'Fatura Sorunu Çözüldü', read: false })
  })

  it('is the server’s record: never sent to the center as the person’s own', async () => {
    vi.useFakeTimers()
    try {
      const send = vi.fn().mockResolvedValue({})
      localStorage.setItem('ravencia.notification-history.center@', '1')
      const stop = startNotificationCenterSink(send)
      syncNewOrderNotices([refused])
      await vi.advanceTimersByTimeAsync(1000)
      expect(send).not.toHaveBeenCalled()
      stop()
    } finally {
      vi.useRealTimers()
    }
  })
})

// Sipariş karantinası (3 Dec 2026): an order the panel could not take in comes on the same list (key "order-quarantine:"),
// read as a warning and leading to Okunamayan Siparişler; it is added once however often the list is read.
describe('quarantined orders in the bell', () => {
  afterEach(() => localStorage.clear())
  const refused: NewOrderNoticeRow = {
    clientKey: 'order-quarantine:0123456789abcdef0123456789abcdef', severity: 'WARNING', title: 'Sipariş İçeri Alınamadı',
    message: 'TST-0400 numaralı sipariş içeri alınamadı. Neden: Siparişte ürün satırı ya da paket bilgisi yok.',
    href: '/orders/unreadable', actionLabel: 'Okunamayan Siparişler', platformCode: 'PTTAVM', storeName: 'Deneme Mağaza',
    createdAt: '2026-12-03T09:00:00Z', updatedAt: '2026-12-03T09:00:00Z', readAt: null,
    payload: JSON.stringify({ operation: 'Sipariş okuma', code: 'ORDER_CONTRACT_INVALID', connectionId: 'c4' })
  }
  const quarantined = () => readNotificationHistory().filter(item => item.id.startsWith('order-quarantine:'))

  it('adds it once as a warning leading to Okunamayan Siparişler', () => {
    expect(syncNewOrderNotices([refused])).toBe(true)
    syncNewOrderNotices([refused])
    expect(quarantined()).toHaveLength(1)
    expect(quarantined()[0]).toMatchObject({ kind: 'warning', title: 'Sipariş İçeri Alınamadı', href: '/orders/unreadable', actionLabel: 'Okunamayan Siparişler', code: 'ORDER_CONTRACT_INVALID', read: false })
  })
})

// Owner, 6 Dec 2026: the server's order notices are one natural sentence (marketplace inside it, no order number, the
// cancelled units' stock); the bell shows the sentence as sent, with the kind it always had.
describe('order notice sentences in the bell', () => {
  afterEach(() => localStorage.clear())

  const sentences: Array<[string, string, string, 'info' | 'warning']> = [
    ['new-orders:c1:s1', 'Yeni Sipariş', "Trendyol'dan 1 yeni sipariş geldi.", 'info'],
    ['new-orders:c1:s2', 'Yeni Sipariş', "PttAVM'den 3 yeni sipariş geldi.", 'info'],
    ['cancelled-orders:c1:s3', 'Sipariş İptal Edildi', '1 Trendyol siparişi iptal edildi ve 1 adet ürün stoğa geri eklendi.', 'warning'],
    ['cancelled-orders:c1:s4', 'Sipariş İptal Edildi', '1 N11 siparişinde kısmi iptal var ve stok değişmedi.', 'warning'],
    ['cancelled-orders:c1:s5', 'Sipariş İptal Edildi', '2 Hepsiburada siparişi iptal edildi, 1 siparişte kısmi iptal var ve 3 adet ürün stoğa geri eklendi.', 'warning']
  ]

  it.each(sentences)('%s keeps its sentence and kind', (clientKey, title, message, kind) => {
    syncNewOrderNotices([{ ...many, clientKey, title, message, severity: kind === 'warning' ? 'WARNING' : 'INFO', payload: null }])
    const entry = readNotificationHistory().find(item => item.id === clientKey)
    expect(entry).toMatchObject({ title, message, kind })
    const presentation = presentNotification(entry!)
    expect(presentation.title).toBe(title)
    expect(presentation.summary).toBe(message)
  })
})

// Owner, 20 Dec 2026: the result of a person's send no browser told comes from the server ("send-result:"), with its own
// severity, title, links and the products it was about.
describe('the result of a send in the bell', () => {
  afterEach(() => localStorage.clear())

  const told: NewOrderNoticeRow = {
    clientKey: 'send-result:0f3b', severity: 'WARNING', title: 'Ürün Bilgisi Güncellemesi Kısmen Tamamlandı',
    message: 'MZ300, Hepsiburada: 5 / 7 kart güncellendi, 2 kart güncellenemedi: Görsel linki geçersiz.',
    href: '/products/p1', actionLabel: 'Ürünü Aç', platformCode: 'HEPSIBURADA', storeName: 'Deneme Mağaza',
    createdAt: '2026-12-21T09:00:00Z', updatedAt: '2026-12-21T09:00:00Z', readAt: null,
    payload: JSON.stringify({ operation: 'Ürün Bilgisi Güncellemesi', connectionId: 'c1', items: [{ kind: 'product', id: 'p1', label: 'MZ300', href: '/products/p1', result: 'error', reason: 'Görsel linki geçersiz' }] })
  }

  it('adds it once with its severity, title and the card’s link', () => {
    expect(syncNewOrderNotices([told])).toBe(true)
    syncNewOrderNotices([told])
    const sends = readNotificationHistory().filter(item => item.id.startsWith('send-result:'))
    expect(sends).toHaveLength(1)
    expect(sends[0]).toMatchObject({ kind: 'warning', title: 'Ürün Bilgisi Güncellemesi Kısmen Tamamlandı', href: '/products/p1', actionLabel: 'Ürünü Aç', operation: 'Ürün Bilgisi Güncellemesi', read: false })
    expect(sends[0].items?.[0]).toMatchObject({ kind: 'product', label: 'MZ300', result: 'error', reason: 'Görsel linki geçersiz' })
  })

  // The hourly stock check's morning report ("stock-check-digest:"): each store's figures are rows of its Ayrıntı.
  it('takes the daily stock check report with a row per store', () => {
    expect(syncNewOrderNotices([{ ...told, clientKey: 'stock-check-digest:20261223', severity: 'SUCCESS', title: 'Günlük Stok ve Fiyat Özeti', message: 'Dün (23 Aralık) 37 fark gönderildi ve kapandı.', href: '/integrations', platformCode: null, storeName: null,
      payload: JSON.stringify({ details: [{ label: 'Deneme Mağaza', value: '37 fark gönderildi ve kapandı', tone: 'success' }], digest: { closed: 37, open: 0 } }) }])).toBe(true)
    expect(readNotificationHistory()[0]).toMatchObject({ kind: 'success', title: 'Günlük Stok ve Fiyat Özeti', details: [{ label: 'Deneme Mağaza', value: '37 fark gönderildi ve kapandı', tone: 'success' }] })
  })

  // The owner's password was given anew by the software's administrator ("security:", PlatformTenantOwnerService): a person's own notice.
  it('takes the notice that a password was reset', () => {
    expect(syncNewOrderNotices([{ ...told, clientKey: 'security:owner-password-reset:u1:1798542509:u1', severity: 'WARNING', title: 'Sahip Parolası Sıfırlandı', href: null, platformCode: null, storeName: null, payload: null }])).toBe(true)
    expect(readNotificationHistory()[0]).toMatchObject({ kind: 'warning', title: 'Sahip Parolası Sıfırlandı' })
  })

  // "Firmaya Bildir" ("admin-request:", PlatformTenantNoticeService): what the installation's administrator asks this firm to do.
  it('takes what the administrator told the firm', () => {
    expect(syncNewOrderNotices([{ ...told, clientKey: 'admin-request:PRICE_REJECTED:c1:1798542509:u1', severity: 'WARNING', title: 'Hepsiburada: 4 Fiyat Reddedildi', href: '/jobs?sekme=loglar', platformCode: 'HEPSIBURADA', storeName: null, payload: null }])).toBe(true)
    expect(readNotificationHistory()[0]).toMatchObject({ kind: 'warning', title: 'Hepsiburada: 4 Fiyat Reddedildi', href: '/jobs?sekme=loglar' })
  })

  // "unmatched-listings:" (UnmatchedListings): one line per store, information and never an error.
  it('takes the count of listings Ürün Eşleme found no product for, as information', () => {
    const href = '/jobs?sekme=sorunlar&tur=eslesmeyen&pazaryeri=N11', title = 'N11: 12 Ürün Eşleşmedi'
    const message = '12 ürün panelde eşleşmedi ya da eşleşmesi belirsiz kaldı (her beden ayrı sayılır). Bu bir sorun değil, bilgidir: hangileri olduğuna listeden bakıp istediğini eşleyebilirsin.'
    expect(syncNewOrderNotices([{ ...told, clientKey: 'unmatched-listings:c1', severity: 'INFO', title, message, href, actionLabel: 'Listeyi Aç', platformCode: 'N11', payload: JSON.stringify({ operation: 'Ürün Eşleme', connectionId: 'c1' }) }])).toBe(true)
    expect(readNotificationHistory()[0]).toMatchObject({ kind: 'info', title, message, href, actionLabel: 'Listeyi Aç', operation: 'Ürün Eşleme' })
  })

  it('shows a row raised again by a later pull, also where the person cleared the earlier one', () => {
    const row = { ...told, clientKey: 'unmatched-listings:c1', severity: 'INFO' as const, title: 'N11: 12 Ürün Eşleşmedi', createdAt: '2027-01-01T08:00:00Z', updatedAt: '2027-01-01T08:00:00Z' }
    syncNewOrderNotices([row])
    clearNotificationHistory()
    expect(syncNewOrderNotices([row])).toBe(false)
    const again = { ...row, title: 'N11: 9 Ürün Eşleşmedi', createdAt: '2027-01-02T08:00:00Z', updatedAt: '2027-01-02T08:00:00Z' }
    expect(syncNewOrderNotices([again])).toBe(true)
    expect(readNotificationHistory()).toHaveLength(1)
    expect(readNotificationHistory()[0]).toMatchObject({ title: 'N11: 9 Ürün Eşleşmedi', read: false, createdAt: '2027-01-02T08:00:00Z' })
    syncNewOrderNotices([again])
    expect(readNotificationHistory()).toHaveLength(1)
  })

  // What the installation's administrator is told of the other firms ("platform:") is the Admin Paneli's own (app/AdminNotices.tsx).
  it('leaves the notices about the other firms to the Admin Paneli', () => {
    const row = { ...told, clientKey: 'platform:orders:t1:20261229', severity: 'ERROR' as const, title: 'Siparişler Okunmuyor', href: '/admin?firma=t1', platformCode: null, storeName: null, payload: null }
    expect(syncNewOrderNotices([row])).toBe(false)
    expect(readNotificationHistory()).toEqual([])
  })
})
