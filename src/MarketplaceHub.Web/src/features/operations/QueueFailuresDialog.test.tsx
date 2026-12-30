// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { QueueQuotaView } from './QueueQuotaView'
import { failureOutcome, failureReason, failuresPath, type JobTypeFailures, type JobTypeMetric, type LaneMetric, type QuotaUsage } from './queue-quota'
import { until } from '../../test/render'

const hubPoll = vi.fn()
vi.mock('../../shared/api', () => ({ hubPoll: (...args: unknown[]) => hubPoll(...args), hubApi: vi.fn() }))

;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
let container: HTMLDivElement
let root: Root
// The Hata window is a chunk of its own: in before the first test, so no test waits for its download.
beforeAll(async () => { await import('./QueueFailuresDialog') })
beforeEach(() => { hubPoll.mockReset(); container = document.createElement('div'); document.body.appendChild(container) })
afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = '' })

const metric = (jobType: string, failed: number): JobTypeMetric =>
  ({ jobType, queued: 0, running: 0, attempts: failed + 4, failed, averageWaitSeconds: null, p95WaitSeconds: null, averageDurationSeconds: null, p95DurationSeconds: null, lanes: null })
const failures: JobTypeFailures = {
  jobType: 'PTTAVM_ORDER_SYNC', totalCount: 3, groupCount: 2, page: 1, pageSize: 20,
  groups: [
    { errorCode: 'PTTAVM_NETWORK_ERROR', reason: 'PttAVM bağlantısı geçici olarak kurulamadı.', count: 2, firstSeen: '2026-11-27T08:24:00Z', lastSeen: '2026-11-27T10:50:00Z', transient: true },
    { errorCode: 'PTTAVM_REQUEST_REJECTED', reason: null, count: 1, firstSeen: '2026-11-27T09:00:00Z', lastSeen: '2026-11-27T09:00:00Z', transient: false }
  ],
  items: [
    {
      jobId: 'j1',
      attemptId: 'a1',
      attemptedAt: '2026-11-27T10:50:00Z',
      attemptNumber: 2,
      storeName: 'Deneme Mağazası',
      firmName: 'Deneme Moda',
      platformCode: 'PTTAVM',
      errorCode: 'PTTAVM_NETWORK_ERROR',
      reason: 'PttAVM bağlantısı geçici olarak kurulamadı.',
      jobStatus: 'SUCCEEDED',
      transient: true
    },
    {
      // Another firm's: named, without its job and without the words stored with it.
      jobId: null,
      attemptId: 'a2',
      attemptedAt: '2026-11-27T09:00:00Z',
      attemptNumber: 6,
      storeName: 'Öteki Mağaza',
      firmName: 'Öteki Moda',
      platformCode: 'PTTAVM',
      errorCode: 'PTTAVM_REQUEST_REJECTED',
      reason: null,
      jobStatus: 'DEAD',
      transient: false
    },
    {
      jobId: 'j3',
      attemptId: 'a3',
      attemptedAt: '2026-11-27T08:24:00Z',
      attemptNumber: 1,
      storeName: null,
      firmName: 'Deneme Moda',
      platformCode: null,
      errorCode: 'PTTAVM_NETWORK_ERROR',
      reason: 'PttAVM bağlantısı geçici olarak kurulamadı.',
      jobStatus: 'RETRY_SCHEDULED',
      transient: true
    }
  ]
}

const lane = (code: string, waitStatus: string, waitFirmName: string | null): LaneMetric => ({
  lane: code, attempts: 4, averageWaitSeconds: 1, p95WaitSeconds: 2, queued: 1, running: 1, slots: 2, targetSeconds: 5, recentP95WaitSeconds: 9, oldestWaitSeconds: 12, waitStatus,
  alertSince: null, borrowed: 0, waitCauses: null, reserved: 1, share: 1, platforms: [], model: 'dispatcher', waitFirmName
})
const lanes = [lane('KULLANICI', 'OK', null), lane('YAZMA', 'OVER_TARGET', 'Öteki Moda'), lane('KATALOG', 'ALERT', 'Deneme Moda')]
const bucket = (storeName: string, firmName: string | null, shared = false): QuotaUsage => ({
  platformCode: 'HEPSIBURADA', storeName, firmName, bucket: shared ? 'HEPSIBURADA:CATALOG' : 'HEPSIBURADA:OMS', label: shared ? 'Katalog' : 'Sipariş', limitPerMinute: 600, lastHourRequests: 10,
  peakMinuteRequests: 3, averagePerMinute: 0.2, shared, baseLimit: false
})
// Two firms may name their stores alike.
const quota = [bucket('Hepsiburada', 'Deneme Moda'), bucket('Hepsiburada', 'Öteki Moda'), bucket('Hepsiburada', null, true)]

function answer(path: string) {
  if (path.startsWith('/platform/queue/types/failures')) return Promise.resolve(failures)
  if (path.startsWith('/platform/queue/lanes')) return Promise.resolve(lanes)
  if (path === '/platform/queue/quota') return Promise.resolve(quota)
  if (path === '/platform/queue/order-latency' || path.startsWith('/platform/queue/states')) return Promise.resolve([])
  if (path.startsWith('/platform/queue/types')) return Promise.resolve([metric('PTTAVM_ORDER_SYNC', 3), metric('TRENDYOL_ORDER_SYNC', 0)])
  return Promise.reject(new Error(`unexpected ${path}`))
}

