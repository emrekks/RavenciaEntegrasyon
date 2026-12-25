import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'
import { allowedMode, durationText, fullStockFlow, fullStockFlowGlyph, fullStockHint, gateStatus, gateText, modeOptionsFor, modeLabel, nightlyFigures, paceText, phaseText, priceFigures, runFigures, scheduleText, summaryFigures } from './full-stock-reconcile'

// Made-up store and numbers; nothing reaches a marketplace.
const summary = {
  connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağazam', eligible: true, skipReason: null, toSend: 3140, zero: 1949, positive: 1191, neverSent: 3060,
  units: 3140, batchSize: 500, expectedMinutes: 105, priceNote: 'Stokla birlikte geçerli fiyat da gönderilir.', excluded: [{ reason: 'Taslak kart; taslak hiçbir pazaryerine gönderilmez.', count: 4 }], activeRunId: null,
  priceChanges: 167, priceUp: 12, priceDown: 155, priceUnknown: 3, priceChangeTotal: 4008, priceChangeLargest: 120.5, priceChangeLargestShare: 0.18
}
const preview = {
  warning: 'Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur ve satıştan düşer.',
  toSend: 3140,
  zero: 1949,
  confirmText: 'Gönder: 3.140 teklif, 1.949 tanesi 0 stok, 167 fiyat değişiyor',
  connections: [summary]
}
const schedule = (frequency: string, hour = 1, minute = 10) => ({ frequency, hour, minute, dayOfWeek: 1, lastStartedAt: null, version: 0, lastSkippedAt: null, lastSkipReason: null, mode: 'FULL', cycleMode: null, closedFrequency: null, closedCycleMode: null })
const overview = (run: unknown) => [
  { connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağazam', automaticWritesOpen: true, schedule: schedule('OFF', 3, 0), run, lastCompletedAt: null, lastNightly: null, gate: state.gate, openDiffProblem: 0 }
]

const state = vi.hoisted(() => ({ calls: [] as Array<{ path: string; key: string | null; body?: string }>, run: null as unknown, failResumePreview: false, gate: null as unknown, holdResumePreview: null as Promise<void> | null }))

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
    if (
      path.endsWith('/missing-preview')
    ) return {
      preview: { ...preview, toSend: 500, confirmText: 'Gönder: 500 teklif, 120 tanesi 0 stok', connections: [{ ...summary, toSend: 500 }] },
      priceMode: 'STOCK',
      scheduledOrigin: false,
      heldPrices: 0,
      previouslyRefused: 500,
      refusals: [{ reason: 'HEPSIBURADA_INVENTORY_UPLOAD_REFUSED', count: 500 }]
    }
    if (
      path.includes('/lines?open=true')
    ) return [
      {
        variantId: 'v1',
        sku: 'KZK-01-M',
        modelCode: 'KZK-01',
        readOutcome: 'DIFFERENT',
        diffFields: ['STOCK'],
        outcome: 'NOT_REFLECTED',
        outcomeLabel: 'Kapanmadı: pazaryeri gönderileni göstermiyor',
        outcomeKind: 'OPEN',
        note: null,
        panelStock: 5,
        marketStock: 7,
        sentQuantity: 5,
        verifyStock: 7,
        panelSale: 500,
        marketSale: 500,
        sentSale: 500,
        verifySale: 500,
        problem: true
      },
      {
        variantId: 'v2',
        sku: 'KZK-01-L',
        modelCode: 'KZK-01',
        readOutcome: 'UNREADABLE_SENT',
        diffFields: [],
        outcome: 'NOT_PROVEN_UNREADABLE',
        outcomeLabel: 'Kanıtlanamadı: kanıt okumasında değer yok',
        outcomeKind: 'NOT_PROVEN',
        note: null,
        panelStock: 3,
        marketStock: null,
        sentQuantity: 3,
        verifyStock: null,
        panelSale: 500,
        marketSale: 500,
        sentSale: 500,
        verifySale: 500,
        problem: false
      },
      {
        variantId: 'v3',
        sku: 'KZK-01-XL',
        modelCode: 'KZK-01',
        readOutcome: 'MISSING_CONFIRMED',
        diffFields: [],
        outcome: 'NOT_SENT_NOT_LISTED',
        outcomeLabel: 'Gönderilmedi: pazaryerinde bulunamadı',
        outcomeKind: 'NOT_LISTED',
        note: null,
        panelStock: null,
        marketStock: null,
        sentQuantity: null,
        verifyStock: null,
        panelSale: null,
        marketSale: null,
        sentSale: null,
        verifySale: null,
        problem: false
      }
    ]
    if (path.endsWith('/resume-preview') && state.holdResumePreview) await state.holdResumePreview
    if (path.endsWith('/resume-preview') && state.failResumePreview) throw new Error('Özet alınamadı.')
    if (path.endsWith('/resume-preview')) return { ...preview, toSend: 2140, confirmText: 'Gönder: 2.140 teklif, 900 tanesi 0 stok, 40 fiyat değişiyor', connections: [{ ...summary, toSend: 2140, priceChanges: 40 }] }
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer) }
})

