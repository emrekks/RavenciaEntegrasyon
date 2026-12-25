import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// Made-up store with an hourly control; nothing reaches a marketplace. The hourly run last finished at `lastCompletedAt`.
const apiState = vi.hoisted(() => ({ lastCompletedAt: '2030-01-02T15:02:00Z', reads: 0, frequency: 'HOURLY', cycleMode: 'DIFF' as string | null, closedFrequency: null as string | null, closedCycleMode: null as string | null, version: 1, puts: [] as Array<Record<string, unknown>> }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const schedule = () => ({ frequency: apiState.frequency, hour: 0, minute: 0, dayOfWeek: 1, lastStartedAt: apiState.lastCompletedAt, version: apiState.version, lastSkippedAt: null, lastSkipReason: null, mode: 'DIFF', cycleMode: apiState.cycleMode, closedFrequency: apiState.closedFrequency, closedCycleMode: apiState.closedCycleMode })
  // As the server saves it: a closed schedule holds no hourly method but what it was closed with, an hourly one without a method sent gets Gölge.
  const save = (init?: RequestInit) => {
    const body = JSON.parse(String(init?.body)) as { frequency: string; cycleMode?: string }
    apiState.puts.push(body)
    if (body.frequency !== 'OFF') Object.assign(apiState, { closedFrequency: null, closedCycleMode: null })
    else if (apiState.frequency !== 'OFF') Object.assign(apiState, { closedFrequency: apiState.frequency, closedCycleMode: apiState.cycleMode })
    apiState.frequency = body.frequency
    apiState.cycleMode = body.frequency === 'HOURLY' ? body.cycleMode ?? 'SHADOW' : null
    apiState.version += 1
    return schedule()
  }
  const overview = () => {
    apiState.reads += 1
    return [{
      connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağazam', automaticWritesOpen: true, run: null, lastCompletedAt: apiState.lastCompletedAt, lastNightly: null, gate: null, openDiffProblem: 0,
      schedule: schedule()
    }]
  }
  return { ...original, hubPoll: vi.fn(async () => overview()), hubApi: vi.fn(async (_path: string, init?: RequestInit) => save(init)) }
})

import { useFullStockFlow, type FullStockFlowState } from './full-stock-flow'

describe('useFullStockFlow', () => {
  let container: HTMLDivElement
  let root: Root
  let client: QueryClient
  let latest: FullStockFlowState | null = null
  function Probe({ tick }: { tick: number }) {
    latest = useFullStockFlow('c1', true)
    return <i data-tick={tick} />
  }
  const render = (tick: number) => root.render(<QueryClientProvider client={client}><Probe tick={tick} /></QueryClientProvider>)

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date', 'setTimeout', 'clearTimeout', 'setInterval', 'clearInterval'] })
    vi.setSystemTime(new Date('2030-01-02T15:30:00Z'))
    apiState.lastCompletedAt = '2030-01-02T15:02:00Z'
    apiState.reads = 0
    Object.assign(apiState, { frequency: 'HOURLY', cycleMode: 'DIFF', closedFrequency: null, closedCycleMode: null, version: 1, puts: [] })
    localStorage.clear()
    client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 60_000, refetchOnWindowFocus: false } } })
    container = document.createElement('div'); document.body.appendChild(container); root = createRoot(container)
  })
  afterEach(() => { act(() => root.unmount()); container.remove(); client.clear(); vi.useRealTimers(); latest = null })

  // Live 7 Dec 2026: the Entegrasyonlar card read the control once at 15:30 and never again; from 19:02 its last hourly
  // run (15:02) looked four hours old, so the card said "Uyarı · 1 akış gecikti" although every hour had run.
  it('does not call a kept snapshot late by the clock alone, and reads the control again every five minutes', async () => {
    await act(async () => { render(0) }); await act(async () => { await vi.advanceTimersByTimeAsync(10) })
    expect(apiState.reads).toBe(1)
    expect(latest?.flow.label).toBe('Güncel')

    // The tab polls nothing for hours (hidden), then the card renders again for another reason.
    const readsBefore = apiState.reads
    vi.setSystemTime(new Date('2030-01-02T19:15:00Z'))
    await act(async () => { render(1) })
    expect(apiState.reads).toBe(readsBefore)
    expect(latest?.flow.issue).toBe(false)
    expect(latest?.flow.label).toBe('Güncel')

    // The next poll reads the 19:02 run; nothing waits for Yönet.
    apiState.lastCompletedAt = '2030-01-02T19:02:00Z'
    await act(async () => { await vi.advanceTimersByTimeAsync(300_000) })
    expect(apiState.reads).toBeGreaterThan(readsBefore)
    expect(latest?.item.lastCompletedAt).toBe('2030-01-02T19:02:00Z')
    expect(latest?.flow.label).toBe('Güncel')
  })

  it('still says late when the read itself shows a late run', async () => {
    vi.setSystemTime(new Date('2030-01-02T19:15:00Z'))
    await act(async () => { render(0) }); await act(async () => { await vi.advanceTimersByTimeAsync(10) })
    expect(latest?.flow.issue).toBe(true)
    expect(latest?.flow.label).toBe('Gecikiyor')
  })

  // L48-01: switched on again, a closed schedule became Günde Bir; the server keeps what it was closed with, so any browser brings it back.
  const flip = async (enabled: boolean) => {
    await act(async () => { await latest!.setEnabled(enabled) })
    await act(async () => { await vi.advanceTimersByTimeAsync(10) })
  }

  it('gives the closed schedule its frequency and hourly method back when it is switched on again', async () => {
    await act(async () => { render(0) }); await act(async () => { await vi.advanceTimersByTimeAsync(10) })
    await flip(false)
    expect(latest?.item.schedule).toMatchObject({ frequency: 'OFF', cycleMode: null })
    expect(localStorage).toHaveLength(0)
    await flip(true)
    expect(apiState.puts[1]).toMatchObject({ frequency: 'HOURLY', cycleMode: 'DIFF' })
    expect(latest?.item.schedule).toMatchObject({ frequency: 'HOURLY', cycleMode: 'DIFF' })
  })

  it('opens a closed schedule that says nothing of its older choice as Günde Bir', async () => {
    await act(async () => { render(0) }); await act(async () => { await vi.advanceTimersByTimeAsync(10) })
    await flip(false)
    Object.assign(apiState, { closedFrequency: null, closedCycleMode: null })
    await act(async () => { await vi.advanceTimersByTimeAsync(300_000) })
    await flip(true)
    expect(apiState.puts[1].frequency).toBe('DAILY')
    expect(apiState.puts[1]).not.toHaveProperty('cycleMode')
  })
})
