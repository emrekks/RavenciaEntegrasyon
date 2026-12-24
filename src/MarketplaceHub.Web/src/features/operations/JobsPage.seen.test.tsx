import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { Me } from '../../shared/api'

// Owner, 21 Dec 2026 (from live): "Görüldü işaretliyorum işaretli feedbacki yok ve toplu görüldü işaretlenmiyor.
// Görüldüleri gösterme vs gibi şeylerde yok filtreleme yapılmıyor." A mark shows at once (row, Hata count, a toast with
// Geri Al), "Tümü Görüldü" marks the filtered unseen failures on the server, and "Görülenleri Gizle" leaves the seen ones out.
const server = vi.hoisted(() => ({
  calls: [] as string[],
  jobs: [] as Array<Record<string, unknown>>,
  // A mark's answer waits for this, so the test sees the screen before the server answers.
  hold: null as Promise<void> | null,
  // The list's and the counts' answers wait for this.
  holdReads: null as Promise<void> | null,
  failLookup: false
}))

function job(id: string, status: string, minutes: number, acknowledgedAt: string | null = null) {
  const createdAt = new Date(Date.now() - minutes * 60_000).toISOString()
  return {
    id, connectionId: 'ty', jobType: 'PRICE_INVENTORY_SYNC', status, attemptCount: 1, maxAttempts: 5, availableAt: createdAt, lastErrorCode: status === 'BLOCKED' ? 'WRITE_GATE_CLOSED' : null,
    lastErrorSummary: null, correlationId: `corr-${id}`, createdAt, startedAt: createdAt, completedAt: createdAt, marketplace: 'Trendyol', externalId: null, firstFailedAt: null,
    lastFailedAt: null, nextRetryAt: null, batchCount: 1, progressCurrent: 0, progressTotal: null, progressPercent: null, progressLabel: null, progressReceived: 0,
    progressProcessed: 0, progressSkipped: 0, progressFailed: 0, lastAttemptStartedAt: createdAt, heartbeatAt: null,
    acknowledgedAt, acknowledgedBy: acknowledgedAt ? 'Ravencia Admin' : null
  }
}

const failed = new Set(['BLOCKED', 'DEAD', 'MANUAL_REVIEW'])

vi.mock('../../shared/api', () => {
  const hubApi = vi.fn(async (path: string, init?: { body?: string; method?: string }) => {
    server.calls.push(init?.body ? `${path} ${init.body}` : path)
    const ids = (): string[] => JSON.parse(init!.body!).jobIds
    if (path === '/jobs/acknowledgements') {
      await server.hold
      let marked = 0
      for (const item of server.jobs) if (ids().includes(item.id as string) && !item.acknowledgedAt) { item.acknowledgedAt = '2026-12-21T00:59:00Z'; item.acknowledgedBy = 'Ravencia Admin'; marked++ }
      return { marked, unchanged: 0, skipped: 0 }
    }
    if (path === '/jobs/acknowledgements/clear') {
      let cleared = 0
      for (const item of server.jobs) if (ids().includes(item.id as string) && item.acknowledgedAt) { item.acknowledgedAt = null; item.acknowledgedBy = null; cleared++ }
      return { cleared }
    }
    if (path.startsWith('/jobs/acknowledgements/matching?')) {
      let marked = 0
      for (const item of server.jobs) if (failed.has(item.status as string) && !item.acknowledgedAt) { item.acknowledgedAt = '2026-12-21T01:00:00Z'; item.acknowledgedBy = 'Ravencia Admin'; marked++ }
      return { marked, more: false }
    }
    if (server.failLookup && path.includes('search=')) throw new Error('offline')
    if (path.startsWith('/jobs/counts') || path.startsWith('/jobs/page?')) await server.holdReads
    if (path.startsWith('/jobs/counts')) {
      const counts = new Map<string, { status: string; jobType: string; count: number; acknowledged: boolean }>()
      for (const item of server.jobs) {
        const key = `${item.status}|${Boolean(item.acknowledgedAt)}`
        const row = counts.get(key) ?? { status: item.status as string, jobType: 'PRICE_INVENTORY_SYNC', count: 0, acknowledged: Boolean(item.acknowledgedAt) }
        row.count++
        counts.set(key, row)
      }
      return [...counts.values()]
    }
    if (path.startsWith('/jobs/page?')) {
      const hideSeen = new URLSearchParams(path.slice(path.indexOf('?') + 1)).get('hideSeen') === 'true'
      return { items: server.jobs.filter(item => !(hideSeen && item.acknowledgedAt)).map(item => ({ ...item })), nextCursor: null, hasMore: false }
    }
    throw new Error(`Test API fixture does not handle ${path}`)
  })
  return {
    hubApi, hubPoll: hubApi, backgroundPollHeaders: {},
    loadAllPages: vi.fn(async () => ({ items: [{ id: 'ty', platformCode: 'TRENDYOL', status: 'ACTIVE' }], nextCursor: null, hasMore: false }))
  }
})

import { JobsPage } from './pages'
import { settleWhileBusy } from '../../test/render'

