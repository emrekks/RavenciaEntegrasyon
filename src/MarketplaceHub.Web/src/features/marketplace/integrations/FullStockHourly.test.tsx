import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'
import { cycleModeOptions, defaultCycleMode, frequencyOptionsFor, fullStockFlow, fullStockTitleFor, hourlyFigures, lastCycleLine, phaseText, runStatusText, scheduleText, subDaily } from './full-stock-reconcile'
import { setBrowserTimeZone } from '../../../test/browser-time-zone'

// Hourly checking (plan of 5 Dec 2026, S1): the Zamanlama choices and an hourly cycle's summary. Made-up store and numbers.
const schedule = (frequency: string, hour = 0, minute = 5, mode = 'DIFF', cycleMode: string | null = 'SHADOW') => ({ frequency, hour, minute, dayOfWeek: 1, lastStartedAt: null, version: 1, lastSkippedAt: null, lastSkipReason: null, mode, cycleMode })
const nightly = (extra: Record<string, unknown> = {}) => ({
  phase: 'DONE', phaseChangedAt: null, verifyDueAt: null, verifyAttempts: 0, fallbackReason: null, listingsRead: 3930, same: 3900, diff: 4, diffStock: 3, diffPrice: 1,
  unreadableSent: null, unreadableNotSendable: 0, missingConfirmed: null, wouldSend: 2, closed: null, openDiff: null, heldPriceDiff: null, notProven: null, missedByDiff: null, outcomes: [], readPages: null, readListings: null, outsideDiff: null, problemCount: null,
  line: '3.930 okundu, 3.900 aynı, 4 fark (3 stok / 1 fiyat), gönderilirdi 2 (gölge, gönderilmedi), 1 doğrulama bekliyor', proven: true,
  cycle: 'HOURLY', breaker: null, breakerLabel: null, awaitingApproval: false, waitingConfirmation: 1, inFlight: 1, damped: 0, unreadableHeld: 2, notListed: 3, ...extra
})
const run = (mode = 'SHADOW', extra: Record<string, unknown> = {}) => ({
  id: 'r1', connectionId: 'c1', status: 'COMPLETED', trigger: 'SCHEDULED', planned: 0, zero: 0, neverSent: 0, units: 0, processed: 0, sent: 0, applied: 0, rejected: 0, unknown: 0, skipped: 0,
  remainingMinutes: 0, pauseReason: null, createdAt: '2030-01-02T11:05:00Z', completedAt: '2030-01-02T11:06:00Z', priceMode: 'STOCK_PRICE', priceHeld: 0, priceHeldReason: null, paceHalved: false,
  missing: 0, recoveryRunId: null, mode, nightly: nightly(), ...extra
})

const state = vi.hoisted(() => ({ run: null as unknown, platformCode: 'TRENDYOL', schedule: null as unknown, puts: [] as string[] }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string, init?: RequestInit) => {
    if (path.endsWith('/schedule')) { state.puts.push(String(init?.body)); return {} }
    if (path.startsWith('/connections/full-stock-reconcile?'))
      return [
        { connectionId: 'c1', platformCode: state.platformCode, displayName: 'Mağazam', automaticWritesOpen: true, schedule: state.schedule, run: state.run, lastCompletedAt: '2030-01-02T11:06:00Z', lastNightly: null, gate: null, openDiffProblem: 0 }
      ]
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer) }
})

import { FullStockReconcilePanel } from './FullStockReconcilePanel'
import { settleWhileBusy } from '../../../test/render'