const dialogText = () => document.body.querySelector('[role="dialog"]')?.textContent ?? ''
async function mount() {
  root = createRoot(container)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><QueueQuotaView /></MemoryRouter></QueryClientProvider>) })
  await until(() => container.querySelector('td[data-label="Hata"] button'), 'the quota table')
}

describe('Kuyruk ve Kota, every firm', () => {
  it('says that the figures count every firm and reads them from the installation\'s own addresses', async () => {
    hubPoll.mockImplementation(answer)
    await mount()
    expect(container.querySelector('.qq')!.firstElementChild!.textContent).toBe('Sayılar bütün firmaların işlerini kapsar.')
    expect(hubPoll.mock.calls.map(call => String(call[0])).filter(path => !path.startsWith('/platform/queue/'))).toEqual([])
  })

  it('names the firm of a quota row, and none on a counter every firm shares', async () => {
    const complaints = vi.spyOn(console, 'error')
    hubPoll.mockImplementation(answer)
    await mount()
    await until(() => container.querySelector('[aria-labelledby="qq-quota"] tbody tr'), 'the quota rows')
    const rows = Array.from(container.querySelectorAll('[aria-labelledby="qq-quota"] tbody tr'))
    expect(rows.map(row => Array.from(row.querySelectorAll('.qq-first small')).map(line => line.textContent))).toEqual([['Hepsiburada', 'Deneme Moda'], ['Hepsiburada', 'Öteki Moda'], ['Bütün firmalar ortak kullanır']])
    // Rows of the same store name keep keys of their own.
    expect(complaints.mock.calls.filter(call => String(call[0]).includes('same key'))).toEqual([])
    complaints.mockRestore()
  })

  it('names the firm a lane past its wait target is judged by', async () => {
    hubPoll.mockImplementation(answer)
    await mount()
    await until(() => container.querySelector('[aria-labelledby="qq-lanes"] tbody tr'), 'the lanes')
    const states = Array.from(container.querySelectorAll('[aria-labelledby="qq-lanes"] td[data-label="Durum"]'))
    expect(states.map(cell => [cell.querySelector('.qq-wait')?.textContent, cell.querySelector('small')?.textContent])).toEqual([['Hedefte', undefined], ['Hedef Aşıldı', 'Öteki Moda'], ['Uyarı', 'Deneme Moda']])
    expect(states[1].querySelector('.qq-wait')?.getAttribute('title')).toContain('En uzun bekleyen firma: Öteki Moda')
  })
})

describe('Kuyruk ve Kota › Duruma Göre İşler', () => {
  it('moves its window with the clock and says that the counts could not be read, never "İş Yok"', async () => {
    let failing = true
    hubPoll.mockImplementation((path: string) => path.startsWith('/platform/queue/states') ? failing ? Promise.reject(new Error('offline')) : Promise.resolve([{ status: 'SUCCEEDED', jobType: 'X', count: 7 }]) : answer(path))
    vi.useFakeTimers({ shouldAdvanceTime: true, now: Date.parse('2026-12-20T10:00:00Z') })
    try {
      await mount()
      const states = () => container.querySelector('[aria-labelledby="qq-states"]')!.textContent
      expect(states()).toContain('Duruma göre iş sayıları alınamadı.')
      failing = false
      await act(async () => { await vi.advanceTimersByTimeAsync(120_000) })
      expect(states()).toContain('7')
      const asked = hubPoll.mock.calls.map(call => String(call[0])).filter(path => path.startsWith('/platform/queue/states')).map(path => decodeURIComponent(path.split('dateFrom=')[1]))
      expect(asked[0]).toBe('2026-12-19T10:00:00.000Z')
      expect(Date.parse(asked.at(-1)!)).toBeGreaterThanOrEqual(Date.parse('2026-12-19T10:01:00Z'))
    } finally { vi.useRealTimers() }
  })
})

