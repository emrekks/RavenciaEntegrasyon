import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'
import { durationText, fullStockFlow, paceText, priceFigures, runFigures, scheduleText, summaryFigures } from './full-stock-reconcile'

// Made-up store and numbers; nothing reaches a marketplace.
const summary = {
  connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağazam', eligible: true, skipReason: null, toSend: 3140, zero: 1949, positive: 1191, neverSent: 3060,
  units: 3140, batchSize: 500, expectedMinutes: 105, priceNote: 'Stokla birlikte geçerli fiyat da gönderilir.', excluded: [{ reason: 'Taslak kart; taslak hiçbir pazaryerine gönderilmez.', count: 4 }], activeRunId: null,
  priceChanges: 167, priceUp: 12, priceDown: 155, priceUnknown: 3, priceChangeTotal: 4008, priceChangeLargest: 120.5, priceChangeLargestShare: 0.18
}
const preview = { warning: 'Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur ve satıştan düşer.', toSend: 3140, zero: 1949, confirmText: 'Gönder: 3.140 teklif, 1.949 tanesi 0 stok, 167 fiyat değişiyor', connections: [summary] }
const schedule = (frequency: string, hour = 1, minute = 10) => ({ frequency, hour, minute, dayOfWeek: 1, lastStartedAt: null, version: 0, lastSkippedAt: null, lastSkipReason: null })
const overview = (run: unknown) => [{ connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağazam', automaticWritesOpen: true, schedule: schedule('OFF', 3, 0), run, lastCompletedAt: null }]

const state = vi.hoisted(() => ({ calls: [] as Array<{ path: string; key: string | null; body?: string }>, run: null as unknown, failResumePreview: false }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string, init?: RequestInit) => {
    state.calls.push({ path, key: new Headers(init?.headers).get('Idempotency-Key'), body: typeof init?.body === 'string' ? init.body : undefined })
    if (path.endsWith('/schedule')) return {}
    if (path.startsWith('/connections/full-stock-reconcile?')) return overview(state.run)
    if (path === '/connections/full-stock-reconcile/preview') return preview
    if (path === '/connections/full-stock-reconcile/runs') return { runs: [], skipped: [], replayed: false }
    if (path.endsWith('/resume')) return { ...(state.run as object), status: 'RUNNING' }
    if (path.endsWith('/end')) return { ...(state.run as object), status: 'CANCELLED' }
    if (path.endsWith('/send-missing')) return { ...(state.run as object), status: 'RUNNING' }
    if (path.endsWith('/missing-preview')) return { preview: { ...preview, toSend: 500, confirmText: 'Gönder: 500 teklif, 120 tanesi 0 stok', connections: [{ ...summary, toSend: 500 }] }, priceMode: 'STOCK', scheduledOrigin: false, heldPrices: 0, previouslyRefused: 500, refusals: [{ reason: 'HEPSIBURADA_INVENTORY_UPLOAD_REFUSED', count: 500 }] }
    if (path.endsWith('/resume-preview') && state.failResumePreview) throw new Error('Özet alınamadı.')
    if (path.endsWith('/resume-preview')) return { ...preview, toSend: 2140, confirmText: 'Gönder: 2.140 teklif, 900 tanesi 0 stok, 40 fiyat değişiyor', connections: [{ ...summary, toSend: 2140, priceChanges: 40 }] }
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer) }
})

import { FullStockReconcilePanel } from './FullStockReconcilePanel'