import { FullStockReconcilePanel } from './FullStockReconcilePanel'
import { settleWhileBusy, until } from '../../../test/render'

let busyClient: QueryClient | null = null

// The window's dialogs load on demand: wait until the opened one is drawn (an RrModal besides the window).
async function dialogLoaded() {
  await until(() => !(document.querySelectorAll('.rr-modal').length < 2), 'the expected content')
}

describe('full stock reconcile text', () => {
  it('says the schedule, the duration and the run figures', () => {
    expect(durationText(105)).toBe('1 saat 45 dakika')
    expect(durationText(15)).toBe('15 dakika')
    expect(scheduleText(schedule('OFF'))).toBe('Kapalı: yalnız siz başlatınca çalışır.')
    expect(scheduleText({ ...schedule('WEEKLY', 4, 0), version: 1 })).toBe('Her Pazartesi 04:00')
    expect(scheduleText(schedule('DAILY'))).toBe('Her gün 01:10')
    expect(scheduleText(schedule('DAILY'), false)).toBe('Her gün 01:10; otomatik fiyat-stok yazması açılınca çalışır.')
    expect(paceText(summary)).not.toContain('15 dakika')
    expect(priceFigures(summary).map(figure => figure.value)).toEqual(['167', '12 / 155', '4.008 TL', '120,5 TL, %18', '3'])
    expect(priceFigures(summary)[4].label).toBe('Fiyatı İlk Kez Gidecek')
    expect(summaryFigures(summary).map(figure => figure.value)).toEqual(['3.140', '1.949', '1.191', '3.060', '1 saat 45 dakika'])
    expect(runFigures({
      id: 'r',
      connectionId: 'c1',
      status: 'RUNNING',
      trigger: 'MANUAL',
      planned: 10,
      zero: 2,
      neverSent: 3,
      units: 10,
      processed: 5,
      sent: 5,
      applied: 4,
      rejected: 1,
      unknown: 0,
      skipped: 0,
      remainingMinutes: 15,
      pauseReason: null,
      createdAt: '',
      completedAt: null,
      priceMode: 'STOCK_PRICE',
      priceHeld: 0,
      priceHeldReason: null,
      paceHalved: false,
      missing: 0,
      recoveryRunId: null,
      mode: 'FULL',
      nightly: null
    })[
      0
    ].value).toBe('5 / 10')
  })
})

