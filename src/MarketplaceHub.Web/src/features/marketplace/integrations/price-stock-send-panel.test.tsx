import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const calls = vi.hoisted(() => [] as string[])

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return { ...original, hubApi: vi.fn(async (path: string) => { calls.push(path); return { jobId: null } }) }
})

import { closedPriceStockFlow } from './integration-helpers'
import { PriceStockSendPanel } from './PlatformSendPanels'

const price = (enabled: boolean) => ({ resourceType: 'PRICE_WRITE', enabled })
const stock = (enabled: boolean) => ({ resourceType: 'STOCK_WRITE', enabled })

describe('closedPriceStockFlow', () => {
  it('names the flows that are off; a missing row or an unread list is not off', () => {
    expect(closedPriceStockFlow([price(false), stock(true)])).toBe('Fiyat')
    expect(closedPriceStockFlow([price(true), stock(false)])).toBe('Stok')
    expect(closedPriceStockFlow([price(false), stock(false)])).toBe('Fiyat ve stok')
    expect(closedPriceStockFlow([price(true), stock(true)])).toBeNull()
    expect(closedPriceStockFlow([{ resourceType: 'ORDERS', enabled: false }])).toBeNull()
    expect(closedPriceStockFlow(undefined)).toBeNull()
  })
})

// "Değişen Tüm Ürünleri Gönder" is closed where the server would refuse it, and says why.
describe('PriceStockSendPanel', () => {
  let container: HTMLDivElement
  let root: Root
  beforeEach(() => { calls.length = 0; container = document.createElement('div'); document.body.appendChild(container); root = createRoot(container) })
  afterEach(() => { act(() => root.unmount()); container.remove() })

  async function render(props: Partial<Parameters<typeof PriceStockSendPanel>[0]>) {
    await act(async () => {
      root.render(<QueryClientProvider client={new QueryClient()}><PriceStockSendPanel connectionId="c1" writesEnabled connectionActive platformName="N11" {...props} /></QueryClientProvider>)
    })
    return [...container.querySelectorAll('button')].find(item => item.textContent === 'Değişen Tüm Ürünleri Gönder')!
  }

  it('is closed with its reason while a flow is off', async () => {
    const button = await render({ closedFlow: 'Stok' })
    const reason = 'Stok gönderimi kapalı. Pazaryerine Yazma bölümünde Otomatik Dış Yazmalar’ı açın.'
    expect(button.disabled).toBe(true)
    expect(button.title).toBe(reason)
    expect(container.querySelector('.n11-price-stock-send > p')!.textContent).toBe(reason)
    await act(async () => { button.click() })
    expect(calls).toEqual([])
  })

  it('names the permit the switches wait for, and the screen that sends without it', async () => {
    const button = await render({ closedFlow: 'Fiyat ve stok', needsPermit: true })
    expect(button.disabled).toBe(true)
    expect(button.title).toBe('Otomatik gönderim izni bekleniyor; o zamana kadar Ürünler ekranından ürün seçerek gönderebilirsiniz.')
  })

  it('names the master switch first', async () => {
    const button = await render({ writesEnabled: false, closedFlow: 'Fiyat ve stok' })
    expect(button.disabled).toBe(true)
    expect(button.title).toContain('dış yazma anahtarını')
  })

  it('sends while everything is on', async () => {
    const button = await render({})
    expect(button.disabled).toBe(false)
    expect(button.title).toBe('')
    expect(container.querySelector('.n11-price-stock-send > p')).toBeNull()
    await act(async () => { button.click() })
    expect(calls).toEqual(['/connections/c1/price-inventory-sync-jobs'])
  })
})