describe('full stock reconcile text', () => {
  it('says the schedule, the duration and the run figures', () => {
    expect(durationText(105)).toBe('1 saat 45 dakika')
    expect(durationText(15)).toBe('15 dakika')
    expect(scheduleText(schedule('OFF'))).toBe('Kapalı: yalnız siz başlatınca çalışır.')
    expect(scheduleText({ ...schedule('WEEKLY', 4, 0), version: 1 })).toBe('Her Pazartesi 04:00')
    expect(scheduleText(schedule('DAILY'))).toBe('Her gün 01:10')
    expect(scheduleText(schedule('DAILY'), false)).toBe('Her gün 01:10; otomatik fiyat-stok yazması açılınca çalışır.')
    expect(paceText(summary)).not.toContain('15 dakika')
    expect(priceFigures(summary).map(figure => figure.value)).toEqual(['167', '12 / 155', '4.008 TL', '120,5 TL · %18', '3'])
    expect(priceFigures(summary)[4].label).toBe('Fiyatı İlk Kez Gidecek')
    expect(summaryFigures(summary).map(figure => figure.value)).toEqual(['3.140', '1.949', '1.191', '3.060', '1 saat 45 dakika'])
    expect(runFigures({ id: 'r', connectionId: 'c1', status: 'RUNNING', trigger: 'MANUAL', planned: 10, zero: 2, neverSent: 3, units: 10, processed: 5, sent: 5, applied: 4, rejected: 1, unknown: 0, skipped: 0, remainingMinutes: 15, pauseReason: null, createdAt: '', completedAt: null, priceMode: 'STOCK_PRICE', priceHeld: 0, priceHeldReason: null, paceHalved: false, missing: 0, recoveryRunId: null })[0].value).toBe('5 / 10')
  })
})

