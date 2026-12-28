import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { WritePermissionLineView, WritePermissionView } from '../../../shared/api/generated/api-types'
import { writeHoldMessages } from './write-hold'
import { WriteHoldNotice } from './WriteHoldNotice'

const line = (key: string, label: string, state: string, ...codes: string[]): WritePermissionLineView =>
  ({ key, label, state, reasons: codes.map(code => ({ code, message: `${code} cümlesi` })), sendTimeChecks: [{ code: 'ORDER_READ_FRESHNESS', message: 'Sipariş okuması beklenir.' }], delaySeconds: 0 })

const running = [line('price-stock-change', 'Fiyat ve Stok, Anlık Gönderim', 'CHECKED_AT_SEND'), line('publication', 'Ürün Yayını', 'OPEN')]

describe('writeHoldMessages', () => {
  it('says nothing while the writes go', () => expect(writeHoldMessages(running)).toEqual([]))

  it('says nothing about what the owner switched off or the screen shows elsewhere', () => {
    expect(writeHoldMessages([
      line('price-stock-change', 'Fiyat ve Stok, Anlık Gönderim', 'CLOSED', 'CONNECTION_WRITES_OFF', 'PRICE_WRITE_POLICY_OFF', 'STOCK_WRITE_POLICY_OFF', 'CONNECTION_PASSIVE'),
      line('price-stock-hourly', 'Fiyat ve Stok, Saatlik Kontrol', 'CLOSED', 'HOURLY_CYCLE_SHADOW', 'FULL_RECONCILE_RUN_PAUSED', 'FULL_RECONCILE_SCHEDULE_OFF'),
      line('price-stock-manual', 'Fiyat ve Stok, Platformlarda Güncelle', 'CLOSED', 'PANEL_SEND_UNSUPPORTED', 'CAPABILITY_NOT_VERIFIED'),
      line('shipment', 'Kargo İşlemleri', 'CLOSED', 'PTTAVM_SHIPMENT_WRITES_UNSUPPORTED', 'SHIPMENT_WRITE_POLICY_OFF')
    ])).toEqual([])
  })

  it('says a hold of every write once', () => {
    expect(writeHoldMessages([line('price-stock-change', 'Anlık', 'CLOSED', 'GLOBAL_WRITES_OFF', 'CONNECTION_WRITES_OFF'), line('publication', 'Ürün Yayını', 'CLOSED', 'GLOBAL_WRITES_OFF')]))
      .toEqual(['Gönderim durdu: sunucudaki genel gönderim anahtarı kapalı.'])
  })

  it('names the write a narrower hold keeps', () => {
    expect(writeHoldMessages([
      line('invoice-link', 'Fatura Linki', 'CLOSED', 'INVOICE_DELIVERY_WRITES_OFF'),
      line('publication', 'Ürün Yayını', 'CLOSED', 'CAPABILITY_NOT_VERIFIED'),
      line('return', 'İade Kararları', 'CLOSED', 'GATE_CLOSED_ORDER_ACTION_ADAPTER')
    ])).toEqual([
      'Fatura linkleri gitmiyor: sunucudaki fatura iletme anahtarı kapalı.',
      'Ürün Yayını gitmiyor: pazaryerinin yazma izni doğrulanmadı. Bağlantıyı Test Et’e bas.',
      'İade Kararları gitmiyor: panel nedenini bulamadı.'
    ])
  })
})

describe('WriteHoldNotice', () => {
  afterEach(() => vi.unstubAllGlobals())

  async function render(lines: WritePermissionLineView[]) {
    const view: WritePermissionView = { connectionId: 'c1', platformCode: 'N11', evaluatedAt: '2026-12-28T10:00:00Z', note: 'Not.', lines }
    const fetch = vi.fn(async () => new Response(JSON.stringify(view), { status: 200, headers: { 'Content-Type': 'application/json' } }))
    vi.stubGlobal('fetch', fetch)
    const container = document.createElement('div')
    const root = createRoot(container)
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    await act(async () => { root.render(<QueryClientProvider client={client}><WriteHoldNotice connectionId="c1" /></QueryClientProvider>) })
    await vi.waitFor(() => expect(client.isFetching() === 0 && fetch.mock.calls.length > 0).toBe(true))
    await act(async () => { await Promise.resolve() })
    return { container, close: () => act(() => root.unmount()) }
  }

  it('renders nothing while the writes go', async () => {
    const { container, close } = await render(running)
    expect(container.innerHTML).toBe('')
    close()
  })

  it('renders one warning when they stopped', async () => {
    const { container, close } = await render([line('price-stock-change', 'Anlık', 'CLOSED', 'GLOBAL_WRITES_OFF')])
    await vi.waitFor(() => expect(container.querySelector('[role="alert"]')?.textContent).toBe('Gönderim durdu: sunucudaki genel gönderim anahtarı kapalı.'))
    close()
  })
})
