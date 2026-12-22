import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, waitFor } from '../../../../test/render'
import type { Connection } from '../../shared'
import { ShopifyOrderCsvImportModal } from './OrderPlatformModals'

const connection = { id: 'shop-1', platformCode: 'SHOPIFY', displayName: 'Mağaza', externalStoreId: 'store' } as Connection
const rowError = (row: number) => `#${row}: CSV ${row}. satır, 'Total' sütunu: '12,50' tutar olarak okunamadı. Beklenen biçim 1250.50.`

async function send(status: number, body: unknown) {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    const [answer, code] = url.includes('/auth/csrf') ? [{ token: 'test', requestToken: 'test' }, 200] : [body, status]
    return new Response(JSON.stringify(answer), { status: code, headers: { 'Content-Type': 'application/json' } })
  }))
  const onFeedback = vi.fn()
  render(<QueryClientProvider client={new QueryClient()}><ShopifyOrderCsvImportModal connections={[connection]} onClose={() => undefined} onFeedback={onFeedback} /></QueryClientProvider>)
  const input = await waitFor(() => document.body.querySelector<HTMLInputElement>('input[type="file"]'))
  Object.defineProperty(input, 'files', { value: [new File(['Name'], 'siparis.csv', { type: 'text/csv' })] })
  await act(async () => { input.dispatchEvent(new Event('change', { bubbles: true })) })
  await act(async () => { document.body.querySelector<HTMLButtonElement>('button.rr-primary')!.click() })
  return onFeedback
}
const lines = (selector: string) => waitFor(() => { const found = [...document.body.querySelectorAll(selector)].map(line => line.textContent); return found.length ? found : null })

describe('Shopify Siparişlerini Aktar', () => {
  afterEach(() => { cleanup(); vi.unstubAllGlobals() })

  it('keeps a refused file’s rows and columns in the window, one per line', async () => {
    const onFeedback = await send(422, { code: 'SHOPIFY_CSV_INVALID', title: `Dosyadaki hiçbir sipariş aktarılmadı.\n${rowError(2)}\n${rowError(3)}`, status: 422 })

    expect(await lines('[role="alert"] > div > div')).toEqual(['Dosyadaki hiçbir sipariş aktarılmadı.', rowError(2), rowError(3)])
    expect(onFeedback).toHaveBeenCalledWith(expect.stringContaining('nedeni pencerede'), 'error')
  })

  it('lists the notes of an imported file one per line', async () => {
    await send(200, { fileRows: 3, fileOrders: 3, matchedOrders: 1, updatedOrders: 1, updatedLines: 1, unmatchedOrders: 0, refusedOrders: 2, ambiguousOrders: 0, unmatchedLines: 0, unmatchedOrderNumbers: [], issues: [rowError(3), rowError(4)] })

    expect(await lines('.rr-kv dd > div')).toEqual([rowError(3), rowError(4)])
    expect(document.body.textContent).toContain('0 eşleşmeyen, 2 reddedilen')
    expect(document.body.querySelector('[role="alert"]')).toBeNull()
  })

  it('says how many unmatched orders are not listed', async () => {
    await send(200, { fileRows: 27, fileOrders: 27, matchedOrders: 0, updatedOrders: 0, updatedLines: 0, unmatchedOrders: 27, refusedOrders: 0, ambiguousOrders: 0, unmatchedLines: 0, unmatchedOrderNumbers: Array.from({ length: 25 }, (_, index) => `#${index + 1}`), issues: [] })

    expect(document.body.textContent).toContain('#25 ve 2 sipariş daha')
  })
})
