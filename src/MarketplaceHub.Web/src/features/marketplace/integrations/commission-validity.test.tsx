import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// One file of two periods (3 Gün and 4 Gün): the days it covers are 29 Ekim – 5 Kasım in Istanbul.
const apiState = vi.hoisted(() => ({ calls: [] as Array<{ path: string; method: string; body?: string }>, finishUpload: () => undefined as void }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const tariff = (id: string, start: string, end: string, label: string) => ({ id, platformCode: 'TRENDYOL', periodStart: start, periodEnd: end, periodText: label, fileName: 'f.xlsx', uploadedAt: '2026-10-31T00:00:00Z',
    rowCount: 1, matchedRowCount: 1, isCurrent: false, periodLabel: label, groupId: 't3' })
  const tariffs = [tariff('t3', '2026-10-29T05:00:00Z', '2026-11-01T05:00:00Z', '3 Gün'), tariff('t4', '2026-11-01T05:00:00Z', '2026-11-05T05:00:00Z', '4 Gün')]
  const respond = async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    apiState.calls.push({ path, method, body: typeof init?.body === 'string' ? init.body : undefined })
    if (path.endsWith('/commission-tariffs') && method === 'POST') { await new Promise<void>(resolve => { apiState.finishUpload = resolve }); return { tariffs, alreadyUploaded: false, importedRows: 1, skippedRows: 0, warnings: [] } }
    if (path.endsWith('/commission-tariffs')) return tariffs
    if (path.endsWith('/period') && method === 'PUT') return tariffs
    if (path.includes('/selection')) return { bulk: null, tier: null, minRate: null, minAmount: null, maxRate: null, maxAmount: null, choices: [] }
    if (path.includes('/facets')) return { categories: [], brands: [] }
    if (path.includes('/rows')) return (await import('./commission-tariff-rows.test-util')).compactRowPage({ items: [], totalCount: 0, page: 0, pageSize: 50 })
    throw new Error(`unexpected ${method} ${path}`)
  }
  return { ...original, hubApi: vi.fn(respond) }
})

import { CommissionTariffsPanel, validityDays, validityProblem, type CommissionTariff } from './CommissionTariffsPanel'
import { settleWhileBusy } from '../../../test/render'

let busyClient: QueryClient | null = null

let container: HTMLDivElement
let root: Root

async function settle(ms = 30) {
  await settleWhileBusy(busyClient, 1, ms)
}

// Days picked on the range calendar as a person would: open it from its field, then click each day.
function pick(field: HTMLElement, ...days: string[]) {
  // The calendar stays open after the first day of a range; it opens only when it is closed.
  if (!document.querySelector('.date-range-picker-popover')) act(() => field.querySelector<HTMLButtonElement>('.date-range-picker-trigger')!.click())
  for (const day of days) {
    const label = new Intl.DateTimeFormat('tr-TR', { dateStyle: 'long' }).format(new Date(`${day}T12:00:00`))
    act(() => document.querySelector<HTMLButtonElement>(`.date-range-picker-popover [aria-label="${label}"]`)!.click())
  }
}

