import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { NotificationPanel, notificationPanelFirstFrameCards } from './NotificationPanel'
import type { AppNotification } from '../shared/notifications'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { ReactNode } from 'react'
import { queryKeys } from '../shared/api/query-keys'

// The panel reads the Çalışanlar tab's runs (GET /notifications/background-runs): none here, never fetched.
const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } })
client.setQueryData(queryKeys.backgroundRuns(), [])
const withClient = (node: ReactNode) => <QueryClientProvider client={client}>{node}</QueryClientProvider>

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let root: Root | undefined
let host: HTMLDivElement | undefined

afterEach(() => {
  if (root) act(() => root?.unmount())
  host?.remove()
  root = undefined
  host = undefined
  localStorage.clear()
})

function render(notifications: AppNotification[], onNavigate = vi.fn()) {
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  act(() => root?.render(withClient(<NotificationPanel notifications={notifications} onNavigate={onNavigate} onCleared={() => undefined} />)))
  return host
}

const now = new Date().toISOString()

describe('notification panel', () => {
  it('shows where it happened, what it was about and the specific title', () => {
    const panel = render([{
      id: 'a', message: 'Pazarama yayın durumu sorgulanamadı: Ürün bulunamadı.', kind: 'error', createdAt: now, read: false,
      title: 'Yayın Durumu Sorgulanamadı', platformCode: 'PAZARAMA', storeName: 'Ravencia', href: '/products/p1', actionLabel: 'Ürüne Git',
      subject: { kind: 'product', id: 'p1', label: 'Saten Elbise (MZ054)', href: '/products/p1' }
    }])
    expect(panel.querySelector('.rv-notification-source')?.textContent).toBe('Pazarama · Ravencia')
    expect(panel.querySelector<HTMLImageElement>('.rv-notification-logo')?.getAttribute('src')).toBe('/platforms/pazarama.webp')
    expect(panel.querySelector('.rv-notification-title')?.textContent).toBe('Yayın Durumu Sorgulanamadı')
    expect(panel.querySelector('.rv-notification-subject')?.textContent).toBe('ÜrünSaten Elbise (MZ054)')
    expect(panel.querySelector('.rv-notification-go')?.textContent).toBe('Ürüne Git')
  })

  // Owner, 8 Dec 2026: the cancellation's Ayrıntı names what went back to stock, and its Sonuç is the cancellation's own.
  describe('a cancellation with its products', () => {
    const cancellation = (patch: Partial<AppNotification>): AppNotification => ({
      id: 'cancelled-orders:c1:r1', groupKey: 'cancelled-orders:c1:r1', message: '1 Trendyol siparişi iptal edildi, 2 adet ürün stoğa geri eklendi.', kind: 'warning', createdAt: now, read: false,
      title: 'Sipariş İptal Edildi', operation: 'Sipariş okuma', platformCode: 'TRENDYOL', storeName: 'Trendyol', source: 'Otomatik',
      subject: { kind: 'order', id: 'o1', label: '11918696223', href: '/orders?search=11918696223' }, ...patch
    })
    const open = (notification: AppNotification) => {
      const panel = render([notification])
      act(() => panel.querySelector<HTMLButtonElement>('.rv-notification-more')?.click())
      const rows = Array.from(panel.querySelectorAll('.rv-notification-detail dl > div'))
      return { panel, row: (label: string) => rows.find(row => row.querySelector('dt')?.textContent === label) }
    }

    it('lists one line per variant and states the outcome of the cancellation', () => {
      const { row } = open(cancellation({
        outcome: { value: 'İptal işlendi · 2 adet stoğa eklendi', tone: 'success' },
        stockReturns: [{ orderNumber: '11918696223', lines: [
          { quantity: 1, returned: 1, modelCode: 'MZ030DDEY', name: 'Kadın Hardal Damla Desenli Taşlı Yırtmaçlı Likralı Anne Penye Bluz', variant: 'Hardal / XL', barcode: 'MZ030DDEY32' },
          { quantity: 1, returned: 1, modelCode: 'MZ018HD', name: 'Kadın Yeşil Halka Şerit Desenli Taşlı Yırtmaçlı Likralı Viskon Anne Penye Bluz', variant: 'Yeşil / XL', barcode: 'MZ018HD11' }
        ] }]
      }))
      const lines = Array.from(row('Stoğa Dönen')!.querySelectorAll('.rv-stock-returns-line'))
      expect(lines.map(line => line.textContent)).toEqual([
        '1 ×MZ030DDEY · Hardal / XL · Kadın Hardal Damla Desenli Taşlı Yırtmaçlı Likralı Anne Penye Bluz',
        '1 ×MZ018HD · Yeşil / XL · Kadın Yeşil Halka Şerit Desenli Taşlı Yırtmaçlı Likralı Viskon Anne Penye Bluz'
      ])
      // The long name is cut on screen by CSS; the whole text, with the barcode, is the line's tooltip.
      expect(lines[0].getAttribute('title')).toBe('MZ030DDEY · Hardal / XL · Kadın Hardal Damla Desenli Taşlı Yırtmaçlı Likralı Anne Penye Bluz · MZ030DDEY32')
      expect(row('Stoğa Dönen')!.querySelector('.rv-stock-returns-order')).toBeNull()
      expect(row('Sonuç')?.querySelector('dd')?.textContent).toBe('İptal işlendi · 2 adet stoğa eklendi')
      expect(row('Sonuç')?.querySelector('dd')?.className).toBe('is-success')
    })

    it('says what did not go back to stock and groups several orders', () => {
      const { row } = open(cancellation({
        message: '2 Trendyol siparişi iptal edildi, 1 adet ürün stoğa geri eklendi.',
        outcome: { value: 'İptal işlendi · 1 adet stoğa eklendi', tone: 'success' },
        stockReturns: [
          { orderNumber: '1001', lines: [{ quantity: 1, returned: 1, modelCode: 'MZ1', name: 'Bluz', variant: 'Mavi / M' }] },
          { orderNumber: '1002', lines: [{ quantity: 2, returned: 0, name: 'Eşleşmemiş Ürün', barcode: '869', note: 'Ürün eşleşmemiş' }, { quantity: 3, returned: 1, modelCode: 'MZ2', name: 'Elbise' }] }
        ]
      }))
      const list = row('İptal Edilen')!
      expect(Array.from(list.querySelectorAll('.rv-stock-returns-order')).map(item => item.textContent)).toEqual(['1001', '1002'])
      const lines = Array.from(list.querySelectorAll('.rv-stock-returns-line'))
      expect(lines.map(line => line.querySelector('.rv-stock-returns-main')?.textContent)).toEqual(['1 ×MZ1 · Mavi / M · Bluz', '2 ×Eşleşmemiş Ürün', '1 ×MZ2 · Elbise'])
      expect(lines.map(line => line.querySelector('.rv-stock-returns-note')?.textContent ?? null)).toEqual([null, 'Stoğa eklenmedi · Ürün eşleşmemiş', '2 adet stoğa eklenmedi'])
    })

    it('shows an older cancellation without a list and without calling it partly done', () => {
      const { panel, row } = open(cancellation({}))
      expect(panel.querySelector('.rv-stock-returns')).toBeNull()
      expect(row('Sonuç')?.querySelector('dd')?.textContent).toBe('İptal işlendi')
      expect(panel.textContent).not.toContain('Kısmen tamamlandı')
    })
  })

  it('opens a collapsed burst with its count and the records it touched', () => {
    const onNavigate = vi.fn()
    const panel = render([{
      id: 'b', message: 'Pazarama yayın durumu sorgulanamadı (p2).', kind: 'error', createdAt: now, read: false, title: 'Yayın Durumu Sorgulanamadı', platformCode: 'PAZARAMA',
      count: 3, groupMessage: '{count} ürün için Pazarama yayın durumu sorgulanamadı.',
      items: [{ kind: 'product', id: 'p2', label: 'Ürün B', href: '/products/p2' }, { kind: 'product', id: 'p1', label: 'Ürün A', href: '/products/p1' }]
    }], onNavigate)
    expect(panel.querySelector('.rv-notification-count')?.textContent).toBe('3×')
    expect(panel.querySelector('.rv-notification-history-item p')?.textContent).toBe('2 ürün için Pazarama yayın durumu sorgulanamadı.')
    act(() => panel.querySelector<HTMLButtonElement>('.rv-notification-more')?.click())
    const links = Array.from(panel.querySelectorAll<HTMLButtonElement>('.rv-notification-items button'))
    expect(links.map(link => link.textContent)).toEqual(['Ürün B', 'Ürün A'])
    act(() => links[1].click())
    expect(onNavigate).toHaveBeenCalledWith('/products/p1')
  })

  // Owner, 13 Dec 2026: seven colour cards of one model were seven identical lines; now one row names the colours.
  it('lists the colour cards of one model on one row with a link per colour', () => {
    const onNavigate = vi.fn()
    const colours = ['Yeşil', 'Siyah', 'Bordo', 'Lacivert', 'Gri', 'Bej', 'Ekru']
    const panel = render([{
      id: 'd', message: 'Hepsiburada: pazaryerinden oluşturulan yayın profilinde Teslimat Süresi yok; ürün kartındaki 2 gün gönderildi.', kind: 'info', createdAt: now, read: false,
      title: 'Ürün Kartındaki Değer Gönderildi', platformCode: 'HEPSIBURADA', operation: 'Platformlarda Güncelle', actor: 'emre', source: 'Ürünler', count: 7, jobId: 'job-1', href: '/products',
      items: colours.map((colour, index) => ({ kind: 'product' as const, id: `p${index}`, label: 'Kadın V Yaka Bluz (SLR007VCD)', href: `/products/p${index}`, colour }))
    }], onNavigate)
    act(() => panel.querySelector<HTMLButtonElement>('.rv-notification-more')?.click())
    expect(panel.querySelectorAll('.rv-notification-items li')).toHaveLength(1)
    expect(panel.querySelector('.rv-notification-item-name')?.textContent).toBe('Kadın V Yaka Bluz')
    expect(panel.querySelector('.rv-notification-item-code')?.textContent).toBe('SLR007VCD')
    const chips = Array.from(panel.querySelectorAll<HTMLButtonElement>('.rv-notification-item-chips button'))
    expect(chips.map(chip => chip.textContent)).toEqual(colours)
    act(() => chips[2].click())
    expect(onNavigate).toHaveBeenCalledWith('/products/p2')
    // One count of the records (in the list's head), not two; the repeats and the job read plainly.
    expect(panel.textContent).not.toContain('Etkilenen Kayıt:')
    expect(panel.querySelector('.rv-notification-items-head')?.textContent).toBe('Etkilenen Kayıtlar7 ürün')
    expect(panel.textContent).toContain('7 kez tekrarlandı')
    expect(panel.querySelector('.rv-notification-detail > .rv-notification-go')?.textContent).toBe('İşlem Takibi’nde Aç')
    expect(panel.querySelector('.rv-notification-small-facts')?.textContent).toContain('Hepsiburada')
  })

  it('names only a count for colour cards saved before colours were kept', () => {
    const panel = render([{
      id: 'e', message: 'x', kind: 'info', createdAt: now, read: false, title: 'Bildirim', count: 3,
      items: Array.from({ length: 3 }, (_, index) => ({ kind: 'product' as const, id: `p${index}`, label: 'Bluz (SLR007)', href: `/products/p${index}` }))
    }])
    act(() => panel.querySelector<HTMLButtonElement>('.rv-notification-more')?.click())
    expect(panel.querySelector('.rv-notification-item-chips > span')?.textContent).toBe('3 kayıt')
    expect(Array.from(panel.querySelectorAll('.rv-notification-item-chips button')).map(chip => chip.textContent)).toEqual(['1', '2', '3'])
  })

  it('still renders a notification saved before titles and platforms existed', () => {
    const panel = render([{ id: 'c', message: 'Yayın durumunu sorgulamak için etkin Trendyol, Hepsiburada, Shopify veya N11 bağlantısı gerekir.', kind: 'error', createdAt: now, read: true, href: '/products', actionLabel: 'Ürünlere Git' }])
    expect(panel.querySelector('.rv-notification-title')?.textContent).toBe('Yayın Durumu Sorgulanamadı')
    expect(panel.querySelector('.rv-notification-source')?.textContent).toBe('Ürün Kataloğu')
    expect(panel.querySelector('.rv-notification-logo')).toBeNull()
  })
})

