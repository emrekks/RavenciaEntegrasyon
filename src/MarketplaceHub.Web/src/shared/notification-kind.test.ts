import { describe, expect, it } from 'vitest'
import { bellKind, newOrderCount } from './notification-kind'
import { readNotificationHistory, syncNewOrderNotices, type AppNotification } from './notifications'

const kindOf = (patch: Partial<AppNotification>) => bellKind({ id: 'n1', kind: 'success', ...patch })
const order = { kind: 'order', id: 'o1', label: '#1' } as const

describe('the bell tab of a notification', () => {
  it('puts what failed or waits for the owner under Sorunlar, whatever it is about', () => {
    expect(kindOf({ id: 'job-alert:20261227:x', kind: 'error', href: '/jobs' })).toBe('PROBLEM')
    expect(kindOf({ id: 'invoice-problem:1:delivery-failed:1', kind: 'warning', href: '/invoices' })).toBe('PROBLEM')
    expect(kindOf({ id: 'order-quarantine:1', kind: 'warning', subject: order })).toBe('PROBLEM')
    expect(kindOf({ id: 'background-run:1', kind: 'warning', href: '/returns' })).toBe('PROBLEM')
    expect(kindOf({ groupKey: 'attention:x', kind: 'error' })).toBe('PROBLEM')
    expect(kindOf({ kind: 'warning' })).toBe('PROBLEM')
  })

  it('puts new and cancelled orders under Siparişler', () => {
    expect(kindOf({ id: 'new-orders:c:r', kind: 'info', subject: order })).toBe('ORDER')
    // A cancellation reads as a warning, but it is an order.
    expect(kindOf({ id: 'cancelled-orders:c:r', kind: 'warning', subject: order })).toBe('ORDER')
  })

  it('puts the rest under Bilgiler: what work on an order, a return, a question or an invoice came to', () => {
    expect(kindOf({ id: 'background-run:1', href: '/returns', title: 'Toplu İade Kabulü Tamamlandı' })).toBe('INFO')
    expect(kindOf({ subject: { kind: 'return', label: 'R1' }, title: 'İade Stok Kararı Kaydedildi' })).toBe('INFO')
    expect(kindOf({ subject: { kind: 'question', label: 'S1' } })).toBe('INFO')
    expect(kindOf({ subject: order, title: 'Fatura Kesildi' })).toBe('INFO')
    expect(kindOf({ kind: 'info', subject: order, title: 'Fatura Sonucu Kontrol Ediliyor' })).toBe('INFO')
    expect(kindOf({ subject: { kind: 'return', label: 'R1' }, title: 'Fatura Yeniden İletildi' })).toBe('INFO')
    expect(kindOf({ id: 'invoice-problem:1', href: '/invoices' })).toBe('INFO')
    expect(kindOf({ id: 'background-run:2', href: '/invoices' })).toBe('INFO')
    expect(kindOf({ id: 'send-result:1', subject: { kind: 'product', label: 'Ü1' } })).toBe('INFO')
    expect(kindOf({ id: 'something-new:1', kind: 'info' })).toBe('INFO')
  })

  // The server's words and severities (InvoiceRunNoticeText), as the bell stores and reads them back.
  it('puts a finished invoice run under Bilgiler and one that failed or stayed unknown under Sorunlar', () => {
    localStorage.clear()
    const at = '2026-12-27T10:00:00Z'
    const ends = [
      ['SUCCESS', 'Fatura Kesildi', "Fatura kesildi ve Hepsiburada'ya iletildi.", 'INFO'],
      ['SUCCESS', 'Fatura İletildi', "Fatura N11'e iletildi.", 'INFO'],
      ['SUCCESS', '2 Fatura Kesildi, 1 Fatura İletildi', "2 fatura kesildi ve Hepsiburada'ya iletildi, 1 önceden kesilmiş fatura N11'e iletildi.", 'INFO'],
      ['ERROR', 'Fatura Kesilemedi', 'Fatura kesilmedi; nedeni Faturalar sayfasında.', 'PROBLEM'],
      ['WARNING', 'Fatura Sonucu Bilinmiyor', 'Fatura işlemi sonuçlanmadı; kesilip kesilmediği bilinmiyor. Faturalar sayfasında inceleyin.', 'PROBLEM'],
      ['WARNING', 'Faturaların Bir Kısmı Kesildi', "2 fatura kesildi ve Hepsiburada'ya iletildi, 1 fatura kesilmedi; nedenleri Faturalar sayfasında.", 'PROBLEM']
    ]
    syncNewOrderNotices(ends.map(([severity, title, message], index) => ({ clientKey: `background-run:${index}`, severity, title, message, href: '/invoices?tab=ALL', createdAt: at, updatedAt: at })) as Parameters<typeof syncNewOrderNotices>[0])
    const kinds = new Map(readNotificationHistory().map(notification => [notification.title, bellKind(notification)]))
    expect(ends.map(([, title]) => [title, kinds.get(title)])).toEqual(ends.map(([, title, , kind]) => [title, kind]))
  })

  it('counts the orders a notice tells, not the notices', () => {
    expect(newOrderCount({ message: "Trendyol'dan 12 yeni sipariş geldi." })).toBe(12)
    expect(newOrderCount({ message: 'Trendyol: yeni paketler', items: [order, order] })).toBe(2)
    expect(newOrderCount({ message: 'Yeni sipariş' })).toBe(1)
  })
})
