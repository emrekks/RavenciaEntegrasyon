import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render } from '../../test/render'

const hub = vi.hoisted(() => ({ calls: [] as Array<{ path: string; init?: { notForNextLoad?: boolean } }> }))
vi.mock('../../shared/api', async importOriginal => {
  const respond = async (path: string, init?: { notForNextLoad?: boolean }) => {
    hub.calls.push({ path, init })
    if (path.startsWith('/dashboard/performance')) return { from: '2026-12-22', to: '2026-12-22', previousFrom: '2026-12-21', previousTo: '2026-12-21', current: [], previous: [], channels: [], partialDay: false, currentEnd: '2026-12-22T09:00:00Z' }
    if (path.startsWith('/dashboard/integration-matrix') || path.includes('/nightly')) return []
    if (path.startsWith('/operational-issues/counts')) return { open: 0, seen: 0, connections: [] }
    throw new Error('not part of this test')
  }
  return { ...await importOriginal<typeof import('../../shared/api')>(), hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(async () => ({ items: [], totalCount: 0 })) }
})

import { DashboardPage } from './DashboardPage'
import { quietBeforePrefetchMs } from './dashboard-performance'

const reads = () => hub.calls.filter(call => call.path.startsWith('/dashboard/performance'))
const pass = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms) })
const open = async (client = new QueryClient({ defaultOptions: { queries: { retry: false } } })) => {
  const view = render(<QueryClientProvider client={client}><MemoryRouter><DashboardPage /></MemoryRouter></QueryClientProvider>)
  await pass(100)
  return { ...view, client, period: (name: string) => byText<HTMLButtonElement>(view.host, '.rr-seg button', name) }
}
const press = (button: HTMLElement) => act(() => { button.dispatchEvent(new Event('pointerdown', { bubbles: true })) })

beforeEach(() => { hub.calls = []; vi.useFakeTimers({ now: new Date('2026-12-22T09:00:00Z') }) })
afterEach(() => { cleanup(); vi.useRealTimers() })

describe('the performance periods of the overview', () => {
  it('are not read at the start: only the open one, once', async () => {
    await open()
    await pass(quietBeforePrefetchMs - 500)
    expect(reads().map(call => call.path)).toEqual(['/dashboard/performance?dateFrom=2026-12-22&dateTo=2026-12-22'])
  })

  it('reads the open one once as well when a reload put its last answer back, marked old', async () => {
    const first = await open()
    void first.client.invalidateQueries({ refetchType: 'none' })
    first.unmount()
    hub.calls = []
    await open(first.client)
    await pass(quietBeforePrefetchMs - 500)
    expect(reads()).toHaveLength(1)
  })

  it('reads a period as its button is pressed, and the tap itself reads nothing more', async () => {
    const { period } = await open()
    press(period('Dün'))
    act(() => period('Dün').focus())
    await pass(50)
    expect(reads().map(call => call.path).slice(1)).toEqual(['/dashboard/performance?dateFrom=2026-12-21&dateTo=2026-12-21'])
    click(period('Dün'))
    await pass(50)
    expect(period('Dün').getAttribute('aria-checked')).toBe('true')
    expect(reads()).toHaveLength(2)
  })

  it('reads the others once the page was left alone for 5 s, a touch starting the wait again', async () => {
    const { host } = await open()
    await pass(3000)
    press(host)
    await pass(quietBeforePrefetchMs - 500)
    expect(reads()).toHaveLength(1)
    await pass(8000)
    expect(reads()).toHaveLength(7)
    expect(new Set(reads().map(call => call.path)).size).toBe(7)
  })

  it('stops the wait when the page is left', async () => {
    const { unmount } = await open()
    unmount()
    await pass(20_000)
    expect(reads()).toHaveLength(1)
  })

  it('keeps every period but the opening one out of the next load’s early reads', async () => {
    const { period } = await open()
    press(period('Dün'))
    click(period('Dün'))
    await pass(50)
    expect(reads().map(call => Boolean(call.init?.notForNextLoad))).toEqual([false, true])
  })
})