describe('opening the panel', () => {
  const many = (count: number): AppNotification[] => Array.from({ length: count }, (_, index) => ({
    id: `n${index}`, message: `Bildirim ${index}`, title: `Bildirim ${index}`, kind: 'info', createdAt: now, read: false
  }))

  it('draws only the first cards in its first frame and the rest once it has opened, with full day counts', async () => {
    const frames: FrameRequestCallback[] = []
    vi.spyOn(window, 'requestAnimationFrame').mockImplementation(callback => { frames.push(callback); return frames.length })
    try {
      const panel = render(many(20))
      expect(panel.querySelectorAll('.rv-notification-history-item')).toHaveLength(notificationPanelFirstFrameCards)
      expect(panel.querySelector('.rv-notification-group > b')?.textContent).toBe('20')
      await act(async () => {
        frames.splice(0).forEach(callback => callback(performance.now()))
        await new Promise(resolve => setTimeout(resolve, 0))
        await Promise.resolve()
      })
      expect(panel.querySelectorAll('.rv-notification-history-item')).toHaveLength(20)
    } finally {
      vi.restoreAllMocks()
    }
  })
})

describe('the box head, filter and empty state', () => {
  const sample = (patch: Partial<AppNotification>): AppNotification => ({ id: patch.id ?? 'x', message: 'Mesaj', title: 'Başlık', kind: 'info', createdAt: now, read: false, ...patch })

  it('has two icon-only actions with names, and asks before clearing', () => {
    const cleared = vi.fn()
    host = document.createElement('div'); document.body.append(host); root = createRoot(host)
    act(() => root?.render(withClient(<NotificationPanel notifications={[sample({})]} onNavigate={vi.fn()} onCleared={cleared} />)))
    const markAll = host.querySelector<HTMLButtonElement>('button[aria-label="Tümünü Okundu Yap"]')!
    const clear = host.querySelector<HTMLButtonElement>('button[aria-label="Temizle"]')!
    expect(markAll.textContent).toBe(''); expect(clear.textContent).toBe('')
    act(() => clear.click())
    expect(cleared).not.toHaveBeenCalled()
    expect(host.querySelector('.rv-notification-confirm')?.textContent).toContain('temizlensin mi')
    act(() => host!.querySelector<HTMLButtonElement>('.rv-notification-confirm .is-danger')!.click())
    expect(cleared).toHaveBeenCalledTimes(1)
  })

  it('filters in four equal parts with their counts and says plainly when a part is empty', () => {
    const panel = render([sample({ id: 'a' }), sample({ id: 'b', kind: 'error', read: true })])
    const parts = Array.from(panel.querySelectorAll('.rv-notification-filters > button')).map(button => button.textContent)
    expect(parts).toEqual(['Tümü2', 'Okunmamış1', 'Hatalar1', 'Çalışanlar0'])
    act(() => panel.querySelectorAll<HTMLButtonElement>('.rv-notification-filters > button')[2].click())
    expect(panel.querySelectorAll('.rv-notification-history-item')).toHaveLength(1)
    act(() => root?.render(withClient(<NotificationPanel notifications={[]} onNavigate={vi.fn()} onCleared={() => undefined} />)))
    expect(panel.querySelector('.rv-notification-history-empty')?.textContent).toContain('Bildirim Yok')
    expect(panel.querySelector('.rv-notification-history-empty')?.textContent).toContain('Yeni sipariş, fatura ve hata bildirimleri burada görünür.')
  })
})