describe('commission tariff validity days', () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-11-04T09:00:00Z'))
    apiState.calls = []
    container = document.createElement('div')
    document.body.append(container)
    root = createRoot(container)
  })
  afterEach(() => { act(() => root.unmount()); container.remove(); vi.useRealTimers() })

  it('reads a file\'s Istanbul days and tells what is missing', () => {
    const periods = [{ periodStart: '2026-10-29T05:00:00Z', periodEnd: '2026-11-01T05:00:00Z' }, { periodStart: '2026-11-01T05:00:00Z', periodEnd: '2026-11-05T05:00:00Z' }] as CommissionTariff[]
    expect(validityDays(periods)).toEqual({ from: '2026-10-29', to: '2026-11-05' })
    // A period ending at Istanbul midnight ends on the day before.
    expect(validityDays([{ periodStart: '2026-11-01T21:00:00Z', periodEnd: '2026-11-08T21:00:00Z' }] as CommissionTariff[])).toEqual({ from: '2026-11-02', to: '2026-11-08' })
    expect(validityProblem({ from: '', to: '2026-11-05' })).toBe('Önce geçerlilik başlangıcı ve bitişini seçin.')
    expect(validityProblem({ from: '2026-11-06', to: '2026-11-05' })).toBe('Geçerlilik başlangıcı, bitişten sonra olamaz.')
    expect(validityProblem({ from: '2026-11-05', to: '2026-11-05' })).toBeNull()
  })

  it('keeps the file button disabled until both validity days are picked', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    busyClient = client
    act(() => root.render(<QueryClientProvider client={client}><CommissionTariffsPanel connectionId="c1" platformName="Trendyol" /></QueryClientProvider>))
    await settle()
    const zone = container.querySelector<HTMLElement>('.commission-dropzone')!
    const pickButton = [...zone.querySelectorAll('button')].find(button => button.textContent === 'Dosya Seç')!
    expect(pickButton.disabled).toBe(true)
    expect(zone.querySelector('.commission-validity-hint')?.textContent).toBe('Önce geçerlilik başlangıcı ve bitişini seçin.')
    // One field opens a calendar for both days; days to come can be picked.
    const field = zone.querySelector<HTMLElement>('.commission-validity')!
    expect(field.querySelector('.date-range-picker-label')?.textContent).toBe('Geçerlilik Tarihleri')
    pick(field, '2026-11-02')
    expect(pickButton.disabled).toBe(true)
    pick(field, '2026-11-08')
    expect(pickButton.disabled).toBe(false)
    expect(zone.querySelector('.commission-validity-hint')).toBeNull()
  })

  it('changes a file\'s days from its card and refreshes the tariffs (reports no longer read them)', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    busyClient = client
    client.setQueryData(['report-order-profit', 'q'], { items: [] })
    act(() => root.render(<QueryClientProvider client={client}><CommissionTariffsPanel connectionId="c1" platformName="Trendyol" /></QueryClientProvider>))
    await settle()
    const card = container.querySelector<HTMLElement>('.commission-period')!
    act(() => [...card.querySelectorAll('button')].find(button => button.textContent === 'Tarihleri Değiştir')!.click())
    const form = card.querySelector<HTMLFormElement>('.commission-period-edit')!
    // The field opens on the days the file covers now.
    const field = form.querySelector<HTMLElement>('.commission-validity')!
    expect(field.querySelector('.date-range-picker-trigger')?.textContent).toContain('29')
    pick(field, '2026-10-28', '2026-11-09')
    const listed = apiState.calls.filter(call => call.path.endsWith('/commission-tariffs')).length
    act(() => [...form.querySelectorAll('button')].find(button => button.textContent === 'Kaydet')!.click())
    await settle()
    const put = apiState.calls.filter(call => call.method === 'PUT' && call.path.endsWith('/period'))
    expect(put.map(call => call.path)).toEqual(['/connections/c1/commission-tariffs/t3/period'])
    expect(JSON.parse(put[0].body!)).toEqual({ validFrom: '2026-10-28', validTo: '2026-11-09', wholeFile: true })
    expect(apiState.calls.filter(call => call.path.endsWith('/commission-tariffs')).length).toBeGreaterThan(listed)
    expect(client.getQueryState(['report-order-profit', 'q'])?.isInvalidated).toBe(false)
    expect(container.querySelector('.commission-period-edit')).toBeNull()
    expect(container.querySelector('.commission-message')?.textContent).toBe('Tarifenin geçerlilik tarihleri değiştirildi.')
  })

  // L47-6, L47-9, L47-10.
  it('takes one file at a time, empties the days once it is read and has the promotion screens read again', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    busyClient = client
    client.setQueryData(['promotion-offer', 'c1', 'ADVANTAGE', 'x'], { rows: [] })
    act(() => root.render(<QueryClientProvider client={client}><CommissionTariffsPanel connectionId="c1" platformName="Trendyol" /></QueryClientProvider>))
    await settle()
    const zone = container.querySelector<HTMLElement>('.commission-dropzone')!
    pick(zone.querySelector<HTMLElement>('.commission-validity')!, '2026-11-02', '2026-11-08')
    const drop = async (name: string) => {
      const event = new Event('drop', { bubbles: true, cancelable: true })
      Object.assign(event, { dataTransfer: { files: [new File(['x'], name)] } })
      await act(async () => { zone.dispatchEvent(event) })
    }
    const uploads = () => apiState.calls.filter(call => call.method === 'POST' && call.path.endsWith('/commission-tariffs')).length
    await drop('ilk.xlsx')
    await drop('ikinci.xlsx')
    expect(uploads()).toBe(1)
    await act(async () => { apiState.finishUpload() })
    await settle()
    expect(container.querySelector('.commission-message')?.textContent).toBe('1 ürünün tarifesi yüklendi.')
    expect(zone.querySelector('.commission-validity-hint')?.textContent).toBe('Önce geçerlilik başlangıcı ve bitişini seçin.')
    expect(client.getQueryState(['promotion-offer', 'c1', 'ADVANTAGE', 'x'])?.isInvalidated).toBe(true)
  })
})