// The flow row on Veri Eşitleme (owner, 2 Dec 2026).
describe('full stock flow row state', () => {
  const now = Date.parse('2030-01-02T12:00:00Z')
  const base = { connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağazam', automaticWritesOpen: true, schedule: schedule('DAILY'), run: null, lastCompletedAt: '2030-01-02T00:00:00Z' }
  const run = { id: 'r', connectionId: 'c1', status: 'RUNNING', trigger: 'SCHEDULED', planned: 3099, zero: 1895, neverSent: 0, units: 3099, processed: 1000, sent: 1000, applied: 1000, rejected: 0, unknown: 0, skipped: 0, remainingMinutes: 20, pauseReason: null, createdAt: '2030-01-02T01:10:00Z', completedAt: null, priceMode: 'STOCK_PRICE', priceHeld: 0, priceHeldReason: null, paceHalved: false, missing: 0, recoveryRunId: null }
  it('says Kapalı, Sürüyor, Duraklatıldı, İptal Edildi, Atlandı, Gecikiyor or Güncel', () => {
    expect(fullStockFlow({ ...base, schedule: schedule('OFF') }, now)).toMatchObject({ label: 'Kapalı', closed: true, enabled: false })
    expect(fullStockFlow({ ...base, automaticWritesOpen: false }, now)).toMatchObject({ label: 'Kapalı', closed: true })
    expect(fullStockFlow({ ...base, run }, now)).toMatchObject({ label: 'Sürüyor 1.000/3.099', issue: false })
    expect(fullStockFlow({ ...base, run: { ...run, status: 'PAUSED', pauseReason: 'Son partide reddedilen çok.' } }, now)).toMatchObject({ label: 'Duraklatıldı', issue: true, detail: 'Son partide reddedilen çok.' })
    expect(fullStockFlow({ ...base, run: { ...run, status: 'CANCELLED', pauseReason: 'Otomatik fiyat-stok yazması kapalı.' } }, now)).toMatchObject({ label: 'İptal Edildi', issue: true })
    expect(fullStockFlow({ ...base, schedule: { ...schedule('DAILY'), lastSkippedAt: '2030-01-02T01:10:00Z', lastSkipReason: 'Fiyat değişikliği beklenenden fazla, onayınız gerekiyor.' } }, now)).toMatchObject({ label: 'Atlandı', issue: true })
    expect(fullStockFlow({ ...base, lastCompletedAt: '2029-12-30T00:00:00Z' }, now)).toMatchObject({ label: 'Gecikiyor', issue: true })
    expect(fullStockFlow({ ...base, lastCompletedAt: null }, now)).toMatchObject({ label: 'İlk Çalışma Bekleniyor', waiting: true })
    expect(fullStockFlow(base, now)).toMatchObject({ label: 'Güncel', glyph: 'done', issue: false })
    // A recovery that completed while the first run still misses offers (live, 2 Dec 2026) still asks for attention.
    expect(fullStockFlow({ ...base, run: { ...run, status: 'COMPLETED', missing: 494, recoveryRunId: null, priceMode: 'STOCK', priceHeld: 0, priceHeldReason: null, paceHalved: false } }, now)).toMatchObject({ label: 'Eksik Bitti', issue: true })
    const done = { ...run, status: 'COMPLETED', processed: 3099, completedAt: '2030-01-02T01:40:00Z' }
    expect(fullStockFlow({ ...base, run: { ...done, priceHeld: 209, priceHeldReason: 'FIRST_PRICE', priceMode: 'STOCK_PRICE' } }, now)).toMatchObject({ label: 'Fiyat Onayı Bekliyor', waiting: true, issue: false, detail: '209 teklifin fiyatı ilk gönderim için onayınızı bekliyor; stokları gönderildi.' })
    expect(fullStockFlow({ ...base, run: { ...done, priceHeld: 3099, priceHeldReason: 'PRICE_GUARD', priceMode: 'STOCK_PRICE' } }, now)).toMatchObject({ label: 'Fiyatlar Bekletildi', issue: true })
    // PttAVM takes no stock without its price: a held product was not sent at all.
    expect(fullStockFlow({ ...base, platformCode: 'PTTAVM', run: { ...done, priceHeld: 12, priceHeldReason: 'FIRST_PRICE', priceMode: 'STOCK_PRICE' } }, now)).toMatchObject({ label: 'Fiyat Onayı Bekliyor', detail: '12 teklif onay bekliyor; fiyatı ilk kez gideceği için bu ürünler gönderilmedi.' })
  })
})

describe('FullStockReconcilePanel incomplete run', () => {
  let container: HTMLDivElement
  let root: Root
  beforeEach(() => { state.calls.length = 0; container = document.createElement('div'); document.body.appendChild(container) })
  afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = '' })
  // Live finding of 2 Dec 2026: a run that left offers unsent says Eksik Bitti and sends exactly those on one click.
  it('shows Eksik Bitti and sends the missing offers', async () => {
    state.run = { id: 'r1', connectionId: 'c1', status: 'INCOMPLETE', trigger: 'MANUAL', planned: 3169, zero: 0, neverSent: 0, units: 3169, processed: 3169, sent: 2669, applied: 2669, rejected: 0, unknown: 0, skipped: 0, remainingMinutes: 0, pauseReason: null, createdAt: '2030-01-01T00:00:00Z', completedAt: '2030-01-01T01:00:00Z', priceMode: 'STOCK', priceHeld: 0, priceHeldReason: null, paceHalved: false, missing: 500, recoveryRunId: null }
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(queryKeys.me(), { role: 'OWNER' })
    root = createRoot(container)
    await act(async () => { root.render(<QueryClientProvider client={client}><FullStockReconcilePanel connectionId="c1" onClose={() => undefined} /></QueryClientProvider>) })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    expect(document.body.textContent).toContain('Eksik Bitti')
    expect(document.body.textContent).toContain('500 teklif başarıyla gönderilemedi')
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Eksikleri Gönder')!.click() })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    // The summary comes first; nothing is sent until its confirm button.
    expect(state.calls.some(call => call.path.endsWith('/send-missing'))).toBe(false)
    expect(document.body.textContent).toContain('Bu çalışma yalnız stok gönderir.')
    expect(document.body.textContent).toContain('500 teklif daha önce reddedildi, yeniden gönderilecek')
    expect(document.body.textContent).toContain('HEPSIBURADA_INVENTORY_UPLOAD_REFUSED')
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent === 'Gönder: 500 teklif, 120 tanesi 0 stok')!.click() })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    expect(state.calls.filter(call => call.path === '/connections/full-stock-reconcile/runs/r1/send-missing')).toHaveLength(1)
  })
})

