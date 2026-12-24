import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// READONLY sees no product cost, profit or recommendation (CostProfitVisibility): the row's costPrice, every band's remaining and
// costs and the recommended band are null. The tab shows no Maliyet line, no profit badge, no star, no profit filter, no Toplu
// Seçim and no band sorts, and never says the cost is missing. A working role sees everything as before.
const apiState = vi.hoisted(() => ({ readonly: false, items: [] as unknown[] }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const costs = { cost: 154, cargo: 98.34, serviceFee: 13.19, stoppage: 4.5, netVat: 10, vatRate: 10 }
  const bands = [{ tier: 1, min: 563.84, max: null, rate: 21.5 }, { tier: 2, min: 510.42, max: 563.83, rate: 20.8 }, { tier: 3, min: 457.01, max: 510.41, rate: 19.3 }, { tier: 4, min: null, max: 457, rate: 17.5 }]
  const choice = (tier: number, price: number, remaining: number) => {
    const rate = bands[tier - 1].rate
    return { tier, price, rate, commission: Math.round(price * rate) / 100, remaining: apiState.readonly ? null : remaining, costs: apiState.readonly ? null : costs }
  }
  const tariff = { id: 't1', platformCode: 'TRENDYOL', periodStart: '2026-11-01T05:00:00Z', periodEnd: '2026-11-08T05:00:00Z', periodText: '1 – 8 Kasım', fileName: 'f.xlsx', uploadedAt: '2026-11-01T00:00:00Z',
    rowCount: 1, matchedRowCount: 1, isCurrent: true, periodLabel: null, groupId: null }
  const respond = async (path: string) => {
    if (path.endsWith('/commission-tariffs')) return [tariff]
    if (path.includes('/selection')) return { bulk: null, tier: null, minRate: null, minAmount: null, maxRate: null, maxAmount: null, choices: [] }
    if (path.includes('/facets')) return { categories: [], brands: [] }
    if (path.includes('/rows')) {
      const items = [{
        id: 'r1', barcode: 'B1', sellerSku: null, modelCode: 'MZ1', productName: 'Tek Ürün', size: 'Std', color: null, stock: 5, basisPrice: 535, currentSalePrice: 535, currentRate: 20.8, currentTier: 2, currentBandRate: 20.8,
        bands, nextLowerBand: null, matchesPanel: true, costPrice: apiState.readonly ? null : 154, imageUrl: null, recommendedTier: apiState.readonly ? null : 1,
        choices: [choice(1, 563.84, 120), choice(2, 535, 110), choice(3, 510.41, 100), choice(4, 457, 80)]
      }]
      apiState.items = items
      return (await import('./commission-tariff-rows.test-util')).compactRowPage({ items: items as never, totalCount: 1, page: 0, pageSize: 50 })
    }
    throw new Error(`unexpected ${path}`)
  }
  return { ...original, hubApi: vi.fn(respond) }
})

import { queryKeys } from '../../../shared/api/query-keys'
import { CommissionTariffsPanel } from './CommissionTariffsPanel'
import { BulkPicker } from './commission-tariffs/TariffFilters'
import { settleWhileBusy } from '../../../test/render'

let container: HTMLDivElement
let root: Root
let busyClient: QueryClient | null = null
const desktopMatchMedia = window.matchMedia

function viewport(phone: boolean) {
  window.matchMedia = (query: string) => ({
    matches: query.includes('prefers-reduced-motion: reduce') || (phone && query.includes('max-width: 760px')),
    media: query, onchange: null, addListener: () => undefined, removeListener: () => undefined,
    addEventListener: () => undefined, removeEventListener: () => undefined, dispatchEvent: () => false
  }) as MediaQueryList
}

async function show(role: string, phone: boolean) {
  apiState.readonly = role === 'READONLY'
  viewport(phone)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role })
  busyClient = client
  act(() => root.render(<QueryClientProvider client={client}><CommissionTariffsPanel connectionId={`c-${role}-${phone}`} platformName="Trendyol" /></QueryClientProvider>))
  await settleWhileBusy(busyClient, 1, 30)
  await settleWhileBusy(busyClient, 1, 30)
}