describe('the day heading follows Istanbul', () => {
  it('calls 23:30 of the day before Dün at 00:30 in Istanbul, whatever the device time zone', async () => {
    const { dayLabel } = await import('./NotificationPanel')
    const now = new Date('2026-11-23T21:30:00Z') // 00:30 on the 24th in Istanbul (UTC+3), still the 23rd in UTC
    expect(dayLabel('2026-11-23T20:30:00Z', now)).toBe('Dün') // 23:30 on the 23rd in Istanbul
    expect(dayLabel('2026-11-23T21:10:00Z', now)).toBe('Bugün') // 00:10 on the 24th
    expect(dayLabel('2026-11-22T20:30:00Z', now)).not.toBe('Dün')
  })
})

// Owner, 17 Dec 2026: "bildirimlerde Çalışanlar gibi bir sekme olsun, gerekirse oradan takip edilsin".
describe('the Çalışanlar tab', () => {
  it('counts the running background runs and shows how far each got', async () => {
    const run = { id: 'r1', kind: 'RETURN_BULK_APPROVE', title: 'Toplu İade Kabulü', status: 'RUNNING', total: 12, succeeded: 4, failed: 1, unknown: 0, running: 1, queued: 6 }
    client.setQueryData(queryKeys.backgroundRuns(), [{ ...run, startedAt: now, platformCodes: ['TRENDYOL'], completedAt: null }])
    const panel = render([])
    const tabs = Array.from(panel.querySelectorAll<HTMLButtonElement>('.rv-notification-filters > button'))
    expect(tabs[3]!.textContent).toBe('Çalışanlar1')
    act(() => tabs[3]!.click())
    const card = await vi.waitFor(() => { const found = panel.querySelector('.rv-running-card'); if (!found) throw new Error('not loaded yet'); return found })
    expect(card.textContent).toContain('Toplu İade Kabulü')
    expect(card.textContent).toContain('Çalışıyor')
    expect(card.querySelector('.rv-running-counts')?.textContent).toBe('5 / 12 iade sonuçlandı, 1 hata')
    expect(card.textContent).not.toContain('·')
    client.setQueryData(queryKeys.backgroundRuns(), [])
  })
})

