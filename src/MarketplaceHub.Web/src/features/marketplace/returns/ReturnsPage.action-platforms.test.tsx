import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, waitFor } from '../../../test/render'
import { closeTouchTip, installTouchTips, OPEN_ATTR } from '../../../shared/touch-tips'

// The "Aksiyon Bekleyen" card lists the platforms behind its number, as the Siparişler cards list their stores: on hover
// or focus on a computer (drawn by order-metrics.css), on a tap on a touch screen, where the card also shows a small "i".
const state = vi.hoisted(() => ({ actionRequired: 7, split: undefined as Record<string, number> | undefined }))

vi.mock('../../../shared/api', async importOriginal => ({
  ...(await importOriginal<typeof import('../../../shared/api')>()),
  get hubPoll() { return (this as unknown as { hubApi: unknown }).hubApi },
  hubApi: vi.fn(async (path: string) => {
    if (path.startsWith('/returns/summary')) return {
      tabCounts: { ALL: 41, REQUESTED: 3, SHIPPING: 5, ACTION_REQUIRED: state.actionRequired, APPROVED: 22, REJECTED: 4, REVIEW: 0, DISPUTED: 0, SUSPENDED: 0 },
      platforms: [], cargoProviders: [], reasons: [], invoiceStatuses: [], unfilteredCount: 41,
      actionRequiredPlatforms: state.split, metrics: { rejectedAwaitingCargo: 3, rejectedCargoUnknown: 1, todayApproved: 6, todayRejected: 2 }
    }
    if (path.startsWith('/returns?')) return { items: [], nextCursor: null, hasMore: false, totalCount: 0 }
    return []
  }),
  loadAllPages: vi.fn(async (path: string) => ({ items: path.startsWith('/connections') ? [{ id: 'c', platformCode: 'TRENDYOL', status: 'ACTIVE' }] : [], nextCursor: null, hasMore: false }))
}))

import { ReturnsPage } from './ReturnPages'

const originalMatchMedia = window.matchMedia
let uninstall = () => {}
beforeEach(() => { state.actionRequired = 7; state.split = { N11: 3, TRENDYOL: 4, PAZARAMA: 0 } })
afterEach(() => {
  uninstall()
  closeTouchTip()
  window.matchMedia = originalMatchMedia
  cleanup()
})

async function renderPage() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 60_000 } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/returns']}><ReturnsPage /></MemoryRouter></QueryClientProvider>)
  await waitFor(() => host.querySelector('.rr-metrics strong')?.textContent !== '…')
  await waitFor(() => host.querySelector('.rr-metrics')?.textContent?.includes('Red3'))
  return { host, card: host.querySelector<HTMLElement>('.rr-metrics article')! }
}

function tap(target: Element) {
  for (const type of ['pointerdown', 'pointerup']) {
    const event = new MouseEvent(type, { bubbles: true, cancelable: true, clientX: 50, clientY: 50 })
    Object.defineProperty(event, 'pointerType', { value: 'touch' })
    Object.defineProperty(event, 'pointerId', { value: 1 })
    act(() => { target.dispatchEvent(event) })
  }
}

describe('Aksiyon Bekleyen card platforms', () => {
  it('lists the platforms with their counts, the biggest first and none with zero, and opens on focus', async () => {
    const { card } = await renderPage()
    expect(card.querySelector('strong')!.textContent).toBe('7')
    expect(card.classList.contains('rr-metric-tipped')).toBe(true)
    expect(card.querySelector('button.rr-tip-mark')?.getAttribute('aria-label')).toBe('Aksiyon Bekleyen hakkında'); expect(card.hasAttribute('tabindex')).toBe(false)
    const rows = Array.from(card.querySelectorAll('.rr-metric-tip[role="tooltip"] .rr-metric-tip-r')).map(row => [row.querySelector('span')!.textContent, row.querySelector('b')!.textContent])
    expect(rows).toEqual([['Trendyol', '4 iade'], ['N11', '3 iade']])
    expect(rows.reduce((sum, [, count]) => sum + Number.parseInt(count!, 10), 0)).toBe(7)
  })

  it('leaves the other three cards without a panel', async () => {
    const { host } = await renderPage()
    const others = Array.from(host.querySelectorAll<HTMLElement>('.rr-metrics article')).slice(1)
    expect(others).toHaveLength(3)
    for (const card of others) {
      expect(card.querySelector('.rr-metric-tip')).toBeNull()
      expect(card.querySelector('.rr-tip-mark')).toBeNull()
    }
  })

  it('opens nothing and shows no "i" when no return waits for an action', async () => {
    state.actionRequired = 0
    state.split = {}
    const { card } = await renderPage()
    expect(card.querySelector('strong')!.textContent).toBe('0')
    expect(card.querySelector('.rr-metric-tip')).toBeNull()
    expect(card.querySelector('.rr-tip-mark')).toBeNull()
    expect(card.classList.contains('rr-metric-tipped')).toBe(false)
    expect(card.hasAttribute('tabindex')).toBe(false)
  })

  it('opens nothing while the server gives no split (an older API)', async () => {
    state.split = undefined
    const { card } = await renderPage()
    expect(card.querySelector('.rr-metric-tip')).toBeNull()
    expect(card.querySelector('.rr-tip-mark')).toBeNull()
  })

  it('opens on a tap of the "i" on a touch screen, closes on a tap elsewhere and on Esc', async () => {
    window.matchMedia = (query: string) => (
      { matches: query === '(hover: none)', media: query, onchange: null, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined, dispatchEvent: () => false }
    ) as MediaQueryList
    uninstall = installTouchTips()
    const { host, card } = await renderPage()
    const mark = card.querySelector('.rr-tip-mark')!
    tap(mark)
    expect(card.hasAttribute(OPEN_ATTR)).toBe(true)
    tap(host.querySelector('.rr-ph h1')!)
    expect(card.hasAttribute(OPEN_ATTR)).toBe(false)
    tap(mark)
    expect(card.hasAttribute(OPEN_ATTR)).toBe(true)
    act(() => { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) })
    expect(card.hasAttribute(OPEN_ATTR)).toBe(false)
  })
})
