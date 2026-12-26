import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'

// Hakediş, Stok and the sales tabs while another list is read. The
// answers are the preview's own (tests/visual/fixtures). Requests starting with `gate.match` wait until released.
type Fixture = [string, unknown]
const fixtures = vi.hoisted(() => ({ list: [] as Fixture[], change: {} as Record<string, (answer: never) => void> }))
const gate = vi.hoisted(() => ({ match: '', held: [] as Array<() => void> }))

vi.mock('../../shared/api', () => ({
  loadAllPages: vi.fn(async () => { throw new Error('connections not read') }),
  hubApi: vi.fn(async (path: string) => {
    if (gate.match && path.startsWith(gate.match)) await new Promise<void>(resolve => gate.held.push(resolve))
    const [pathname] = path.split('?')
    const found = fixtures.list.find(([matcher]) => matcher.replace(/^GET /, '') === pathname)
    if (!found) throw new Error(`No fixture for ${path}`)
    const answer = structuredClone(found[1])
    fixtures.change[pathname]?.(answer as never)
    return answer
  })
}))

import { ReportsPage } from './ReportsPage'
import { settleWhileBusy } from '../../test/render'

const fixturePath = '../../../tests/visual/fixtures/reports.mjs'

let container: HTMLDivElement | null = null
let root: Root | null = null
let client: QueryClient | null = null

beforeAll(async () => {
  vi.useFakeTimers({ toFake: ['Date'] })
  vi.setSystemTime(new Date('2026-10-20T09:30:00+03:00'))
  fixtures.list = ((await import(/* @vite-ignore */ fixturePath)) as { reports: Fixture[] }).reports
})
afterAll(() => { vi.useRealTimers() })
afterEach(() => { act(() => root?.unmount()); client?.clear(); container?.remove(); fixtures.change = {}; gate.match = ''; gate.held.splice(0).forEach(release => release()) })

