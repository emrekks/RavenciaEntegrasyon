import { act, useEffect, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { NotificationPanel, notificationPanelFirstFrameCards } from './NotificationPanel'
import { markNotificationRead, readNotificationHistory, registerNotificationSink, subscribeNotificationHistory, type AppNotification } from '../shared/notifications'
import { scopedStorageKey } from '../shared/storage-scope'
import { undoOfferMs } from './hooks/useUndoOffer'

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
  act(() => root?.render(<NotificationPanel notifications={notifications} onNavigate={onNavigate} />))
  return host
}

const now = '2026-12-27T09:00:00.000Z'
const openRow = (panel: HTMLElement) => act(() => panel.querySelector<HTMLButtonElement>('.rv-notification-open')?.click())

// Several records' list is a lazy chunk: it is drawn once that has loaded.
const openRecords = async (panel: HTMLElement) => {
  await act(async () => openRow(panel))
  await vi.waitFor(() => expect(panel.querySelector('.rv-notification-items')).not.toBeNull())
}

describe('notification panel', () => {
  it('shows where it happened, what it was about and the specific title', () => {
    const panel = render([{
      id: 'a', message: 'Pazarama yayın durumu sorgulanamadı: Ürün bulunamadı.', kind: 'error', createdAt: now, read: false,
      title: 'Yayın Durumu Sorgulanamadı', platformCode: 'PAZARAMA', storeName: 'Ravencia', href: '/products/p1', actionLabel: 'Ürüne Git',
      subject: { kind: 'product', id: 'p1', label: 'Saten Elbise (MZ054)', href: '/products/p1' }
    }])
    // The sentence names the marketplace itself, so the row does not say it twice.
    expect(panel.querySelector('.rv-notification-text')?.textContent).toMatch(/^Pazarama yayın durumu sorgulanamadı/)
    expect(panel.querySelector('.rv-notification-text')?.textContent).not.toContain('·')
    expect(panel.querySelector<HTMLImageElement>('.rv-notification-logo')?.getAttribute('src')).toBe('/platforms/pazarama.webp')
    expect(panel.querySelector('.rv-notification-title')?.textContent).toBe('Yayın Durumu Sorgulanamadı')
    expect(panel.querySelector('.rv-notification-more')).toBeNull()
    openRow(panel)
    // The store is one of the Ayrıntı's small facts.
    expect(panel.querySelector('.rv-notification-small-facts')?.textContent).toContain('MağazaRavencia')
    expect(panel.querySelector('.rv-notification-subject')?.textContent).toBe('ÜrünSaten Elbise (MZ054)')
    expect(panel.querySelector('.rv-notification-foot .rv-notification-go')?.textContent).toBe('Ürüne Git')
  })

  // Owner, 8 Dec 2026: the cancellation's Ayrıntı names what went back to stock, and its Sonuç is the cancellation's own.
  describe('a cancellation with its products', () => {
    const cancellation = (patch: Partial<AppNotification>): AppNotification => ({
      id: 'cancelled-orders:c1:r1', groupKey: 'cancelled-orders:c1:r1', message: '1 Trendyol siparişi iptal edildi ve 2 adet ürün stoğa geri eklendi.', kind: 'warning', createdAt: now, read: false,
      title: 'Sipariş İptal Edildi', operation: 'Sipariş okuma', platformCode: 'TRENDYOL', storeName: 'Trendyol', source: 'Otomatik',
      subject: { kind: 'order', id: 'o1', label: '11900000001', href: '/orders?search=11900000001' }, ...patch
    })
    const open = (notification: AppNotification) => {
      const panel = render([notification])
      openRow(panel)
      const rows = Array.from(panel.querySelectorAll('.rv-notification-detail dl > div'))
      return { panel, row: (label: string) => rows.find(row => row.querySelector('dt')?.textContent === label) }
    }

    it('lists one line per variant and states the outcome of the cancellation', () => {
      const { row } = open(cancellation({
        outcome: { value: 'İptal işlendi ve 2 adet stoğa eklendi', tone: 'success' },
        stockReturns: [{ orderNumber: '11900000001', lines: [
          { quantity: 1, returned: 1, modelCode: 'MZ030DDEY', name: 'Kadın Hardal Damla Desenli Taşlı Yırtmaçlı Likralı Anne Penye Bluz', variant: 'Hardal / XL', barcode: 'MZ030DDEY32' },
          { quantity: 1, returned: 1, modelCode: 'MZ018HD', name: 'Kadın Yeşil Halka Şerit Desenli Taşlı Yırtmaçlı Likralı Viskon Anne Penye Bluz', variant: 'Yeşil / XL', barcode: 'MZ018HD11' }
        ] }]
      }))
      const lines = Array.from(row('Stoğa Dönen')!.querySelectorAll('.rv-stock-returns-line'))
      expect(lines.map(line => line.textContent)).toEqual([
        '1 ×MZ030DDEY, Hardal / XL, Kadın Hardal Damla Desenli Taşlı Yırtmaçlı Likralı Anne Penye Bluz',
        '1 ×MZ018HD, Yeşil / XL, Kadın Yeşil Halka Şerit Desenli Taşlı Yırtmaçlı Likralı Viskon Anne Penye Bluz'
      ])
      // The long name is cut on screen by CSS; the whole text, with the barcode, is the line's tooltip.
      expect(lines[0].getAttribute('title')).toBe('MZ030DDEY, Hardal / XL, Kadın Hardal Damla Desenli Taşlı Yırtmaçlı Likralı Anne Penye Bluz, MZ030DDEY32')
      expect(row('Stoğa Dönen')!.querySelector('.rv-stock-returns-order')).toBeNull()
      expect(row('Sonuç')?.querySelector('dd')?.textContent).toBe('İptal işlendi ve 2 adet stoğa eklendi')
      expect(row('Sonuç')?.querySelector('dd')?.className).toBe('is-success')
    })

    it('says what did not go back to stock and groups several orders', () => {
      const { row } = open(cancellation({
        message: '2 Trendyol siparişi iptal edildi ve 1 adet ürün stoğa geri eklendi.',
        outcome: { value: 'İptal işlendi ve 1 adet stoğa eklendi', tone: 'success' },
        stockReturns: [
          { orderNumber: '1001', lines: [{ quantity: 1, returned: 1, modelCode: 'MZ1', name: 'Bluz', variant: 'Mavi / M' }] },
          { orderNumber: '1002', lines: [{ quantity: 2, returned: 0, name: 'Eşleşmemiş Ürün', barcode: '869', note: 'Ürün eşleşmemiş' }, { quantity: 3, returned: 1, modelCode: 'MZ2', name: 'Elbise' }] }
        ]
      }))
      const list = row('İptal Edilen')!
      expect(Array.from(list.querySelectorAll('.rv-stock-returns-order')).map(item => item.textContent)).toEqual(['1001', '1002'])
      const lines = Array.from(list.querySelectorAll('.rv-stock-returns-line'))
      expect(lines.map(line => line.querySelector('.rv-stock-returns-main')?.textContent)).toEqual(['1 ×MZ1, Mavi / M, Bluz', '2 ×Eşleşmemiş Ürün', '1 ×MZ2, Elbise'])
      expect(lines.map(line => line.querySelector('.rv-stock-returns-note')?.textContent ?? null)).toEqual([null, 'Stoğa eklenmedi: Ürün eşleşmemiş', '2 adet stoğa eklenmedi'])
    })

    it('shows an older cancellation without a list and without calling it partly done', () => {
      const { panel, row } = open(cancellation({}))
      expect(panel.querySelector('.rv-stock-returns')).toBeNull()
      expect(row('Sonuç')?.querySelector('dd')?.textContent).toBe('İptal işlendi')
      expect(panel.textContent).not.toContain('Kısmen tamamlandı')
    })
  })

  it('opens a collapsed burst with its count and the records it touched', async () => {
    const onNavigate = vi.fn()
    const panel = render([{
      id: 'b', message: 'Pazarama yayın durumu sorgulanamadı (p2).', kind: 'error', createdAt: now, read: false, title: 'Yayın Durumu Sorgulanamadı', platformCode: 'PAZARAMA',
      count: 3, groupMessage: '{count} ürün için Pazarama yayın durumu sorgulanamadı.',
      items: [{ kind: 'product', id: 'p2', label: 'Ürün B', href: '/products/p2' }, { kind: 'product', id: 'p1', label: 'Ürün A', href: '/products/p1' }]
    }], onNavigate)
    expect(panel.querySelector('.rv-notification-count')?.textContent).toBe('3×')
    expect(panel.querySelector('.rv-notification-text')?.textContent).toBe('2 ürün için Pazarama yayın durumu sorgulanamadı.')
    await openRecords(panel)
    const links = Array.from(panel.querySelectorAll<HTMLButtonElement>('.rv-notification-items button'))
    expect(links.map(link => link.textContent)).toEqual(['Ürün B', 'Ürün A'])
    act(() => links[1].click())
    expect(onNavigate).toHaveBeenCalledWith('/products/p1')
  })

  // Owner, 13 Dec 2026: seven colour cards of one model were seven identical lines; now one row names the colours.
  it('lists the colour cards of one model on one row with a link per colour', async () => {
    const onNavigate = vi.fn()
    const colours = ['Yeşil', 'Siyah', 'Bordo', 'Lacivert', 'Gri', 'Bej', 'Ekru']
    const panel = render([{
      id: 'd', message: 'Hepsiburada: pazaryerinden oluşturulan yayın profilinde Teslimat Süresi yok; ürün kartındaki 2 gün gönderildi.', kind: 'info', createdAt: now, read: false,
      title: 'Ürün Kartındaki Değer Gönderildi', platformCode: 'HEPSIBURADA', operation: 'Platformlarda Güncelle', actor: 'emre', source: 'Ürünler', count: 7, jobId: 'job-1', href: '/products',
      items: colours.map((colour, index) => ({ kind: 'product' as const, id: `p${index}`, label: 'Kadın V Yaka Bluz (SLR007VCD)', href: `/products/p${index}`, colour }))
    }], onNavigate)
    await openRecords(panel)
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

  it('names only a count for colour cards saved before colours were kept', async () => {
    const panel = render([{
      id: 'e', message: 'x', kind: 'info', createdAt: now, read: false, title: 'Bildirim', count: 3,
      items: Array.from({ length: 3 }, (_, index) => ({ kind: 'product' as const, id: `p${index}`, label: 'Bluz (SLR007)', href: `/products/p${index}` }))
    }])
    await openRecords(panel)
    expect(panel.querySelector('.rv-notification-item-chips > span')?.textContent).toBe('3 kayıt')
    expect(Array.from(panel.querySelectorAll('.rv-notification-item-chips button')).map(chip => chip.textContent)).toEqual(['1', '2', '3'])
  })

  it('still renders a notification saved before titles and platforms existed', () => {
    const panel = render([{ id: 'c', message: 'Yayın durumunu sorgulamak için etkin Trendyol, Hepsiburada, Shopify veya N11 bağlantısı gerekir.', kind: 'error', createdAt: now, read: true, href: '/products', actionLabel: 'Ürünlere Git' }])
    expect(panel.querySelector('.rv-notification-title')?.textContent).toBe('Yayın Durumu Sorgulanamadı')
    expect(panel.querySelector('.rv-notification-text')?.textContent).toMatch(/^Yayın durumunu sorgulamak için etkin Trendyol/)
    expect(panel.querySelector('.rv-notification-logo')).toBeNull()
  })
})

describe('opening the panel', () => {
  const many = (count: number): AppNotification[] => Array.from({ length: count }, (_, index) => ({
    id: `n${index}`, message: `Bildirim ${index}`, title: `Bildirim ${index}`, kind: 'info', createdAt: now, read: false
  }))

  it('draws only the first rows in its first frame and the rest once it has opened', async () => {
    const frames: FrameRequestCallback[] = []
    vi.spyOn(window, 'requestAnimationFrame').mockImplementation(callback => { frames.push(callback); return frames.length })
    try {
      const panel = render(many(20))
      expect(panel.querySelectorAll('.rv-notification-history-item')).toHaveLength(notificationPanelFirstFrameCards)
      expect(panel.querySelector('[role="tab"] b')?.textContent).toBe('20 okunmamış')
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

// Owner, 27 Dec 2026: four tabs, one stream, nothing unread lost. The panel on the real history, as the shell draws it.
describe('the bell on its history', () => {
  const at = (minutes: number) => new Date(Date.parse(now) - minutes * 60_000).toISOString()
  const entry = (id: string, minutes: number, patch: Partial<AppNotification> = {}): AppNotification =>
    ({ id, message: `${id} iletisi`, title: id, kind: 'success', createdAt: at(minutes), read: false, recorded: true, ...patch })
  const order = (id: string, minutes: number, platformCode: string, count = 1, patch: Partial<AppNotification> = {}) =>
    entry(`new-orders:c:${id}`, minutes, { title: 'Yeni Sipariş', message: `${platformCode}'dan ${count} yeni sipariş geldi.`, kind: 'info', platformCode, ...patch })
  const Bell = () => {
    const [history, setHistory] = useState(readNotificationHistory)
    useEffect(() => subscribeNotificationHistory(() => setHistory(readNotificationHistory())), [])
    return <NotificationPanel notifications={history} onNavigate={() => undefined} />
  }
  let sent: Array<[string, string[]]>
  let unregister: () => void

  beforeEach(() => {
    vi.useFakeTimers({ now: new Date(now) })
    sent = []
    unregister = registerNotificationSink({ saved: () => undefined, read: ids => sent.push(['read', ids]), unread: ids => sent.push(['unread', ids]), dismissed: ids => sent.push(['dismissed', ids]) })
  })
  afterEach(() => { unregister(); vi.useRealTimers() })

  function open(history: AppNotification[]) {
    localStorage.setItem(scopedStorageKey('ravencia.notification-history'), JSON.stringify(history))
    host = document.createElement('div')
    document.body.append(host)
    root = createRoot(host)
    act(() => root?.render(<Bell />))
    return host
  }
  const click = (element: Element | null | undefined) => act(() => (element as HTMLElement).click())
  const button = (label: string) => host!.querySelector<HTMLButtonElement>(`button[aria-label="${label}"]`)
  const tab = (label: string) => Array.from(host!.querySelectorAll<HTMLButtonElement>('[role="tab"]')).find(item => item.textContent?.startsWith(label))!
  const onlyUnread = () => host!.querySelector('[role="switch"]')
  const titles = () => Array.from(host!.querySelectorAll('.rv-notification-title'), title => title.textContent)
  const row = (title: string) => Array.from(host!.querySelectorAll('.rv-notification-history-item')).find(item => item.querySelector('.rv-notification-title')?.textContent === title)!
  const undo = () => host!.querySelector<HTMLButtonElement>('.rv-notification-undo button')
  const ids = () => readNotificationHistory().map(({ id }) => id)

  it('has four tabs with their unread counts, and every row looks alike whatever its kind', () => {
    open([order('1', 1, 'TRENDYOL'), entry('Hata', 2, { kind: 'error' }), entry('Uyarı', 3, { kind: 'warning', read: true }), entry('Bilgi', 4), entry('Bilgi 2', 5)])
    expect(Array.from(host!.querySelectorAll('[role="tab"]')).map(item => item.textContent)).toEqual(['Tümü4 okunmamış', 'Sorunlar1 okunmamış', 'Siparişler1 okunmamış', 'Bilgiler2 okunmamış'])
    expect(titles()).toEqual(['Yeni Sipariş', 'Hata', 'Uyarı', 'Bilgi', 'Bilgi 2'])
    expect(new Set(Array.from(host!.querySelectorAll('.rv-notification-history-item.is-unread')).map(item => item.className)).size).toBe(1)
    expect(Array.from(host!.querySelectorAll('.rv-notification-kind')).map(badge => badge.className.split('is-')[1])).toEqual(['order', 'problem', 'problem', 'info', 'info'])
    expect(host!.querySelectorAll('.rv-notification-open')[1].textContent).toContain('Sorun, Okunmamış: Hata')
    click(tab('Sorunlar'))
    expect(titles()).toEqual(['Hata', 'Uyarı'])
  })

  it('moves between the tabs with the arrow keys, Home and End', () => {
    open([entry('Bilgi', 1)])
    const press = (key: string) => act(() => { document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true })) })
    const selected = () => host!.querySelector('[role="tab"][aria-selected="true"]')
    act(() => tab('Tümü').focus())
    const seen: Array<string | null | undefined> = []
    for (const key of ['ArrowRight', 'ArrowLeft', 'ArrowLeft', 'ArrowRight', 'End', 'Home']) { press(key); expect(document.activeElement).toBe(selected()); seen.push(selected()?.querySelector('span')?.textContent) }
    expect(seen).toEqual(['Sorunlar', 'Tümü', 'Bilgiler', 'Tümü', 'Bilgiler', 'Tümü'])
    expect(host!.querySelectorAll('[role="tab"][tabindex="0"]')).toHaveLength(1)
  })

  it('opens a row in place and reads it; the round button makes it unread again, here and on the server', () => {
    open([entry('Bilgi', 1, { href: '/products', actionLabel: 'Ürünlere Git' })])
    const opener = row('Bilgi').querySelector('.rv-notification-open')!
    click(opener)
    expect(opener.getAttribute('aria-expanded')).toBe('true')
    expect(host!.querySelector('.rv-notification-foot')?.textContent).toBe('Ürünlere GitKaldır')
    click(button('Bilgi: Okunmadı Yap'))
    expect(readNotificationHistory()[0].read).toBe(false)
    click(button('Bilgi: Okundu Yap'))
    expect(sent).toEqual([['read', ['Bilgi']], ['unread', ['Bilgi']], ['read', ['Bilgi']]])
  })

  it('opens and closes wherever the row is pressed: its logo, time, edges and Ayrıntı, but not on a button or over selected text', () => {
    const panel = render([{ id: 'a', message: 'Senkronizasyon tamamlandı.', kind: 'success', createdAt: now, read: true, title: 'Senkronizasyon Tamamlandı', href: '/jobs' }])
    const isOpen = () => panel.querySelector('.rv-notification-more') !== null
    const press = (selector: string) => act(() => { panel.querySelector(selector)!.dispatchEvent(new MouseEvent('click', { bubbles: true })) })
    for (const part of ['.rv-notification-history-item', '.rv-notification-icon', 'time', '.rv-notification-title', '.rv-notification-text']) {
      press(part)
      expect([part, isOpen()]).toEqual([part, true])
      press(part)
      expect([part, isOpen()]).toEqual([part, false])
    }
    press('.rv-notification-mark')
    expect(isOpen()).toBe(false)
    press('time')
    const selection = window.getSelection()!
    selection.selectAllChildren(panel.querySelector('.rv-notification-detail')!)
    press('.rv-notification-detail')
    expect(isOpen()).toBe(true)
    selection.removeAllRanges()
    press('.rv-notification-detail')
    expect(isOpen()).toBe(false)
  })

  it('keeps a row read under Yalnız Okunmamış in its place until the switch or the tab changes, whoever read it', () => {
    open([entry('Bir', 1), entry('Eski', 2, { read: true }), entry('İki', 3), entry('Üç', 4)])
    click(onlyUnread())
    expect(titles()).toEqual(['Bir', 'İki', 'Üç'])
    click(button('İki: Okundu Yap'))
    act(() => markNotificationRead('Üç', { local: true })) // İşlem Takibi, another tab
    expect(titles()).toEqual(['Bir', 'İki', 'Üç'])
    expect(row('İki').className).toContain('is-read')
    click(tab('Bilgiler'))
    expect(titles()).toEqual(['Bir'])
    click(onlyUnread())
    expect(titles()).toEqual(['Bir', 'Eski', 'İki', 'Üç'])
  })

  it('reads the shown tab only, and Geri Al makes exactly those unread again', () => {
    open([entry('Hata', 1, { kind: 'error' }), entry('Bilgi', 2), entry('Eski', 3, { read: true })])
    click(tab('Bilgiler'))
    click(button('Hepsini Okundu Yap'))
    expect(readNotificationHistory().map(({ read }) => read)).toEqual([false, true, true])
    expect(host!.querySelector('.rv-notification-undo')?.textContent).toBe('1 bildirim okundu yapıldı.Geri Al')
    expect(document.activeElement).toBe(undo())
    click(undo())
    expect(readNotificationHistory().map(({ read }) => read)).toEqual([false, false, true])
    expect(sent).toEqual([['read', ['Bilgi']], ['unread', ['Bilgi']]])
    expect(undo()).toBeNull()
  })

  it('clears read rows of the shown tab, never an unread one or a problem, and tells the server only when the time is over', () => {
    open([entry('Yeni', 1), entry('Okunmuş', 2, { read: true }), entry('Hata', 3, { kind: 'error', read: true }), order('1', 4, 'N11', 1, { read: true })])
    click(tab('Sorunlar'))
    expect(button('Okunmuşları Temizle')?.disabled).toBe(true)
    click(tab('Tümü'))
    click(button('Okunmuşları Temizle'))
    expect(ids()).toEqual(['Yeni', 'Hata'])
    expect(host!.querySelector('.rv-notification-undo')?.textContent).toBe('2 okunmuş bildirim kaldırıldı.Geri Al')
    act(() => { vi.advanceTimersByTime(undoOfferMs - 1) })
    expect(sent).toEqual([])
    click(undo())
    expect(ids()).toEqual(['Yeni', 'Okunmuş', 'Hata', 'new-orders:c:1'])
    act(() => { vi.advanceTimersByTime(undoOfferMs * 2) })
    expect(sent).toEqual([])
    click(button('Okunmuşları Temizle'))
    act(() => { vi.advanceTimersByTime(undoOfferMs) })
    expect(sent).toEqual([['dismissed', ['Okunmuş', 'new-orders:c:1']]])
    expect(undo()).toBeNull()
  })

  it('tells the server at once when another removal follows, the page goes away or the window closes', () => {
    open([entry('Bir', 1), entry('İki', 2), entry('Üç', 3)])
    const remove = (title: string) => { click(row(title).querySelector('.rv-notification-open')); click(host!.querySelector('.rv-notification-remove')) }
    remove('Bir')
    remove('İki')
    const dismissed = () => sent.filter(([what]) => what === 'dismissed')
    expect(dismissed()).toEqual([['dismissed', ['Bir']]])
    act(() => { window.dispatchEvent(new Event('pagehide')) })
    expect(dismissed()).toEqual([['dismissed', ['Bir']], ['dismissed', ['İki']]])
    remove('Üç')
    act(() => root?.render(null))
    expect(dismissed()).toHaveLength(3)
    expect(ids()).toEqual([])
  })

  it('folds new orders that came one after another into one row, in Tümü only', () => {
    open([order('1', 1, 'TRENDYOL', 3), order('2', 2, 'N11', 1, { read: true }), entry('Bilgi', 3), order('3', 4, 'PAZARAMA', 1, { subject: { kind: 'order', id: 'o3', label: 'PZR-3' } })])
    expect(titles()).toEqual(['4 Yeni Sipariş', 'Bilgi', 'Yeni Sipariş'])
    expect(row('4 Yeni Sipariş').querySelector('.rv-notification-text')?.textContent).toBe('Trendyol, N11')
    expect(row('Yeni Sipariş').querySelector('.rv-notification-text')?.textContent).toBe('Pazarama Sipariş No PZR-3')
    click(button('4 Yeni Sipariş: Okundu Yap'))
    expect(sent).toEqual([['read', ['new-orders:c:1']]])
    click(button('4 Yeni Sipariş: Okunmadı Yap'))
    expect(sent[1]).toEqual(['unread', ['new-orders:c:1', 'new-orders:c:2']])
    click(row('4 Yeni Sipariş').querySelector('.rv-notification-open'))
    expect(titles()).toEqual(['4 Yeni Sipariş', 'Yeni Sipariş', 'Yeni Sipariş', 'Bilgi', 'Yeni Sipariş'])
    click(tab('Siparişler'))
    expect(titles()).toEqual(['Yeni Sipariş', 'Yeni Sipariş', 'Yeni Sipariş'])
  })

  it('reads as one sentence: the logo names the marketplace, the words only when there are no others', () => {
    open([entry('Fatura Kesildi', 1, { message: 'Fatura kesildi.', platformCode: 'HEPSIBURADA' }), entry('İade', 2, { message: '3 iade onaylandı.', platformCode: 'TRENDYOL' })])
    host!.querySelectorAll('.rv-notification-text > .sr-only').forEach(name => name.remove())
    const texts = Array.from(host!.querySelectorAll('.rv-notification-text')).map(text => text.textContent)
    expect(texts).toEqual(['Hepsiburada', '3 iade onaylandı.'])
  })

  it('says plainly what an empty tab would hold', () => {
    open([entry('Eski', 1, { read: true })])
    const empty = () => host!.querySelector('.rv-notification-history-empty')?.textContent
    click(tab('Sorunlar'))
    expect(empty()).toBe('Sorun YokHatalar ve sizi bekleyen işler burada görünür.')
    click(tab('Tümü'))
    click(onlyUnread())
    expect(empty()).toBe('Okunmamış Bildirim YokHepsini görmek için Yalnız Okunmamış anahtarını kapatın.')
  })
})

describe('the day heading follows Istanbul', () => {
  it('calls 23:30 of the day before Dün at 00:30 in Istanbul, whatever the device time zone', async () => {
    const { dayLabel } = await import('./notification-stream')
    const now = new Date('2026-11-23T21:30:00Z') // 00:30 on the 24th in Istanbul (UTC+3), still the 23rd in UTC
    expect(dayLabel('2026-11-23T20:30:00Z', now)).toBe('Dün') // 23:30 on the 23rd in Istanbul
    expect(dayLabel('2026-11-23T21:10:00Z', now)).toBe('Bugün') // 00:10 on the 24th
    expect(dayLabel('2026-11-22T20:30:00Z', now)).not.toBe('Dün')
  })
})