describe('Kuyruk ve Kota › Hata window', () => {
  it('makes a non-zero Hata number a dialog button and keeps zero plain', async () => {
    hubPoll.mockImplementation(answer)
    await mount()
    const cells = Array.from(container.querySelectorAll<HTMLTableCellElement>('td[data-label="Hata"]'))
    expect(cells).toHaveLength(2)
    const button = cells[0].querySelector('button')!
    expect(button.textContent).toBe('3')
    expect(button.getAttribute('aria-haspopup')).toBe('dialog')
    expect(cells[1].querySelector('button')).toBeNull()
    expect(cells[1].textContent).toBe('0')
  })

  it('opens the job type\'s failures for the table\'s window: reasons by count, attempts with their firm and outcome', async () => {
    hubPoll.mockImplementation(answer)
    await mount()
    await act(async () => { container.querySelector<HTMLButtonElement>('td[data-label="Hata"] button')!.click() })
    await until(() => dialogText().includes('Son 24 Saat: 3 başarısız deneme') && document.body.querySelector('.qf-attempts tbody tr'), 'the failures dialog')
    expect(hubPoll.mock.calls.map(call => call[0])).toContain('/platform/queue/types/failures?jobType=PTTAVM_ORDER_SYNC&hours=24&page=1&pageSize=20')
    const dialog = document.body.querySelector('[role="dialog"]')!
    expect(dialog.querySelector('.rr-crumb')?.textContent).toBe('Sunucu')
    expect(dialog.querySelector('h2')?.textContent).toMatch(/Hataları$/)
    expect(dialog.textContent).toContain('Son 24 Saat: 3 başarısız deneme')
    const groups = Array.from(dialog.querySelectorAll('.qf-groups tbody tr'))
    expect(groups).toHaveLength(2)
    expect(groups[0].textContent).toContain('PttAVM bağlantısı geçici olarak kurulamadı.')
    expect(groups[0].querySelector('.qf-num')?.textContent).toBe('2')
    expect(groups[0].textContent).toContain('Geçici hata; iş kendiliğinden yeniden denenir.')
    expect(groups[1].textContent).not.toContain('Geçici hata')
    const attempts = Array.from(dialog.querySelectorAll('.qf-attempts tbody tr'))
    expect(attempts.map(row => row.querySelector('.qf-badge')?.textContent)).toEqual(['Sonra Başarılı', 'Hâlâ Hatalı', 'Yeniden Denenecek'])
    expect(attempts.map(row => row.querySelector('.qf-store small')?.textContent)).toEqual(['Deneme Moda', 'Öteki Moda', 'Deneme Moda'])
    expect(attempts[2].querySelector('.qf-store')?.firstChild?.textContent).toBe('—')
    // The own firm's job opens in İşlem Takibi; another firm's has nothing to press, and says in words that it has no explanation.
    expect(attempts.map(row => row.querySelector('.md-act a')?.getAttribute('href'))).toEqual(['/jobs?ara=j1', undefined, '/jobs?ara=j3'])
    expect(attempts[1].querySelector('a, button, [tabindex]')).toBeNull()
    expect(attempts[1].querySelector('.qf-reason > span')?.textContent).toBe('Bu hatanın açıklaması yok.')
    expect(attempts[1].querySelector('.qf-code')?.textContent).toBe('PTTAVM_REQUEST_REJECTED')
    // One page: the summary only, no page buttons.
    expect(dialog.querySelector('.rr-pager .rr-pages')).toBeNull()
    expect(dialog.querySelector('.rr-pager-sum')?.textContent).toBe(`1–3 / 3 deneme`)
  })

  it('shows the empty and failed states', async () => {
    hubPoll.mockImplementation((path: string) => path.startsWith('/platform/queue/types/failures') ? Promise.resolve({ ...failures, totalCount: 0, groupCount: 0, groups: [], items: [] }) : answer(path))
    await mount()
    await act(async () => { container.querySelector<HTMLButtonElement>('td[data-label="Hata"] button')!.click() })
    await until(() => dialogText().includes('Bu aralıkta başarısız deneme yok.'), 'the empty state')
    expect(document.body.querySelector('[role="dialog"]')?.textContent).toContain('Bu aralıkta başarısız deneme yok.')
    act(() => root.unmount())
    hubPoll.mockImplementation((path: string) => path.startsWith('/platform/queue/types/failures') ? Promise.reject(new Error('Sunucuya ulaşılamadı.')) : answer(path))
    await mount()
    await act(async () => { container.querySelector<HTMLButtonElement>('td[data-label="Hata"] button')!.click() })
    await until(() => document.body.querySelector('[role="dialog"] [role="alert"]'), 'the failed state')
    expect(document.body.querySelector('[role="dialog"] [role="alert"]')).not.toBeNull()
  })
})

describe('failure words', () => {
  it('derives the outcome only from the stored job status', () => {
    expect(failureOutcome('SUCCEEDED').label).toBe('Sonra Başarılı')
    expect(failureOutcome('DEAD').label).toBe('Hâlâ Hatalı')
    expect(failureOutcome('MANUAL_REVIEW').label).toBe('Hâlâ Hatalı')
    expect(failureOutcome('RETRY_SCHEDULED').label).toBe('Yeniden Denenecek')
    expect(failureOutcome('PENDING').label).toBe('Yeniden Denenecek')
    expect(failureOutcome('LEASED').label).toBe('Yeniden Deneniyor')
    expect(failureOutcome('CANCELLED')).toEqual({ label: 'İptal Edildi', tone: 'muted' })
  })

  it('reads the reason, else says in words that there is none; builds the path of the window', () => {
    expect(failureReason('Bağlantı kurulamadı.')).toBe('Bağlantı kurulamadı.')
    expect([failureReason(null), failureReason(' ')]).toEqual(['Bu hatanın açıklaması yok.', 'Bu hatanın açıklaması yok.'])
    expect(failuresPath('N11_ORDER_SYNC', '168', 2)).toBe('/platform/queue/types/failures?jobType=N11_ORDER_SYNC&hours=168&page=2&pageSize=20')
  })
})