describe('a Çalışanlar card', () => {
  it('opens on its returns with where each stands and why one could not be done', async () => {
    const run = { id: 'r2', kind: 'RETURN_BULK_APPROVE', title: 'Toplu İade Kabulü', status: 'RUNNING', total: 2, succeeded: 1, failed: 1, unknown: 0, running: 0, queued: 0 }
    client.setQueryData(queryKeys.backgroundRuns(), [{ ...run, startedAt: now, platformCodes: ['TRENDYOL'], completedAt: null }])
    client.setQueryData(queryKeys.backgroundRuns('detail', 'r2'), { run, items: [
      { id: 'i1', subjectId: 's1', label: '#100', platformCode: 'TRENDYOL', status: 'SUCCEEDED', message: null, jobId: null, completedAt: now },
      { id: 'i2', subjectId: 's2', label: '#200', platformCode: 'TRENDYOL', status: 'FAILED', message: 'İade artık karar beklemiyor.', jobId: null, completedAt: now }
    ] })
    const panel = render([])
    act(() => panel.querySelectorAll<HTMLButtonElement>('.rv-notification-filters > button')[3]!.click())
    const opener = await vi.waitFor(() => { const found = panel.querySelector<HTMLButtonElement>('.rv-running-card .rv-notification-more'); if (!found) throw new Error('not loaded yet'); return found })
    act(() => opener.click())
    const rows = Array.from(panel.querySelectorAll('.rv-running-items > li')).map(row => row.textContent)
    expect(rows).toEqual(['#100Tamamlandı', '#200Hataİade artık karar beklemiyor.'])
    client.setQueryData(queryKeys.backgroundRuns(), [])
  })
})

// A failed or odd answer of GET /notifications/background-runs never takes the bell down (Validate's mock answered an object).
describe('an odd Çalışanlar answer', () => {
  it('keeps the notifications and counts no run', () => {
    client.setQueryData(queryKeys.backgroundRuns(), { items: [], totalCount: 0 })
    const panel = render([{ id: 'x', message: 'Örnek', kind: 'error', createdAt: now, read: false, title: 'Hata' }])
    expect(panel.querySelectorAll('.rv-notification-history-item')).toHaveLength(1)
    expect(panel.querySelectorAll('.rv-notification-filters > button')[3]!.textContent).toBe('Çalışanlar0')
    client.setQueryData(queryKeys.backgroundRuns(), [])
  })
})