const me = { id: 'user-1', email: 'ops@example.test', displayName: 'Ravencia Admin', role: 'OWNER', state: 'ACTIVE', tenantId: 'tenant-1' } as unknown as Me
let container: HTMLDivElement
let root: Root
let client: QueryClient
const settle = async () => { await settleWhileBusy(client, 1, 15); await settleWhileBusy(client, 1, 15) }

const rows = () => [...container.querySelectorAll<HTMLTableRowElement>('.jobs-reference-row')]
const rowOf = (id: string) => rows().find(row => row.querySelector('.jobs-reference-correlation')?.textContent === `corr-${id}`)
const errorChip = () => container.querySelector('.jobs-reference-status-summary [aria-pressed]:nth-child(4)')!.textContent
const toast = () => document.querySelector('.app-toast')
const button = (scope: ParentNode, label: string) => [...scope.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.trim() === label)

async function open(entry = '/jobs') {
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[entry]}><JobsPage me={me} /></MemoryRouter></QueryClientProvider>) })
  await settle()
}

beforeEach(() => {
  server.calls.length = 0
  server.hold = null
  server.holdReads = null
  server.failLookup = false
  server.jobs = [job('blocked', 'BLOCKED', 5), job('seen', 'BLOCKED', 10, '2026-12-21T00:30:00Z'), job('ok', 'SUCCEEDED', 15)]
  container = document.createElement('div')
  document.body.append(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false, refetchInterval: false } } })
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

describe('İşlem Takibi › İşler, an empty list', () => {
  it('takes the status chip and Görülenleri Gizle off with the empty list\'s Temizle', async () => {
    server.jobs = [job('seen', 'BLOCKED', 10, '2026-12-21T00:30:00Z')]
    await open('/jobs?gorulen=gizle')
    expect(rows()).toHaveLength(0)
    expect(container.querySelector('.jobs-reference-empty')!.textContent).toContain('İşlem Bulunamadı')
    await act(async () => { container.querySelector<HTMLButtonElement>('.jobs-reference-empty .rv-empty-state-clear')!.click() })
    await settle()
    expect(rowOf('seen')).toBeDefined()

    server.jobs = [job('ok', 'SUCCEEDED', 15)]
    await act(async () => { container.querySelector<HTMLElement>('.jobs-reference-status-summary [aria-pressed]:nth-child(4)')!.click() })
    await settle()
    expect(rowOf('ok')).toBeUndefined()
    await act(async () => { container.querySelector<HTMLButtonElement>('.jobs-reference-empty .rv-empty-state-clear')!.click() })
    await settle()
    expect(rowOf('ok')).toBeDefined()
    expect(container.querySelector('.jobs-reference-status-summary [aria-pressed="true"]')).toBeNull()
  })
})

describe('İşlem Takibi › İşler, reads that wait or fail', () => {
  it('shows the last İptal count while the counts are read, like the other chips', async () => {
    server.jobs = [job('c1', 'CANCELLED', 10), job('c2', 'CANCELLED', 12)]
    const cancelled = () => container.querySelector('.jobs-reference-status-summary [aria-pressed]:nth-child(5) strong')!.textContent
    await open()
    expect(cancelled()).toBe('2')
    act(() => root.unmount())
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    root = createRoot(container)
    let answer = () => {}
    server.holdReads = new Promise<void>(resolve => { answer = resolve })
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/jobs']}><JobsPage me={me} /></MemoryRouter></QueryClientProvider>) })
    expect(cancelled()).toBe('2')
    await act(async () => { answer() })
    await settle()
  })

  it('says that the number could not be looked up instead of "no match"', async () => {
    server.failLookup = true
    await open('/jobs?ara=0f3c1f7e-5f0a-4a53-9d5e-6c4f0d2b7a11')
    expect(container.querySelector('.jobs-reference-empty')!.textContent).toContain('aranamadı')
  })
})

