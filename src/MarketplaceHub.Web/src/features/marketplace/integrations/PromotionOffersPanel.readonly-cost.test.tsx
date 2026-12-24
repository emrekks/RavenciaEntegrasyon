import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// READONLY sees no cost or profit (CostProfitVisibility): costPrice, costLow/costHigh, every price's remaining and costs and the
// Plus gain are null. READONLY sees no Maliyet in the row codes, no profit badge, no Fark column or count, no profit filter, and
// never "Maliyet girilmemiş / eksik"; a working role sees everything as before.
const apiState = vi.hoisted(() => ({ readonly: false, uploads: 0 }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    // An upload that is still on its way.
    if (init?.method === 'POST') { apiState.uploads++; return new Promise(() => undefined) }
    const costs = apiState.readonly ? null : { cost: 160, cargo: 98.34, serviceFee: 13.19, stoppage: 3.5, netVat: 1.2, vatRate: 10 }
    const price = (value: number, remaining: number) => ({ price: value, rate: 14.1, commission: 56.4, remaining: apiState.readonly ? null : remaining, costs })
    const summary = (kind: string) => ({ kind, fileName: 'f.xlsx', uploadedAt: '2026-11-01T00:00:00Z', periodText: null, rowCount: 1, matchedRowCount: 1 })
    const product = { modelCode: 'MZ1', productName: 'Tek Ürün', color: null, imageUrl: null, stock: 5, promotions: null }
    if (path.endsWith('/promotion-offers')) return [summary('PLUS'), summary('FLASH')]
    if (
      path.endsWith('/promotion-offers/PLUS')
    ) return {
      offer: summary('PLUS'),
      plus: [{ ...product, barcode: 'B1', sellerSku: null, size: 'Std', costPrice: apiState.readonly ? null : 160, now: price(359, 40), plus: price(400, 74.61), gain: apiState.readonly ? null : 34.61 }],
      advantage: null,
      flash: null
    }
    if (
      path.endsWith('/promotion-offers/FLASH')
    ) return {
      offer: summary('FLASH'),
      plus: null,
      advantage: null,
      flash: [
        {
          ...product,
          barcodes: ['B1', 'B2'],
          costLow: apiState.readonly ? null : 150,
          costHigh: apiState.readonly ? null : 170,
          inTariff: true,
          campaign: false,
          now: price(359, 40),
          slots: [{ slot: '24 Saat', start: '2026-11-10T00:00:00Z', end: '2026-11-11T00:00:00Z', price: price(380, 60) }]
        }
      ]
    }
    throw new Error(`unexpected ${path}`)
  }
  return { ...original, hubApi: vi.fn(respond) }
})

import { queryKeys } from '../../../shared/api/query-keys'
import { PromotionOffersPanel, type PromotionKind } from './PromotionOffersPanel'
import { settleWhileBusy } from '../../../test/render'

let container: HTMLDivElement
let root: Root

async function show(role: string, kind: PromotionKind) {
  apiState.readonly = role === 'READONLY'
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role })
  act(() => root.render(<QueryClientProvider client={client}><PromotionOffersPanel connectionId={`c-${role}-${kind}`} kind={kind} /></QueryClientProvider>))
  await settleWhileBusy(client, 1, 30)
  await settleWhileBusy(client, 1, 30)
}

const table = () => container.querySelector('.commission-table')!

describe('promotion offers for READONLY', () => {
  beforeEach(() => {
    ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
    container = document.createElement('div')
    document.body.append(container)
    root = createRoot(container)
  })
  afterEach(() => { act(() => root.unmount()); container.remove() })

  it('Plus: no Maliyet beside the barcode, no profit badge, no Fark column, no profit filter', async () => {
    await show('READONLY', 'PLUS')
    expect(table().textContent).not.toContain('Maliyet')
    expect(table().querySelector('.promotion-code')?.textContent).toBe('B1')
    expect(table().querySelectorAll('.unit-profit-badge')).toHaveLength(0)
    expect([...table().querySelectorAll('thead th')].map(cell => cell.textContent)).toEqual(['', 'Ürün', 'Stok', 'Güncel Fiyat', 'Plus Teklifi'])
    expect(container.querySelector('.commission-plan-count')?.textContent).toBe('1 ürün')
    expect(container.textContent).not.toContain('Kolon Seçimi')
    expect(container.textContent).not.toContain('Kâr')
  })

  it('Flash: no cost range in the offer line', async () => {
    await show('READONLY', 'FLASH')
    expect(table().textContent).not.toContain('Maliyet')
    expect(table().querySelector('.promotion-code')?.textContent).toBe('2 beden')
    expect(table().querySelectorAll('.unit-profit-badge')).toHaveLength(0)
    expect(container.querySelector('.commission-plan-count')?.textContent).toBe('1 flaş teklifi')
  })

  it('Plus: a working role sees the cost beside the barcode and opens the calculation', async () => {
    await show('OPERATIONS', 'PLUS')
    expect(table().querySelector('.promotion-code')?.textContent).toBe('B1, Maliyet 160,00 ₺')
    expect(table().querySelectorAll('button.unit-profit-badge')).toHaveLength(1)
    expect([...table().querySelectorAll('thead th')].map(cell => cell.textContent)).toContain('Fark')
    expect(container.textContent).toContain('Kolon Seçimi')
  })

  it('Flash: a working role sees the cost range', async () => {
    await show('OWNER', 'FLASH')
    expect(table().querySelector('.promotion-code')?.textContent).toContain('2 beden, Maliyet 150,00 ₺ – 170,00 ₺')
  })

  it.each(['PLUS', 'ADVANTAGE', 'FLASH'] as const)('%s takes no second file while the first one is uploading (L47-9)', async kind => {
    await show('OWNER', kind)
    apiState.uploads = 0
    const drop = async () => {
      const event = Object.assign(new Event('drop', { bubbles: true, cancelable: true }), { dataTransfer: { files: [new File(['x'], 'teklif.xlsx')] } })
      await act(async () => { container.querySelector('.commission-dropzone')!.dispatchEvent(event) })
    }
    await drop()
    expect(container.querySelector('.commission-dropzone strong')?.textContent).toBe('Dosya okunuyor…')
    await drop()
    expect(apiState.uploads).toBe(1)
  })
})
