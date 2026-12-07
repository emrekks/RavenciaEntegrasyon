import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// Made-up store with an hourly control; nothing reaches a marketplace. The hourly run last finished at `lastCompletedAt`.
const apiState = vi.hoisted(() => ({ lastCompletedAt: '2030-01-02T15:02:00Z', reads: 0 }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const overview = () => {
    apiState.reads += 1
    return [{
      connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağazam', automaticWritesOpen: true, run: null, lastCompletedAt: apiState.lastCompletedAt, lastNightly: null, gate: null, openDiffProblem: 0,
      schedule: { frequency: 'HOURLY', hour: 0, minute: 0, dayOfWeek: 1, lastStartedAt: apiState.lastCompletedAt, version: 1, lastSkippedAt: null, lastSkipReason: null, mode: 'DIFF', cycleMode: 'DIFF' }
    }]
  }
  return { ...original, hubPoll: vi.fn(async () => overview()), hubApi: vi.fn(async () => overview()) }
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
})