describe('İşlem Takibi › Görüldü', () => {
  it('shows a single mark at once: the seen row, the Hata count and a toast whose Geri Al takes it back', async () => {
    await open()
    expect(errorChip()).toContain('Hata 1')
    expect(errorChip()).toContain('(1 görüldü)')
    // The seen row reads as seen: the quiet tone, "Görüldü" with who and when, and Geri Al.
    expect(rowOf('seen')!.classList.contains('is-seen')).toBe(true)
    expect(rowOf('seen')!.querySelector('.jobs-ack-by')!.textContent).toBe('Görüldü, 21.12 03:30, Ravencia Admin')
    expect(rowOf('seen')!.querySelector('.jobs-ack-undo')!.getAttribute('aria-label')).toBe('Görüldü işaretini geri al')
    expect(rowOf('blocked')!.classList.contains('is-seen')).toBe(false)

    let answer = () => {}
    server.hold = new Promise<void>(resolve => { answer = resolve })
    await act(async () => { rowOf('blocked')!.querySelector<HTMLButtonElement>('.jobs-ack-mark')!.click() })
    // Before the server answers (it is held until answer()): the row and the count already changed. The page draws the mark on the
    // query client's next timer tick, which may come after the click's own turn.
    await vi.waitFor(async () => {
      await act(async () => { await new Promise(resolve => setTimeout(resolve, 0)) })
      expect(rowOf('blocked')!.classList.contains('is-seen')).toBe(true)
    })
    expect(server.jobs.find(item => item.id === 'blocked')!.acknowledgedAt).toBeNull()
    expect(rowOf('blocked')!.querySelector('.jobs-ack-by')!.textContent).toContain('Görüldü, ')
    expect(errorChip()).toContain('Hata 0')
    expect(errorChip()).toContain('(2 görüldü)')
    await act(async () => { answer() })
    await settle()
    expect(server.calls).toContain('/jobs/acknowledgements {"jobIds":["blocked"]}')
    expect(toast()!.textContent).toContain('Görüldü Olarak İşaretlendi')
    expect(toast()!.textContent).toContain('Trendyol Fiyat ve Stok Gönderimi görüldü olarak işaretlendi.')
    expect(errorChip()).toContain('(2 görüldü)')

    // Geri Al in the toast: the mark goes, the row and the count come back.
    await act(async () => { button(toast()!, 'Geri Al')!.click() })
    await settle()
    expect(server.calls).toContain('/jobs/acknowledgements/clear {"jobIds":["blocked"]}')
    expect(rowOf('blocked')!.classList.contains('is-seen')).toBe(false)
    expect(rowOf('blocked')!.querySelector('.jobs-ack-mark')).not.toBeNull()
    expect(errorChip()).toContain('Hata 1')
    expect(toast()!.textContent).toContain('İşaret Kaldırıldı')
  })

  it('undoes from the row as well', async () => {
    await open()
    await act(async () => { rowOf('seen')!.querySelector<HTMLButtonElement>('.jobs-ack-undo')!.click() })
    expect(rowOf('seen')!.classList.contains('is-seen')).toBe(false)
    expect(errorChip()).toContain('Hata 2')
    await settle()
    expect(server.calls).toContain('/jobs/acknowledgements/clear {"jobIds":["seen"]}')
    expect(errorChip()).not.toContain('görüldü')
  })

  it('"Tümü Görüldü" asks first, marks the filtered unseen failures on the server and says how many', async () => {
    await open('/jobs?durum=hata')
    const bulk = container.querySelector<HTMLButtonElement>('.jobs-ack-bulk')!
    expect(bulk.textContent).toBe('Tümü Görüldü 1')
    await act(async () => { bulk.click() })
    expect(document.querySelector('.rv-confirm-dialog h2')!.textContent).toBe('Hatalar Görüldü Olarak İşaretlensin mi?')
    expect(document.querySelector('.rv-confirm-dialog')!.textContent).toContain('1 görülmemiş hata')
    await act(async () => { button(document.querySelector('.rv-confirm-dialog')!, 'Görüldü İşaretle')!.click() })
    await settle()
    const call = server.calls.find(path => path.startsWith('/jobs/acknowledgements/matching?'))!
    const query = new URLSearchParams(call.slice(call.indexOf('?') + 1))
    // The list's own filters: the error chip's statuses and the period.
    expect(query.get('status')).toBe('BLOCKED,MANUAL_REVIEW,DEAD')
    expect(query.has('dateFrom')).toBe(true)
    expect(toast()!.textContent).toContain('1 hata görüldü olarak işaretlendi.')
    expect(rowOf('blocked')!.classList.contains('is-seen')).toBe(true)
    expect(errorChip()).toContain('Hata 0')
    // Nothing unseen is left: the button goes.
    expect(container.querySelector('.jobs-ack-bulk')).toBeNull()
  })

  it('offers no bulk mark while a search narrows the list in the browser only', async () => {
    await open('/jobs?ara=corr-blocked')
    expect(container.querySelector('.jobs-ack-bulk')).toBeNull()
  })

  it('"Görülenleri Gizle" leaves the seen failures out on the server, keeps the count, and is remembered in the address', async () => {
    await open()
    expect(rows()).toHaveLength(3)
    const toggle = container.querySelector<HTMLInputElement>('.jobs-seen-toggle input')!
    expect(toggle.checked).toBe(false)
    await act(async () => { toggle.click() })
    await settle()
    expect(container.querySelector<HTMLInputElement>('.jobs-seen-toggle input')!.checked).toBe(true)
    expect(server.calls.some(path => path.startsWith('/jobs/page?') && path.includes('hideSeen=true'))).toBe(true)
    expect(rowOf('seen')).toBeUndefined()
    expect(rows()).toHaveLength(2)
    expect(errorChip()).toContain('Hata 1')
    expect(container.querySelector('.rr-pager-sum')!.textContent).toBe('1–2 / 2 kayıt')

    // A mark made while the switch is on takes its row away at once.
    await act(async () => { rowOf('blocked')!.querySelector<HTMLButtonElement>('.jobs-ack-mark')!.click() })
    expect(rowOf('blocked')).toBeUndefined()
    await settle()
  })

  it('opens with the switch on from the address', async () => {
    await open('/jobs?gorulen=gizle')
    expect(container.querySelector<HTMLInputElement>('.jobs-seen-toggle input')!.checked).toBe(true)
    expect(rowOf('seen')).toBeUndefined()
  })
})