describe('commission tariff rows for READONLY', () => {
  beforeEach(() => {
    ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
    container = document.createElement('div')
    document.body.append(container)
    root = createRoot(container)
  })
  afterEach(() => { act(() => root.unmount()); container.remove(); window.matchMedia = desktopMatchMedia })

  it('shows no Maliyet line, profit badge, star, profit filter, Toplu Seçim or band sort in the table', async () => {
    await show('READONLY', false)
    const row = [...container.querySelectorAll('tr')].find(item => item.textContent?.includes('Tek Ürün'))!
    expect(row.textContent).not.toContain('Maliyet')
    expect(row.querySelectorAll('.unit-profit-badge')).toHaveLength(0)
    expect(row.querySelectorAll('.commission-best')).toHaveLength(0)
    expect(row.querySelectorAll('.commission-choice.is-unknown')).toHaveLength(0)
    expect(row.textContent).toContain('%20,8 komisyon')
    expect(container.textContent).not.toContain('Maliyet girilmemiş')
    expect(container.textContent).not.toContain('Kâr hesaplanamadı')
    expect(container.textContent).not.toContain('Toplu Seçim')
    expect(container.textContent).not.toContain('Kolon Seçimi')
    const heads = [...container.querySelectorAll('thead th')].map(cell => cell.textContent)
    expect(heads).toContain('1. Fiyat Aralığı')
    expect(container.querySelectorAll('thead th button.commission-sort')).toHaveLength(2)
  })

  it('shows the barcode alone under the product on a phone card', async () => {
    await show('READONLY', true)
    const card = container.querySelector('.commission-card')!
    expect(card.querySelector('.technical-text')?.textContent).toBe('B1')
    expect(card.textContent).not.toContain('Maliyet')
    expect(card.querySelectorAll('.unit-profit-badge')).toHaveLength(0)
  })

  it('still shows the product cost and the openable profit calculation to a working role', async () => {
    await show('OPERATIONS', false)
    const row = [...container.querySelectorAll('tr')].find(item => item.textContent?.includes('Tek Ürün'))!
    expect(row.textContent).toContain('Maliyet 154,00 ₺')
    expect(row.querySelectorAll('button.unit-profit-badge')).toHaveLength(4)
    expect(row.querySelectorAll('.commission-best').length).toBeGreaterThan(0)
    expect(container.textContent).toContain('Toplu Seçim')
    expect(container.textContent).toContain('Kolon Seçimi')
    expect(container.querySelectorAll('thead th button.commission-sort')).toHaveLength(6)
  })

  it('says a typed price was not read as a price, not that it is in no band', async () => {
    await show('OPERATIONS', false)
    const field = container.querySelector<HTMLInputElement>('input[aria-label="Tek Ürün için kendi fiyatın"]')!
    const type = (value: string) => act(() => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')?.set?.call(field, value)
      field.dispatchEvent(new Event('input', { bubbles: true }))
    })
    const said = () => field.closest('.commission-own')!.querySelector('small')?.textContent
    type('1.25')
    expect(said()).toBe('Geçerli bir fiyat değil; 1.250,50 gibi yazın')
    type('500')
    expect(said()).toContain('3. fiyat aralığı')
  })

  it('still shows the product cost on a phone card to a working role', async () => {
    await show('ACCOUNTING', true)
    expect(container.querySelector('.commission-card .technical-text')?.textContent).toBe('B1, Maliyet 154,00 ₺')
  })

  // L48-15: the server refuses a pick of these roles (RoleAuthorizationMiddleware), so nothing on the screen offers one.
  it.each(['READONLY', 'ACCOUNTING'])('offers no pick to %s', async role => {
    await show(role, false)
    const switches = [...container.querySelectorAll<HTMLButtonElement>('.commission-switch')]
    expect(switches.length).toBeGreaterThan(0)
    expect(switches.every(button => button.disabled)).toBe(true)
    expect(container.querySelector<HTMLInputElement>('.commission-own input')!.disabled).toBe(true)
    expect(container.textContent).not.toContain('Toplu Seçim')
  })

  // L47-8: the picks are saved as they change, so both buttons ask before they take them back.
  it.each([['Yapılan Seçimleri Kaldır', 'column 1'], ['Tüm Kolonlardan Seçimleri Kaldır', 'all']])('%s asks first', async (label, cleared) => {
    const calls: string[] = []
    const bulk = { kind: 'tier' as const, tier: 1, minRate: 12, minAmount: null, maxRate: null, maxAmount: null }
    act(() => root.render(<BulkPicker bulk={bulk} onApply={() => undefined} onClearColumn={column => calls.push(`column ${column}`)} onClearAll={() => calls.push('all')} />))
    const press = (within: ParentNode, text: string) => act(async () => { [...within.querySelectorAll('button')].find(button => button.textContent?.trim() === text)!.click() })
    const ask = async () => { act(() => container.querySelector<HTMLButtonElement>('.commission-bulk-trigger')!.click()); await press(container, label) }
    await ask()
    await press(document.querySelector('.rv-confirm-dialog')!, 'Vazgeç')
    expect(calls).toEqual([])
    await ask()
    await press(document.querySelector('.rv-confirm-dialog')!, 'Seçimleri Kaldır')
    expect(calls).toEqual([cleared])
  })

  // L47-8: "12.125" reads as twelve thousand one hundred and twenty-five.
  it('shows the applied Toplu Seçim value with a decimal comma', async () => {
    const bulk = { kind: 'tier' as const, tier: 1, minRate: 12.125, minAmount: null, maxRate: null, maxAmount: null }
    act(() => root.render(<BulkPicker bulk={bulk} onApply={() => undefined} onClearColumn={() => undefined} onClearAll={() => undefined} />))
    act(() => container.querySelector<HTMLButtonElement>('.commission-bulk-trigger')!.click())
    expect(container.querySelector<HTMLInputElement>('.commission-bulk-popover input[inputmode=decimal]')!.value).toBe('12,125')
  })
})