describe('FullStockReconcilePanel', () => {
  let container: HTMLDivElement
  let root: Root

  beforeEach(() => {
    state.calls.length = 0
    state.run = null
    state.failResumePreview = false
    container = document.createElement('div')
    document.body.appendChild(container)
  })

  afterEach(() => {
    act(() => root.unmount())
    container.remove()
    document.body.innerHTML = ''
  })

  async function render() {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(queryKeys.me(), { role: 'OWNER' })
    root = createRoot(container)
    await act(async () => { root.render(<QueryClientProvider client={client}><FullStockReconcilePanel connectionId="c1" onClose={() => undefined} /></QueryClientProvider>) })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
  }

  it('shows the server summary before anything is sent and starts once with one key', async () => {
    await render()
    expect(document.body.textContent).toContain('Kapalı: yalnız siz başlatınca çalışır.')
    const startButton = [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Şimdi Çalıştır')!
    await act(async () => { startButton.click() })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    expect(state.calls.map(call => call.path)).not.toContain('/connections/full-stock-reconcile/runs')
    const text = document.body.textContent ?? ''
    expect(text).toContain(preview.warning)
    expect(text).toContain('Taslak kart; taslak hiçbir pazaryerine gönderilmez.')
    expect(text).toContain('Excel’e Aktar')
    // The price changes are shown beside the stock numbers before anything is sent.
    expect(text).toContain('Fiyatı Değişecek')
    expect(text).toContain('12 / 155')
    expect(text).toContain('12 teklifin fiyatı panel fiyatına çıkacak, 155 teklifin fiyatı panel fiyatına inecek, 3 teklifin fiyatı ilk kez gönderilecek.')
    const confirm = [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Gönder: 3.140 teklif, 1.949 tanesi 0 stok, 167 fiyat değişiyor')!
    await act(async () => { confirm.click() })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    const starts = state.calls.filter(call => call.path === '/connections/full-stock-reconcile/runs')
    expect(starts).toHaveLength(1)
    expect(starts[0].key).toMatch(/\S/)
  })

  it('shows the stored schedule in the window, saves only a changed form and sends the stored hour', async () => {
    await render()
    const save = () => [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Ayarı Kaydet')!
    expect(document.querySelector('.rr-modal.fsr-window')).not.toBeNull()
    expect(save().disabled).toBe(true)
    const toggle = document.querySelector<HTMLInputElement>('input[role=switch]')!
    await act(async () => { toggle.click() })
    expect(document.body.textContent).toContain('Her gün 03:00')
    expect(save().disabled).toBe(false)
    await act(async () => { save().click() })
    const put = state.calls.find(call => call.path.endsWith('/schedule'))!
    expect(JSON.parse(put.body!)).toMatchObject({ frequency: 'DAILY', hour: 3, minute: 0 })
  })

  it('shows a running run with its progress and Durdur, and no second start', async () => {
    state.run = { id: 'r1', connectionId: 'c1', status: 'RUNNING', trigger: 'MANUAL', planned: 3140, zero: 1949, neverSent: 3060, units: 3140, processed: 1000, sent: 1000, applied: 990, rejected: 4, unknown: 6, skipped: 0, remainingMinutes: 75, pauseReason: null, createdAt: '2026-11-30T12:00:00Z', completedAt: null, priceMode: 'STOCK_PRICE', priceHeld: 0, priceHeldReason: null, paceHalved: false, missing: 0, recoveryRunId: null }
    await render()
    expect(document.body.textContent).toContain('Elle başlatılan uzlaştırma sürüyor')
    expect(document.body.textContent).toContain('1.000 / 3.140')
    expect(document.querySelector('[role=progressbar]')!.getAttribute('aria-valuenow')).toBe('32')
    expect([...document.querySelectorAll<HTMLButtonElement>('button')].some(button => button.textContent === 'Durdur')).toBe(true)
    expect([...document.querySelectorAll<HTMLButtonElement>('button')].some(button => button.textContent === 'Çalışmayı Bitir')).toBe(false)
    expect([...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Şimdi Çalıştır')!.disabled).toBe(true)
  })

  it('continues a paused run only after Devam Et shows what is left', async () => {
    state.run = { id: 'r1', connectionId: 'c1', status: 'PAUSED', trigger: 'MANUAL', planned: 3140, zero: 1949, neverSent: 3060, units: 3140, processed: 1000, sent: 1000, applied: 990, rejected: 4, unknown: 6, skipped: 0, remainingMinutes: 75, pauseReason: 'Otomatik fiyat-stok yazması kapalı.', createdAt: '2026-11-30T12:00:00Z', completedAt: null, priceMode: 'STOCK_PRICE', priceHeld: 0, priceHeldReason: null, paceHalved: false, missing: 0, recoveryRunId: null }
    await render()
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Devam Et')!.click() })
    expect(state.calls.some(call => call.path.endsWith('/resume'))).toBe(false)
    expect(document.body.textContent).toContain('Kalan 2.140 teklifin panel stoğu ve geçerli fiyatı gönderilecek')
    // Until the server's summary is in, the window's Devam Et cannot be pressed.
    expect([...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent === 'Devam Et')!.disabled).toBe(true)
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    // Devam Et shows the server's summary of what is left, prices included.
    expect(document.body.textContent).toContain('Gönder: 2.140 teklif, 900 tanesi 0 stok, 40 fiyat değişiyor')
    expect(state.calls.some(call => call.path === '/connections/full-stock-reconcile/runs/r1/resume-preview')).toBe(true)
    const confirm = [...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent === 'Devam Et')!
    await act(async () => { confirm.click() })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    expect(state.calls.filter(call => call.path.endsWith('/resume'))).toHaveLength(1)
  })

  // Scan of 1 Dec 2026 (O-6): a paused run has no Durdur; Çalışmayı Bitir ends it after saying what stays unsent.
  it('keeps Devam Et shut while the summary of what is left fails', async () => {
    state.failResumePreview = true
    state.run = { id: 'r1', connectionId: 'c1', status: 'PAUSED', trigger: 'MANUAL', planned: 3140, zero: 1949, neverSent: 3060, units: 3140, processed: 1000, sent: 1000, applied: 990, rejected: 4, unknown: 6, skipped: 0, remainingMinutes: 75, pauseReason: null, createdAt: '2026-11-30T12:00:00Z', completedAt: null, priceMode: 'STOCK_PRICE', priceHeld: 0, priceHeldReason: null, paceHalved: false, missing: 0, recoveryRunId: null }
    await render()
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Devam Et')!.click() })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    const confirm = [...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent === 'Devam Et')!
    expect(confirm.disabled).toBe(true)
    await act(async () => { confirm.click() })
    expect(state.calls.some(call => call.path.endsWith('/resume'))).toBe(false)
  })

  it('ends a paused run only after Çalışmayı Bitir says what stays unsent, and offers no Durdur', async () => {
    state.run = { id: 'r1', connectionId: 'c1', status: 'PAUSED', trigger: 'MANUAL', planned: 3140, zero: 1949, neverSent: 3060, units: 3140, processed: 1000, sent: 1000, applied: 990, rejected: 4, unknown: 6, skipped: 0, remainingMinutes: 75, pauseReason: 'Sizin tarafınızdan durduruldu.', createdAt: '2026-11-30T12:00:00Z', completedAt: null, priceMode: 'STOCK_PRICE', priceHeld: 0, priceHeldReason: null, paceHalved: false, missing: 0, recoveryRunId: null }
    await render()
    expect([...document.querySelectorAll<HTMLButtonElement>('button')].some(button => button.textContent === 'Durdur')).toBe(false)
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Çalışmayı Bitir')!.click() })
    expect(state.calls.some(call => call.path.endsWith('/end'))).toBe(false)
    expect(document.body.textContent).toContain('1.000 teklif gönderildi; 2.140 teklif gönderilmeden kalır')
    const confirm = [...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent === 'Çalışmayı Bitir')!
    await act(async () => { confirm.click() })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    expect(state.calls.filter(call => call.path === '/connections/full-stock-reconcile/runs/r1/end')).toHaveLength(1)
  })
})