describe('hourly schedule text', () => {
  it('offers Saatlik, 2 Saatte Bir and 4 Saatte Bir beside Günde Bir, never on PttAVM; the cycles Gölge or Yalnız Farkı Gönder', () => {
    expect(frequencyOptionsFor('TRENDYOL').map(option => option.label)).toEqual(['Kapalı', 'Saatlik', '2 Saatte Bir', '4 Saatte Bir', 'Günde Bir', 'Haftada Bir'])
    expect(frequencyOptionsFor('PTTAVM').map(option => option.value)).toEqual(['OFF', 'DAILY', 'WEEKLY'])
    expect(cycleModeOptions.map(option => option.label)).toEqual(['Gölge (Yalnız Ölç)', 'Yalnız Farkı Gönder'])
    expect(defaultCycleMode).toBe('SHADOW')
    expect(subDaily('EVERY_4_HOURS')).toBe(true)
    expect(subDaily('DAILY')).toBe(false)
  })

  it('says the turns and the deep run', () => {
    expect(scheduleText(schedule('HOURLY'))).toBe('Her saat :05, derin kontrol 00:05')
    expect(scheduleText(schedule('EVERY_4_HOURS', 1, 45))).toBe('4 saatte bir, derin kontrol 01:45')
    expect(scheduleText(schedule('EVERY_2_HOURS', 0, 15), false)).toBe('2 saatte bir, derin kontrol 00:15; otomatik fiyat-stok yazması açılınca çalışır.')
    expect(scheduleText(schedule('DAILY', 1, 10))).toBe('Her gün 01:10')
  })

  it('sums up an hourly cycle: sent or what the shadow would send, and what it held back', () => {
    expect(hourlyFigures(
      run(),
      nightly()
    ).map(figure => `${figure.label}=${figure.value}`)).toEqual([
      'Okunan=3.930',
      'Aynı=3.900',
      'Fark (Stok / Fiyat)=4 (3 / 1)',
      'Gönderilirdi (Gölge)=2',
      'Doğrulama Bekliyor=1',
      'Yolda=1',
      'Pazaryeri Farklı Gösteriyor=0',
      'İlanı Yok=3',
      'Okunamadı=2'
    ])
    expect(hourlyFigures({ ...run('DIFF'), sent: 2 }, nightly())[3]).toEqual({ label: 'Gönderilen', value: '2' })
    expect(runStatusText(run('DIFF', { nightly: nightly({ breaker: 'DIFF_CAP', awaitingApproval: true }) }))).toBe('Tur Durduruldu')
    expect(runStatusText(run('DIFF', { nightly: nightly({ breaker: 'READ_FAILED' }) }))).toBe('Tur Durduruldu')
    expect(runStatusText(run('DIFF'))).toBe('Tamamlandı')
  })

  it('shows a stopped cycle on the flow row, and the last cycle in words', () => {
    const now = Date.parse('2030-01-02T11:30:00Z')
    const item = { connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Mağazam', automaticWritesOpen: true, schedule: schedule('HOURLY'), lastCompletedAt: '2030-01-02T11:06:00Z', lastNightly: null, gate: null, openDiffProblem: 0 }
    const capped = run('DIFF', { pauseReason: '150 teklifte fark bulundu; tavan 60. Sonraki tur yeniden ölçer.', nightly: nightly({ breaker: 'DIFF_CAP', breakerLabel: 'Fark sayısı tavanın üstünde; tur hiçbir şey göndermedi', awaitingApproval: true }) })
    expect(fullStockFlow({ ...item, run: capped } as never, now)).toMatchObject({ label: 'Tur Durduruldu', issue: true, detail: 'Fark sayısı tavanın üstünde; tur hiçbir şey göndermedi: 150 teklifte fark bulundu; tavan 60. Sonraki tur yeniden ölçer.' })
    expect(fullStockFlow({ ...item, run: run() } as never, now)).toMatchObject({ label: 'Güncel', detail: `Son tur: ${nightly().line}` })
    // Hourly: four hours without a successful cycle is late.
    expect(fullStockFlow({ ...item, run: run(), lastCompletedAt: '2030-01-02T07:00:00Z' } as never, now)).toMatchObject({ label: 'Gecikiyor' })
  })
})

describe('FullStockReconcilePanel hourly cycle', () => {
  let container: HTMLDivElement
  let root: Root
  beforeEach(() => { state.run = run(); state.platformCode = 'TRENDYOL'; state.schedule = schedule('HOURLY'); container = document.createElement('div'); document.body.appendChild(container) })
  afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = '' })

  async function render() {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(queryKeys.me(), { role: 'OWNER' })
    root = createRoot(container)
    await act(async () => { root.render(<QueryClientProvider client={client}><FullStockReconcilePanel connectionId="c1" onClose={() => undefined} /></QueryClientProvider>) })
    await settleWhileBusy(client, 1, 20)
  }

  it('shows the stored Saatlik choice and the cycle summary of a Saatlik Gölge', async () => {
    await render()
    const text = document.body.textContent ?? ''
    expect(text).toContain('Saatlik')
    expect(text).toContain('Her saat :05, derin kontrol 00:05')
    expect(text).toContain('Tamamlandı, Saatlik Tur, Gölge (Yalnız Ölç)')
    expect(text).toContain('Gönderilirdi (Gölge)')
    expect(text).toContain('Doğrulama Bekliyor')
    expect(text).not.toContain('Kanıt Sonuçları')
  })

  it('says why a stopped cycle sent nothing', async () => {
    state.run = run('DIFF', { pauseReason: 'Okuma 10 dakikada bitmedi.', nightly: nightly({ breaker: 'READ_DEADLINE', breakerLabel: 'Okuma süresinde bitmedi; tur hiçbir şey göndermedi' }) })
    await render()
    const text = document.body.textContent ?? ''
    expect(text).toContain('Tur Durduruldu, Saatlik Tur')
    expect(text).toContain('Okuma süresinde bitmedi; tur hiçbir şey göndermedi')
    expect(text).toContain('Okuma 10 dakikada bitmedi.')
  })

  // Trendyol's S2 shape: the night stays DIFF (Günlük Tur Yöntemi), the hourly cycles have their own method beside it.
  it('shows the deep run method and the hourly cycle method side by side and saves the cycle method', async () => {
    await render()
    const selects = [...document.querySelectorAll<HTMLButtonElement>('button[aria-haspopup=listbox]')].map(button => button.getAttribute('aria-label') ?? '')
    expect(selects.some(label => label.startsWith('Günlük Tur Yöntemi:'))).toBe(true)
    expect(selects.some(label => label.startsWith('Saatlik Tur Yöntemi:'))).toBe(true)
    expect(selects.some(label => label.startsWith('Yöntem:'))).toBe(false)
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button[aria-haspopup=listbox]')].find(button => button.getAttribute('aria-label')?.startsWith('Saatlik Tur Yöntemi:'))!.click() })
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('[role=option]')].find(option => option.textContent === 'Yalnız Farkı Gönder')!.click() })
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Ayarı Kaydet')!.click() })
    await settleWhileBusy(null, 1, 20)
    expect(JSON.parse(state.puts.at(-1)!)).toMatchObject({ frequency: 'HOURLY', mode: 'DIFF', cycleMode: 'DIFF' })
  })

  // Owner, 6 Dec 2026: one flow; one Yöntem sets both methods while they are alike, two selects only while they differ.
  it('shows one Yöntem that sets both methods while they are alike, and the 00:00 note', async () => {
    state.schedule = schedule('HOURLY', 0, 0, 'DIFF', 'DIFF')
    await render()
    const labels = () => [...document.querySelectorAll<HTMLButtonElement>('button[aria-haspopup=listbox]')].map(button => button.getAttribute('aria-label') ?? '')
    expect(labels().filter(label => label.startsWith('Yöntem:'))).toHaveLength(1)
    expect(labels().some(label => label.startsWith('Günlük Tur Yöntemi:') || label.startsWith('Saatlik Tur Yöntemi:'))).toBe(false)
    expect(document.body.textContent).toContain('00:00 turu ayrıca okunamayan teklifleri gönderir ve günlük özeti çıkarır.')
    expect(document.body.textContent).not.toContain('Fark Moduna Geçiş')
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button[aria-haspopup=listbox]')].find(button => button.getAttribute('aria-label')?.startsWith('Yöntem:'))!.click() })
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('[role=option]')].find(option => option.textContent === 'Gölge (Yalnız Ölç)')!.click() })
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Ayarı Kaydet')!.click() })
    await settleWhileBusy(null, 1, 20)
    expect(JSON.parse(state.puts.at(-1)!)).toMatchObject({ frequency: 'HOURLY', mode: 'SHADOW', cycleMode: 'SHADOW' })
  })

  it('keeps the schedule out of the flow name and words the last turn', () => {
    expect(['HOURLY', 'EVERY_2_HOURS', 'EVERY_4_HOURS', 'DAILY', 'OFF'].map(fullStockTitleFor)).toEqual(['Stok ve Fiyat Kontrolü', 'Stok ve Fiyat Kontrolü', 'Stok ve Fiyat Kontrolü', 'Stok ve Fiyat Kontrolü', 'Stok ve Fiyat Kontrolü'])
    const done = { ...run('DIFF', { sent: 3 }), createdAt: '2030-01-02T11:05:00Z' }
    expect(lastCycleLine({ schedule: schedule('HOURLY'), run: done, lastNightly: null } as never)).toMatch(/3\.930 okundu, 4 fark, 3 gönderildi$/)
    const ptt = run('SHADOW', { sent: 4800, applied: 4788, nightly: nightly({ cycle: null, listingsRead: null, notProven: 12 }) })
    expect(lastCycleLine({ schedule: schedule('DAILY'), run: ptt, lastNightly: null } as never)).toMatch(/4\.800 gönderildi, 4\.788 uygulandı, 12 kanıtlanamadı$/)
    const stopped = run('DIFF', { nightly: nightly({ breaker: 'READ_FAILED', breakerLabel: 'Okuma başarısız' }) })
    expect(lastCycleLine({ schedule: schedule('HOURLY'), run: stopped, lastNightly: null } as never)).toMatch(/Tur Durduruldu: Okuma başarısız$/)
  })

  // UX-011: every time here is Istanbul's, whatever the browser's zone (a laptop in Los Angeles reads 8 hours earlier).
  describe('under a browser clock outside Istanbul', () => {
    let restoreClock = () => undefined as void
    beforeEach(() => { restoreClock = setBrowserTimeZone('America/Los_Angeles') })
    afterEach(() => restoreClock())

    it('really moves the browser clock (the guard of this block)', () => {
      expect(new Date('2030-01-02T11:06:00Z').toLocaleString('tr-TR', { hour: '2-digit', minute: '2-digit' })).toBe('03:06')
    })

    it('words the proof wait and the last turn in Istanbul time', () => {
      const waiting = run('DIFF', { status: 'RUNNING', completedAt: null, nightly: nightly({ phase: 'VERIFY_WAIT', verifyDueAt: '2030-01-02T22:10:00Z' }) })
      expect(phaseText(waiting as never)).toBe('Kanıt Bekleniyor 01:10')
      const skipped = { schedule: { ...schedule('HOURLY'), lastSkippedAt: '2030-01-02T22:10:00Z', lastSkipReason: 'Kota dolu' }, run: null, lastNightly: null }
      expect(lastCycleLine(skipped as never)).toBe('03/01 01:10, Atlandı: Kota dolu')
      expect(lastCycleLine({ schedule: schedule('HOURLY'), run: run('DIFF', { sent: 3 }), lastNightly: null } as never)).toMatch(/^02\/01 14:06, /)
    })

    it('shows the finished run block and the schedule line of the window in Istanbul time', async () => {
      const { NightlyBlock } = await import('./FullStockNightly')
      const finished = run('DIFF')
      await act(async () => { root = createRoot(container); root.render(<NightlyBlock run={finished as never} nightly={finished.nightly as never} title="Saatlik Tur" />) })
      expect(document.body.textContent).toContain('Saatlik Tur 2.01.2030 14:06')
      act(() => root.unmount())
      await render()
      expect(document.body.textContent).toContain('son çalışma 2.01.2030 14:06')
    })
  })

  it('has no hourly cycle method for a daily schedule', async () => {
    state.schedule = schedule('DAILY', 1, 10, 'DIFF', null)
    await render()
    const selects = [...document.querySelectorAll<HTMLButtonElement>('button[aria-haspopup=listbox]')].map(button => button.getAttribute('aria-label') ?? '')
    expect(selects.some(label => label.startsWith('Yöntem:'))).toBe(true)
    expect(selects.some(label => label.startsWith('Saatlik Tur Yöntemi:'))).toBe(false)
  })

  // L48-01: Otomatik Çalışma switched on again brings back what this browser closed, the hourly method too.
  it('opens a closed schedule with the frequency and hourly method it was closed with', async () => {
    state.schedule = schedule('OFF', 1, 10, 'DIFF', null)
    localStorage.setItem('rv-full-stock:c1', JSON.stringify({ frequency: 'EVERY_2_HOURS', cycleMode: 'DIFF', version: 1 }))
    await render()
    await act(async () => { document.querySelector<HTMLInputElement>('.fsr-window input[role=switch]')!.click() })
    const labels = [...document.querySelectorAll<HTMLButtonElement>('button[aria-haspopup=listbox]')].map(button => button.getAttribute('aria-label') ?? '')
    expect(labels.some(label => label.includes('2 Saatte Bir'))).toBe(true)
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Ayarı Kaydet')!.click() })
    await settleWhileBusy(null, 1, 20)
    expect(JSON.parse(state.puts.at(-1)!)).toMatchObject({ frequency: 'EVERY_2_HOURS', mode: 'DIFF', cycleMode: 'DIFF' })
    localStorage.clear()
  })
})