// The flow row on Veri Eşitleme (owner, 2 Dec 2026).
describe('full stock flow row state', () => {
  const now = Date.parse('2030-01-02T12:00:00Z')
  const base = {
    connectionId: 'c1',
    platformCode: 'TRENDYOL',
    displayName: 'Trendyol Mağazam',
    automaticWritesOpen: true,
    schedule: schedule('DAILY'),
    run: null,
    lastCompletedAt: '2030-01-02T00:00:00Z',
    lastNightly: null,
    gate: null,
    openDiffProblem: 0
  }
  const run = {
    id: 'r',
    connectionId: 'c1',
    status: 'RUNNING',
    trigger: 'SCHEDULED',
    planned: 3099,
    zero: 1895,
    neverSent: 0,
    units: 3099,
    processed: 1000,
    sent: 1000,
    applied: 1000,
    rejected: 0,
    unknown: 0,
    skipped: 0,
    remainingMinutes: 20,
    pauseReason: null,
    createdAt: '2030-01-02T01:10:00Z',
    completedAt: null,
    priceMode: 'STOCK_PRICE',
    priceHeld: 0,
    priceHeldReason: null,
    paceHalved: false,
    missing: 0,
    recoveryRunId: null,
    mode: 'FULL',
    nightly: null
  }
  it('says Kapalı, Sürüyor, Duraklatıldı, İptal Edildi, Atlandı, Gecikiyor or Güncel', () => {
    expect(fullStockFlow({ ...base, schedule: schedule('OFF') }, now)).toMatchObject({ label: 'Kapalı', closed: true, enabled: false })
    expect(fullStockFlow({ ...base, automaticWritesOpen: false }, now)).toMatchObject({ label: 'Kapalı', closed: true })
    expect(fullStockFlow({ ...base, run }, now)).toMatchObject({ label: 'Sürüyor 1.000/3.099', issue: false })
    expect(fullStockFlow({ ...base, run: { ...run, status: 'PAUSED', pauseReason: 'Son partide reddedilen çok.' } }, now)).toMatchObject({ label: 'Duraklatıldı', issue: true, detail: 'Son partide reddedilen çok.' })
    expect(fullStockFlow({ ...base, run: { ...run, status: 'CANCELLED', pauseReason: 'Otomatik fiyat-stok yazması kapalı.' } }, now)).toMatchObject({ label: 'İptal Edildi', issue: true })
    expect(fullStockFlow({ ...base, schedule: { ...schedule('DAILY'), lastSkippedAt: '2030-01-02T01:10:00Z', lastSkipReason: 'Fiyat değişikliği beklenenden fazla, onayınız gerekiyor.' } }, now)).toMatchObject({ label: 'Atlandı', issue: true })
    expect(fullStockFlow({ ...base, lastCompletedAt: '2029-12-30T00:00:00Z' }, now)).toMatchObject({ label: 'Gecikiyor', issue: true })
    expect(fullStockFlow({ ...base, lastCompletedAt: null }, now)).toMatchObject({ label: 'İlk Çalışma Bekleniyor', waiting: true, issue: false })
    expect(fullStockFlow(base, now)).toMatchObject({ label: 'Güncel', glyph: 'done', issue: false })
    // A recovery that completed while the first run still misses offers (live, 2 Dec 2026) still asks for attention.
    expect(fullStockFlow({ ...base, run: { ...run, status: 'COMPLETED', missing: 494, recoveryRunId: null, priceMode: 'STOCK', priceHeld: 0, priceHeldReason: null, paceHalved: false } }, now)).toMatchObject({ label: 'Eksik Bitti', issue: true })
    const done = { ...run, status: 'COMPLETED', processed: 3099, completedAt: '2030-01-02T01:40:00Z' }
    expect(fullStockFlow(
      { ...base, run: { ...done, priceHeld: 209, priceHeldReason: 'FIRST_PRICE', priceMode: 'STOCK_PRICE' } },
      now
    )).toMatchObject({
      label: 'Fiyat Onayı Bekliyor',
      waiting: false,
      issue: true,
      ownerWaits: true,
      detail: '209 teklifin fiyatı onayınızı bekliyor: ilk kez gidecek fiyat kendiliğinden gönderilmez, stoklar gönderildi.'
    })
    expect(fullStockFlow({ ...base, run: { ...done, priceHeld: 3099, priceHeldReason: 'PRICE_GUARD', priceMode: 'STOCK_PRICE' } }, now)).toMatchObject({ label: 'Fiyat Onayı Bekliyor', issue: true, ownerWaits: true })
    // PttAVM takes no stock without its price: a held product was not sent at all.
    expect(fullStockFlow(
      { ...base, platformCode: 'PTTAVM', run: { ...done, priceHeld: 12, priceHeldReason: 'FIRST_PRICE', priceMode: 'STOCK_PRICE' } },
      now
    )).toMatchObject({
      label: 'Fiyat Onayı Bekliyor',
      detail: '12 teklifin fiyatı onayınızı bekliyor: ilk kez gidecek fiyat kendiliğinden gönderilmez, bu ürünler gönderilmedi.'
    })
  })

  // Coordinator, 6 Dec 2026: a run that cannot go on until the owner approves or decides asks for attention (Dikkat
  // İsteyenler, tab badges, Dikkat chip) and says what he must do; one with nothing to do yet only waits.
  const owner = (flow: ReturnType<typeof fullStockFlow>) => ({ issue: flow.issue, waiting: flow.waiting, ownerWaits: flow.ownerWaits === true, glyph: fullStockFlowGlyph(flow) })
  it('lists held first prices as waiting for the owner, with how to send them', () => {
    const done = { ...run, status: 'COMPLETED', processed: 3099, completedAt: '2030-01-02T01:40:00Z' }
    const flow = fullStockFlow({ ...base, run: { ...done, priceHeld: 209, priceHeldReason: 'FIRST_PRICE', priceMode: 'STOCK_PRICE' } }, now)
    expect(owner(flow)).toEqual({ issue: true, waiting: false, ownerWaits: true, glyph: { state: 'partial', label: 'Kararınızı bekliyor' } })
    expect(flow.ownerAction).toBe('Fiyat, ürünün panelde fiyatı değişince gider; Tam Gönderim ise mağazanın bütün stok ve fiyatlarını gönderir.')
  })
  it('lists prices held by the price guard as waiting for the owner', () => {
    const done = { ...run, status: 'COMPLETED', processed: 3099, completedAt: '2030-01-02T01:40:00Z' }
    expect(owner(fullStockFlow({ ...base, run: { ...done, priceHeld: 3099, priceHeldReason: 'PRICE_GUARD', priceMode: 'STOCK_PRICE' } }, now))).toMatchObject({ issue: true, waiting: false, ownerWaits: true })
  })
  it('lists an hourly round stopped by the difference cap (K7) as waiting for approval, another stop as an issue only', () => {
    const nightly = (awaitingApproval: boolean) => ({ breaker: 'DIFF_CAP', breakerLabel: 'Fark sayısı tavanın üstünde', awaitingApproval })
    const capped = fullStockFlow({ ...base, run: { ...run, status: 'COMPLETED', nightly: nightly(true) } } as never, now)
    expect(capped.label).toBe('Tur Durduruldu')
    expect(owner(capped)).toMatchObject({ issue: true, waiting: false, ownerWaits: false, glyph: { state: 'partial', label: 'Dikkat gerekiyor' } })
    expect(owner(fullStockFlow({ ...base, run: { ...run, status: 'COMPLETED', nightly: nightly(false) } } as never, now))).toMatchObject({ issue: true, ownerWaits: false, glyph: { state: 'partial', label: 'Dikkat gerekiyor' } })
  })
  it('lists a paused run as waiting for Devam Et or Çalışmayı Bitir', () => {
    const flow = fullStockFlow({ ...base, run: { ...run, status: 'PAUSED', pauseReason: 'Son partide reddedilen çok.' } }, now)
    expect(owner(flow)).toMatchObject({ issue: true, waiting: false, ownerWaits: true })
    expect(flow.ownerAction).toBe('Devam Et ya da Çalışmayı Bitir ile karar verin.')
  })
  it('only waits, never asks for attention, while its first run is not due', () => {
    expect(owner(fullStockFlow({ ...base, lastCompletedAt: null }, now))).toEqual({ issue: false, waiting: true, ownerWaits: false, glyph: { state: 'waiting', label: 'Beklemede' } })
  })
})