async function open(search: string) {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  container = document.createElement('div')
  document.body.append(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  root = createRoot(container)
  await act(async () => { root!.render(<QueryClientProvider client={client!}><MemoryRouter initialEntries={[`/reports${search}`]}><ReportsPage /></MemoryRouter></QueryClientProvider>) })
  await settleWhileBusy(client, 4, 15)
  return container
}

const all = (page: HTMLElement, selector: string) => [...page.querySelectorAll<HTMLButtonElement>(selector)]
const click = async (element: HTMLButtonElement) => { await act(async () => { element.click() }) }
const release = async () => { await act(async () => { gate.match = ''; gate.held.splice(0).forEach(resolve => resolve()) }); await settleWhileBusy(client, 2, 15) }
const dimmed = (element: Element | null) => element !== null && element.classList.contains('is-stale-data') && element.getAttribute('aria-busy') === 'true'

describe('Raporlar while another list is read', () => {
  it('dims the previous payouts and switches their rows and record pages off while the new ones are read', async () => {
    fixtures.change['/reports/payouts/lines'] = (answer: { totalCount: number }) => { answer.totalCount = 250 }
    const page = await open('?view=payouts')
    const rows = () => all(page, '.reports-payout-row')
    const pages = () => all(page, '.reports-payout-detail .reports-order-pager button')
    await click(rows()[0])
    await settleWhileBusy(client, 2, 15)
    gate.match = '/reports/payouts/lines?'
    await click(pages().find(item => item.textContent === '2')!)
    await settleWhileBusy(null, 2, 15)
    expect(dimmed(page.querySelector('.reports-payout-lines-wrap'))).toBe(true)
    expect(pages().every(item => item.getAttribute('aria-disabled') === 'true')).toBe(true)
    await release()
    expect(dimmed(page.querySelector('.reports-payout-lines-wrap'))).toBe(false)

    gate.match = '/reports/payouts?platforms='
    await click(all(page, '.is-platforms .reports-payout-region')[1])
    await settleWhileBusy(null, 2, 15)
    expect(dimmed(page.querySelector('.reports-payouts .reports-kpis-wrap'))).toBe(true)
    expect(dimmed(page.querySelector('.reports-payout-days'))).toBe(true)
    expect(rows().length).toBeGreaterThan(0)
    expect(rows().every(item => item.disabled)).toBe(true)
    await release()
    expect(page.querySelector('.reports-payouts .is-stale-data')).toBeNull()
    expect(rows().every(item => !item.disabled)).toBe(true)
  })

  // Nothing is asked with Hiçbiri, so no older answer is on its way: the screen must not stay dimmed.
  it('does not dim the payouts when no marketplace is chosen', async () => {
    const page = await open('?view=payouts')
    await click(all(page, '.reports-payout-filterbar .rr-trigger')[0])
    await click([...document.querySelectorAll<HTMLButtonElement>('.pf-pop .rr-link')][0])
    await click(page.querySelector<HTMLButtonElement>('.reports-payout-filterbar .rr-primary')!)
    await settleWhileBusy(client, 2, 15)
    expect(page.querySelector('.reports-payouts .rv-empty-state')).not.toBeNull()
    expect(page.querySelector('.reports-payouts .is-stale-data')).toBeNull()
    expect(page.querySelector('.reports-payouts [aria-busy="true"]')).toBeNull()
  })

  // Nothing is asked with no marketplace chosen: not one figure of the previous answer stays on screen.
  it('shows none of the previous answer\'s figures when no marketplace is chosen', async () => {
    const page = await open('?view=payouts')
    const card = (label: string) => [...page.querySelectorAll('.reports-payouts .reports-kpis > div')].find(item => item.textContent?.includes(label))!.textContent
    expect(card('Son Ödeme')).toContain('₺')
    await click(all(page, '.reports-payout-filterbar .rr-trigger')[0])
    await click([...document.querySelectorAll<HTMLButtonElement>('.pf-pop .rr-link')][0])
    await click(page.querySelector<HTMLButtonElement>('.reports-payout-filterbar .rr-primary')!)
    await settleWhileBusy(client, 2, 15)
    expect(card('Son Ödeme')).toContain('—')
    expect(card('Son Ödeme')).toContain('Okunmuş ödeme yok')
    expect(card('Toplam Güncel Bakiye')).toContain('0 kayıt')
    expect(card('Erken Ödeme')).toContain('90 günde alınmadı')
  })

  it('still says which stores are read when the page opens with no marketplace chosen', async () => {
    const page = await open('?view=payouts&hp=__NONE__')
    const note = page.querySelector('.reports-payout-coverage')!.textContent
    expect(note).toContain('Okunan mağazalar:')
    expect(note).not.toContain('Henüz hiçbir mağazanın')
  })

  // The cards come from the unfiltered answer while a marketplace is picked: current figures, not dimmed.
  it('does not dim the marketplace cards while the picked marketplace is read', async () => {
    const page = await open('?view=payouts')
    gate.match = '/reports/payouts?platforms='
    await click(all(page, '.is-platforms .reports-payout-region')[1])
    await settleWhileBusy(null, 2, 15)
    expect(dimmed(page.querySelector('.reports-payout-days'))).toBe(true)
    expect(dimmed(page.querySelector('.reports-payout-regions.is-platforms'))).toBe(false)
  })

  it('dims the previous stock figures, out of reach, while another choice is read', async () => {
    const page = await open('?view=stock')
    const stock = () => page.querySelector('.reports-body .reports-summary')!
    expect(dimmed(stock())).toBe(false)
    gate.match = '/reports/stock?'
    await click(all(page, '.reports-segmented button').find(button => button.textContent === 'Bu Ay')!)
    await settleWhileBusy(null, 3, 15)
    expect(dimmed(stock())).toBe(true)
    expect(stock().hasAttribute('inert')).toBe(true)
    await release()
    expect(dimmed(stock())).toBe(false)
    expect(stock().hasAttribute('inert')).toBe(false)
  })

  // The tabs of the sales report keep the previous period's figures until the new one is here: dimmed and out of reach.
  it('dims the previous sales figures, out of reach, while another period is read', async () => {
    const page = await open('?view=products')
    const body = () => page.querySelector('.reports-body')!
    gate.match = '/reports/sales?'
    await click(all(page, '.reports-segmented button').find(button => button.textContent === 'Bu Ay')!)
    await settleWhileBusy(null, 3, 15)
    expect(dimmed(body())).toBe(true)
    expect(body().hasAttribute('inert')).toBe(true)
    await release()
    expect(dimmed(body())).toBe(false)
    expect(body().hasAttribute('inert')).toBe(false)
  })

  it('does not dim while the same period is read again in the background', async () => {
    const page = await open('?view=products')
    gate.match = '/reports/sales?'
    await act(async () => { void client!.refetchQueries() })
    await settleWhileBusy(null, 3, 15)
    expect(client!.isFetching()).toBeGreaterThan(0)
    expect(page.querySelector('.is-stale-data')).toBeNull()
    expect(page.querySelector('[inert]')).toBeNull()
    await release()
  })
})