describe('FullStockReconcilePanel incomplete run', () => {
  let container: HTMLDivElement
  let root: Root
  beforeEach(() => { state.calls.length = 0; container = document.createElement('div'); document.body.appendChild(container) })
  afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = '' })
  // Live finding of 2 Dec 2026: a run that left offers unsent says Eksik Bitti and sends exactly those on one click.
  it('shows Eksik Bitti and sends the missing offers', async () => {
    state.run = {
      id: 'r1',
      connectionId: 'c1',
      status: 'INCOMPLETE',
      trigger: 'MANUAL',
      planned: 3169,
      zero: 0,
      neverSent: 0,
      units: 3169,
      processed: 3169,
      sent: 2669,
      applied: 2669,
      rejected: 0,
      unknown: 0,
      skipped: 0,
      remainingMinutes: 0,
      pauseReason: null,
      createdAt: '2030-01-01T00:00:00Z',
      completedAt: '2030-01-01T01:00:00Z',
      priceMode: 'STOCK',
      priceHeld: 0,
      priceHeldReason: null,
      paceHalved: false,
      missing: 500,
      recoveryRunId: null
    }
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    busyClient = client
    client.setQueryData(queryKeys.me(), { role: 'OWNER' })
    root = createRoot(container)
    await act(async () => { root.render(<QueryClientProvider client={client}><FullStockReconcilePanel connectionId="c1" onClose={() => undefined} /></QueryClientProvider>) })
    await settleWhileBusy(busyClient, 1, 20)
    expect(document.body.textContent).toContain('Eksik Bitti')
    expect(document.body.textContent).toContain('500 teklif başarıyla gönderilemedi')
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Eksikleri Gönder')!.click() })
    await dialogLoaded()
    await settleWhileBusy(busyClient, 1, 20)
    // The summary comes first; nothing is sent until its confirm button.
    expect(state.calls.some(call => call.path.endsWith('/send-missing'))).toBe(false)
    expect(document.body.textContent).toContain('Bu çalışma yalnız stok gönderir.')
    expect(document.body.textContent).toContain('500 teklif daha önce reddedildi, yeniden gönderilecek')
    expect(document.body.textContent).toContain('HEPSIBURADA_INVENTORY_UPLOAD_REFUSED')
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent === 'Gönder: 500 teklif, 120 tanesi 0 stok')!.click() })
    await settleWhileBusy(busyClient, 1, 20)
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
    state.holdResumePreview = null
    state.gate = null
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
    busyClient = client
    client.setQueryData(queryKeys.me(), { role: 'OWNER' })
    root = createRoot(container)
    await act(async () => { root.render(<QueryClientProvider client={client}><FullStockReconcilePanel connectionId="c1" onClose={() => undefined} /></QueryClientProvider>) })
    await settleWhileBusy(busyClient, 1, 20)
  }

  it('shows the server summary before anything is sent and starts once with one key', async () => {
    await render()
    expect(document.body.textContent).toContain('Kapalı: yalnız siz başlatınca çalışır.')
    const startButton = [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Şimdi Çalıştır')!
    await act(async () => { startButton.click() })
    await dialogLoaded()
    await settleWhileBusy(busyClient, 1, 20)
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
    await settleWhileBusy(busyClient, 1, 20)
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
    state.run = {
      id: 'r1',
      connectionId: 'c1',
      status: 'RUNNING',
      trigger: 'MANUAL',
      planned: 3140,
      zero: 1949,
      neverSent: 3060,
      units: 3140,
      processed: 1000,
      sent: 1000,
      applied: 990,
      rejected: 4,
      unknown: 6,
      skipped: 0,
      remainingMinutes: 75,
      pauseReason: null,
      createdAt: '2026-11-30T12:00:00Z',
      completedAt: null,
      priceMode: 'STOCK_PRICE',
      priceHeld: 0,
      priceHeldReason: null,
      paceHalved: false,
      missing: 0,
      recoveryRunId: null
    }
    await render()
    expect(document.body.textContent).toContain('Elle başlatılan kontrol sürüyor')
    expect(document.body.textContent).toContain('1.000 / 3.140')
    expect(document.querySelector('[role=progressbar]')!.getAttribute('aria-valuenow')).toBe('32')
    expect([...document.querySelectorAll<HTMLButtonElement>('button')].some(button => button.textContent === 'Durdur')).toBe(true)
    expect([...document.querySelectorAll<HTMLButtonElement>('button')].some(button => button.textContent === 'Çalışmayı Bitir')).toBe(false)
    expect([...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Şimdi Çalıştır')!.disabled).toBe(true)
  })

  it('continues a paused run only after Devam Et shows what is left', async () => {
    state.run = {
      id: 'r1',
      connectionId: 'c1',
      status: 'PAUSED',
      trigger: 'MANUAL',
      planned: 3140,
      zero: 1949,
      neverSent: 3060,
      units: 3140,
      processed: 1000,
      sent: 1000,
      applied: 990,
      rejected: 4,
      unknown: 6,
      skipped: 0,
      remainingMinutes: 75,
      pauseReason: 'Otomatik fiyat-stok yazması kapalı.',
      createdAt: '2026-11-30T12:00:00Z',
      completedAt: null,
      priceMode: 'STOCK_PRICE',
      priceHeld: 0,
      priceHeldReason: null,
      paceHalved: false,
      missing: 0,
      recoveryRunId: null
    }
    // The summary answer is held until the test lets it go, so "cannot be pressed yet" is checked, not hoped for.
    let release = () => {}
    state.holdResumePreview = new Promise<void>(resolve => { release = resolve })
    await render()
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Devam Et')!.click() })
    await dialogLoaded()
    expect(state.calls.some(call => call.path.endsWith('/resume'))).toBe(false)
    expect(document.body.textContent).toContain('Kalan 2.140 teklifin panel stoğu ve geçerli fiyatı gönderilecek')
    // Until the server's summary is in, the window's Devam Et cannot be pressed.
    expect([...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent === 'Devam Et')!.disabled).toBe(true)
    release()
    await settleWhileBusy(busyClient, 1, 20)
    // Devam Et shows the server's summary of what is left, prices included.
    expect(document.body.textContent).toContain('Gönder: 2.140 teklif, 900 tanesi 0 stok, 40 fiyat değişiyor')
    expect(state.calls.some(call => call.path === '/connections/full-stock-reconcile/runs/r1/resume-preview')).toBe(true)
    const confirm = [...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent === 'Devam Et')!
    await act(async () => { confirm.click() })
    await settleWhileBusy(busyClient, 1, 20)
    expect(state.calls.filter(call => call.path.endsWith('/resume'))).toHaveLength(1)
  })

  // Scan of 1 Dec 2026 (O-6): a paused run has no Durdur; Çalışmayı Bitir ends it after saying what stays unsent.
  it('keeps Devam Et shut while the summary of what is left fails', async () => {
    state.failResumePreview = true
    state.run = {
      id: 'r1',
      connectionId: 'c1',
      status: 'PAUSED',
      trigger: 'MANUAL',
      planned: 3140,
      zero: 1949,
      neverSent: 3060,
      units: 3140,
      processed: 1000,
      sent: 1000,
      applied: 990,
      rejected: 4,
      unknown: 6,
      skipped: 0,
      remainingMinutes: 75,
      pauseReason: null,
      createdAt: '2026-11-30T12:00:00Z',
      completedAt: null,
      priceMode: 'STOCK_PRICE',
      priceHeld: 0,
      priceHeldReason: null,
      paceHalved: false,
      missing: 0,
      recoveryRunId: null
    }
    await render()
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Devam Et')!.click() })
    await dialogLoaded()
    await settleWhileBusy(busyClient, 1, 20)
    expect(state.calls.some(call => call.path.endsWith('/resume-preview'))).toBe(true)
    const confirm = [...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent === 'Devam Et')!
    expect(confirm.disabled).toBe(true)
    await act(async () => { confirm.click() })
    expect(state.calls.some(call => call.path.endsWith('/resume'))).toBe(false)
  })

  it('ends a paused run only after Çalışmayı Bitir says what stays unsent, and offers no Durdur', async () => {
    state.run = {
      id: 'r1',
      connectionId: 'c1',
      status: 'PAUSED',
      trigger: 'MANUAL',
      planned: 3140,
      zero: 1949,
      neverSent: 3060,
      units: 3140,
      processed: 1000,
      sent: 1000,
      applied: 990,
      rejected: 4,
      unknown: 6,
      skipped: 0,
      remainingMinutes: 75,
      pauseReason: 'Sizin tarafınızdan durduruldu.',
      createdAt: '2026-11-30T12:00:00Z',
      completedAt: null,
      priceMode: 'STOCK_PRICE',
      priceHeld: 0,
      priceHeldReason: null,
      paceHalved: false,
      missing: 0,
      recoveryRunId: null
    }
    await render()
    expect([...document.querySelectorAll<HTMLButtonElement>('button')].some(button => button.textContent === 'Durdur')).toBe(false)
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Çalışmayı Bitir')!.click() })
    expect(state.calls.some(call => call.path.endsWith('/end'))).toBe(false)
    expect(document.body.textContent).toContain('1.000 teklif gönderildi; 2.140 teklif gönderilmeden kalır')
    const confirm = [...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent === 'Çalışmayı Bitir')!
    await act(async () => { confirm.click() })
    await settleWhileBusy(busyClient, 1, 20)
    expect(state.calls.filter(call => call.path === '/connections/full-stock-reconcile/runs/r1/end')).toHaveLength(1)
  })
})

// Nightly "read, compare, send the differences, prove" (plan of 2 Dec 2026, §6.1, A3): Yöntem, the run's phase and summary,
// and the gate's warning before DIFF. Made-up numbers.
describe('full stock nightly way', () => {
  const nightly = { phase: 'DONE', phaseChangedAt: null, verifyDueAt: null, verifyAttempts: 1, fallbackReason: null, listingsRead: 3012, same: 2940, diff: 41, diffStock: 30, diffPrice: 14, unreadableSent: 25, unreadableNotSendable: 6, missingConfirmed: null,
    wouldSend: 66,
    closed: 39,
    openDiff: 2,
    heldPriceDiff: 1,
    notProven: 0,
    missedByDiff: 0,
    outsideDiff: 4,
    outcomes: [{ code: 'NOT_REFLECTED', label: 'Kapanmadı: pazaryeri gönderileni göstermiyor', kind: 'OPEN', count: 2 }],
    readPages: null,
    readListings: null,
    line: '3.012 okundu, 2 kapanmadı',
    problemCount: 2,
    proven: true,
    cycle: null,
    breaker: null,
    breakerLabel: null,
    awaitingApproval: false,
    waitingConfirmation: null,
    inFlight: null,
    damped: null,
    unreadableHeld: null,
    notListed: null
    }
  const run = {
    id: 'r1',
    connectionId: 'c1',
    status: 'COMPLETED',
    trigger: 'SCHEDULED',
    planned: 3012,
    zero: 0,
    neverSent: 0,
    units: 3012,
    processed: 3012,
    sent: 3012,
    applied: 3012,
    rejected: 0,
    unknown: 0,
    skipped: 0,
    remainingMinutes: 0,
    pauseReason: null,
    createdAt: '2030-01-02T01:10:00Z',
    completedAt: '2030-01-02T02:00:00Z',
    priceMode: 'STOCK_PRICE',
    priceHeld: 0,
    priceHeldReason: null,
    paceHalved: false,
    missing: 0,
    recoveryRunId: null,
    mode: 'SHADOW',
    nightly
  }
  const gate = { nights: 1, missedByDiff: 0, unreadableShare: 0.0103, fallbacks: 0, ready: false, reasons: ['En az 3 gölge gecesi gerekir; 1 gece var.'] }
  let container: HTMLDivElement
  let root: Root | undefined
  beforeEach(() => { state.calls.length = 0; state.run = null; state.gate = null; container = document.createElement('div'); document.body.appendChild(container) })
  afterEach(() => { const current = root; root = undefined; if (current) act(() => current.unmount()); container.remove(); document.body.innerHTML = '' })

  async function render() {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    busyClient = client
    client.setQueryData(queryKeys.me(), { role: 'OWNER' })
    const created = createRoot(container)
    root = created
    await act(async () => { created.render(<QueryClientProvider client={client}><FullStockReconcilePanel connectionId="c1" onClose={() => undefined} /></QueryClientProvider>) })
    await settleWhileBusy(busyClient, 1, 20)
  }

  async function pick(label: string, option: string) {
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button[aria-haspopup=listbox]')].filter(button => button.getAttribute('aria-label')?.startsWith(`${label}:`)).at(-1)!.click() })
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('[role=option]')].find(button => button.textContent === option)!.click() })
  }

  it('says the phase, the figures and the gate in words', () => {
    expect(phaseText({ status: 'RUNNING', processed: 0, planned: 0, nightly: { ...nightly, phase: 'READ', readPages: 12 } })).toBe('Okunuyor: 12 sayfa')
    expect(phaseText({ status: 'RUNNING', processed: 2, planned: 3, nightly: { ...nightly, phase: 'SEND' } })).toBe('Gönderiliyor 2/3')
    expect(phaseText({ status: 'COMPLETED', processed: 3, planned: 3, nightly })).toBe('')
    expect(nightlyFigures(run, nightly).map(figure => figure.value)).toEqual(['3.012', '2.940', '41 (30 / 14)', '3.012', '66', '39', '2', '25 / 6', '1', '0', '4 / 0'])
    // Withheld variants are their own figure, not among the unread ones.
    expect(nightlyFigures(run, { ...nightly, unreadableNotSendable: 33, missingConfirmed: 27, outcomes: [{ code: 'NOT_SENT_NOT_LISTED', label: '', kind: 'NOT_LISTED', count: 27 }] }).slice(7, 9)).toEqual([
      { label: 'Okunamadı (Giden / Gidemeyen)', value: '25 / 6' }, { label: 'Pazaryerinde Bulunamayan', value: '27', tone: 'warn' }])
    // PTT AVM: they went with their product, so they leave the "giden" side.
    expect(nightlyFigures(run, { ...nightly, unreadableSent: 52, missingConfirmed: 27 })[7].value).toBe('25 / 6')
    expect(gateText(gate)).toBe('Gölge geceleri: 1, yalnız farkta gitmeyip tam gönderimin değiştirdiği: 0, okunamayan: %1, tam gönderime dönen: 0')
    expect(gateStatus(gate, 'TRENDYOL')).toMatchObject({ text: 'Fark Moduna Geçiş: 1 / 3 Gece', warn: false })
    expect(gateStatus({ ...gate, nights: 4, ready: true, reasons: [] }, 'TRENDYOL').text).toBe('Fark Moduna Geçiş: Hazır (3 / 3 Gece)')
    expect(gateStatus(gate, 'PTTAVM').text).toBe('Fark Moduna Geçiş: PttAVM’de Yok')
    expect(gateStatus(gate, 'TRENDYOL').title).toContain('En az 3 gölge gecesi gerekir')
    expect(modeLabel('DIFF')).toBe('Yalnız Farkı Gönder')
    const flowBase = { connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağazam', automaticWritesOpen: true, schedule: schedule('DAILY'), lastCompletedAt: null, lastNightly: null, gate: null, openDiffProblem: 0 }
    expect(fullStockFlow({ ...flowBase, run: { ...run, status: 'RUNNING', nightly: { ...nightly, phase: 'VERIFY_WAIT' } } }).label).toBe('Kanıt Bekleniyor')
    // The morning summary on the flow row (phase A4): open lines need a look, a clean night says its line.
    // The record's own count, not the night's lines: one night's lines open no record (phase A4).
    expect(fullStockFlow({ ...flowBase, lastCompletedAt: '2030-01-02T02:00:00Z', run }, Date.parse('2030-01-02T08:00:00Z'))).toMatchObject({ label: 'Güncel', detail: 'Son gece: 3.012 okundu, 2 kapanmadı' })
    expect(fullStockFlow({ ...flowBase, openDiffProblem: 2, lastCompletedAt: '2030-01-02T02:00:00Z', run }, Date.parse('2030-01-02T08:00:00Z'))).toMatchObject({ label: '2 Kapanmadı', issue: true, detail: 'Son gece: 3.012 okundu, 2 kapanmadı' })
    // A late run still says so with an open record.
    expect(fullStockFlow({ ...flowBase, openDiffProblem: 2, lastCompletedAt: '2029-12-30T02:00:00Z', run }, Date.parse('2030-01-02T08:00:00Z'))).toMatchObject({ label: 'Gecikiyor', issue: true })
    expect(fullStockFlow(
      { ...flowBase, lastCompletedAt: '2030-01-02T02:00:00Z', run: { ...run, nightly: { ...nightly, openDiff: 0, notProven: 0, line: '3.012 okundu, 0 kapanmadı' } } },
      Date.parse('2030-01-02T08:00:00Z')
    )).toMatchObject({
      label: 'Güncel',
      detail: 'Son gece: 3.012 okundu, 0 kapanmadı'
    })
  })

  it('shows the last nightly run, saves Yöntem, and warns before DIFF while the gate is not met', async () => {
    state.run = run
    state.gate = gate
    await render()
    const text = document.body.textContent ?? ''
    expect(text).toContain('Gölge (Yalnız Ölç)')
    // Figures, not sentences (owner, 5 Dec 2026): the gate figure and the held prices by their labels.
    expect(text).toContain('Fark Dışı / Kaçak4 / 0')
    expect(text).toContain('Fiyatı Farklı Olup Tutulan1')
    expect(text).not.toContain('Önce pazaryeri okunur')
    expect(text).toContain('Kapanmadı: pazaryeri gönderileni göstermiyor')
    // The offers the night left open, listed for the problem record (phase A4).
    await until(() => document.body.textContent?.includes('KZK-01-M'), 'the expected content')
    expect(document.body.textContent).toContain('Kapanmayan Teklifler (1)')
    // The lines the proof could not judge are apart, closed by default.
    expect(document.querySelector('details.fsr-excluded summary')?.textContent).toBe('Kanıtlanamayan Teklifler (1)')
    expect(document.querySelector('details.fsr-excluded')?.hasAttribute('open')).toBe(false)
    // Those the marketplace's list did not hold (owner, 25 Dec 2026): sent nothing, listed by name.
    expect(document.querySelectorAll('details.fsr-excluded')[1]?.textContent).toBe('Pazaryerinde Bulunamayan Seçenekler (1)KZK-01-XLGönderilmedi: pazaryerinde bulunamadı')
    // The window's hint tells what the chosen way sends.
    const hint = () => document.getElementById(document.querySelector('.fsr-window .title-hint')!.getAttribute('aria-describedby')!)!.textContent
    expect(hint()).toContain('bütün bağlı tekliflere yeniden yazar')
    await pick('Yöntem', 'Yalnız Farkı Gönder')
    expect(hint()).toContain('yalnız farklı ya da okunamayan tekliflere yazar')
    expect(hint()).not.toContain('kaldığı yere bakmadan')
    expect(document.body.textContent).toContain('Fark Moduna Geçiş: 1 / 3 Gece')
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Ayarı Kaydet')!.click() })
    // Not saved yet: the warning asks first; the owner may still go on.
    expect(state.calls.some(call => call.path.endsWith('/schedule'))).toBe(false)
    expect(document.body.textContent).toContain('Geçiş Ölçütü Karşılanmadı')
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Yine de Yalnız Farkı Gönder')!.click() })
    await settleWhileBusy(busyClient, 1, 20)
    expect(JSON.parse(state.calls.find(call => call.path.endsWith('/schedule'))!.body!)).toMatchObject({ mode: 'DIFF' })
  })

  it('says in the hint what the hourly cycles do too, and the PttAVM price rule', () => {
    expect(fullStockHint('TRENDYOL', 'DIFF', 'SHADOW')).toContain('Saatlik tur pazaryerini okur, karşılaştırır ve ne göndereceğini kaydeder; hiçbir şey göndermez.')
    expect(fullStockHint('TRENDYOL', 'SHADOW')).not.toContain('Saatlik tur')
    expect(fullStockHint('TRENDYOL', 'SHADOW')).not.toContain('Günlük tur')
    // An hourly schedule: each sentence names its run, and a failed read is said for each (the daily one sends everything, the hourly one stops).
    const hourly = fullStockHint('TRENDYOL', 'DIFF', 'DIFF')
    expect(hourly.startsWith('Günlük tur önce bu mağazadaki bağlı teklifleri okur;')).toBe(true)
    expect(hourly.endsWith('Saatlik tur pazaryerini okur ve yalnız güvenle gönderebileceği farkları gönderir; ayrı kanıt okuması yapmaz. Okuma başarısız olursa hiçbir şey göndermeden durur.')).toBe(true)
    expect(fullStockHint('TRENDYOL', 'SHADOW', 'SHADOW').startsWith('Günlük tur paneldeki stoğu ve geçerli fiyatı, kaldığı yere bakmadan bu mağazadaki bütün bağlı tekliflere yeniden yazar.')).toBe(true)
    expect(fullStockHint('PTTAVM', 'SHADOW')).toContain('PttAVM’ye fiyat stokla birlikte')
    // A store whose check sends a product whole (PTT AVM) keeps sending a size its list lacks; every other one leaves it out.
    const leavesOut = (code: string) => fullStockHint(code, 'SHADOW').includes('iki gece üst üste bulunamayan seçeneğe göndermez')
    expect(['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'SHOPIFY', 'PTTAVM'].filter(leavesOut)).toEqual(['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'SHOPIFY'])
  })

  it('resumes a run paused while reading without a summary of 0 offers', async () => {
    state.run = { ...run, status: 'PAUSED', mode: 'DIFF', planned: 0, processed: 0, sent: 0, nightly: { ...nightly, phase: 'READ' } }
    await render()
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Devam Et')!.click() })
    await dialogLoaded()
    expect(document.body.textContent).toContain('Devam Et pazaryerini yeniden okur; ne gönderileceği okumadan sonra belirlenir (Yalnız Farkı Gönder).')
    expect(document.body.textContent).not.toContain('Kalan 0 teklif')
    expect(state.calls.some(call => call.path.endsWith('/resume-preview'))).toBe(false)
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent === 'Devam Et')!.click() })
    await settleWhileBusy(busyClient, 1, 20)
    expect(state.calls.filter(call => call.path === '/connections/full-stock-reconcile/runs/r1/resume')).toHaveLength(1)
  })

  it('starts by hand in the chosen way (Tam Gönderim is always offered)', async () => {
    await render()
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Şimdi Çalıştır')!.click() })
    await dialogLoaded()
    await settleWhileBusy(busyClient, 1, 20)
    await pick('Yöntem', 'Gölge (Yalnız Ölç)')
    const confirm = [...document.querySelectorAll<HTMLButtonElement>('.rr-m-foot button')].find(button => button.textContent?.startsWith('Gölge Çalıştır'))!
    await act(async () => { confirm.click() })
    await settleWhileBusy(busyClient, 1, 20)
    expect(JSON.parse(state.calls.find(call => call.path === '/connections/full-stock-reconcile/runs')!.body!)).toEqual({ connectionIds: ['c1'], mode: 'SHADOW' })
  })
})

describe('full stock way on PttAVM', () => {
  it('offers Yalnız Farkı Gönder nowhere on PttAVM and reads a stored DIFF as Gölge', () => {
    expect(modeOptionsFor('PTTAVM').find(option => option.value === 'DIFF')).toMatchObject({ disabled: true })
    expect(modeOptionsFor('TRENDYOL').find(option => option.value === 'DIFF')?.disabled).toBeUndefined()
    expect(allowedMode('PTTAVM', 'DIFF')).toBe('SHADOW')
    expect(allowedMode('TRENDYOL', 'DIFF')).toBe('DIFF')
  })
})
