import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { testConnection } from '../../../test/connection'
import { testProduct, testVariant, testVariantPlatformStatus } from '../../../test/product'
import type { Product } from '../shared'

// Fiyat / Stok Düzenle over a whole filter (owner, 19 Dec 2026): the window reads the filter's variants, one rule for all, asks
// with the count, writes through the bulk write and names the variants the server refused.
const listCard = testProduct({ id: 'c1', title: 'Ürün 1', modelCode: 'M1', brandId: 'b1' })
const follower = testVariantPlatformStatus({ platform: 'Trendyol', platformCode: 'TRENDYOL', connectionId: 'ty', offerId: 'o-A', offerVersion: 5, listPrice: 120, salePrice: 100, followsPanelPrice: true })
const read: Product = {
  ...listCard,
  variants: [
    testVariant({ id: 'v-A', sku: 'A', productId: 'c1', version: 3, defaultListPrice: 120, defaultSalePrice: 100, onHand: 4, platformStatuses: [follower] }),
    testVariant({ id: 'v-B', sku: 'B', productId: 'c1', version: 7, defaultListPrice: 220, defaultSalePrice: 200, onHand: 9, platformStatuses: [] })
  ]
}
const sent = vi.hoisted(() => [] as Array<{ reason: string; rows: Array<Record<string, unknown>> }>)
const hubApi = vi.hoisted(() => vi.fn())
vi.mock('../../../shared/api', async importOriginal => ({ ...await importOriginal<typeof import('../../../shared/api')>(), hubApi }))

import { FilterPriceStockWindow, type FilterEditNotice } from './FilterPriceStockWindow'

let container: HTMLElement
let root: Root
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  sent.length = 0
  hubApi.mockReset()
  hubApi.mockImplementation(async (path: string, init?: RequestInit) => {
    if (path === '/products/c1') return read
    if (path === '/variants/bulk-writes') {
      const body = JSON.parse(String(init?.body)) as { reason: string; rows: Array<Record<string, unknown> & { variantId: string; offers?: unknown[] }> }
      sent.push(body)
      return { rows: body.rows.map(row => row.variantId === 'v-B'
        ? { variantId: row.variantId, panelPrice: row.panelPrice ? { id: row.variantId, status: 412, code: 'PRECONDITION_FAILED', message: 'Varyant başka biri tarafından değiştirildi.' } : null,
          stock: row.stock ? { id: row.variantId, status: 409, code: 'STOCK_CHANGED', message: 'Stok başka bir işlemle değişti.' } : null, offers: [] }
        : { variantId: row.variantId, panelPrice: row.panelPrice ? { id: row.variantId, status: 200, version: 4 } : null, stock: row.stock ? { id: row.variantId, status: 200, version: 2 } : null,
          offers: (row.offers ?? []).map(() => ({ id: 'o-A', status: 200, version: 6 })) }) }
    }
    throw new Error(`Test API fixture does not handle ${path}`)
  })
  container = document.createElement('main')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(() => {
  act(() => root.unmount())
  container.remove()
  document.body.innerHTML = ''
})

async function until(test: () => boolean, timeoutMs = 3000) {
  const started = Date.now()
  while (!test()) {
    if (Date.now() - started > timeoutMs) throw new Error('Timed out waiting for the window.')
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 10)) })
  }
}
const note = () => document.querySelector('.fps-note')?.textContent ?? ''
const mirror = () => document.querySelector<HTMLInputElement>('.fps-mirror input[type="checkbox"]')!
const button = (label: string) => Array.from(document.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent === label)
function type(label: string, value: string) {
  const input = document.querySelector<HTMLInputElement>(`input[aria-label="${label}"]`)!
  act(() => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value); input.dispatchEvent(new Event('input', { bubbles: true })) })
}
async function open(mode: 'price' | 'stock', onDone: (notice: FilterEditNotice) => void) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const target = { scope: 'filter' as const, ids: ['c1'], cardCount: 1, records: [listCard] }
  await act(async () => {
    const connections = [testConnection({ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol' })]
    root.render(<QueryClientProvider client={client}><FilterPriceStockWindow mode={mode} target={target} connections={connections} onClose={vi.fn()} onDone={onDone} /></QueryClientProvider>)
  })
  await until(() => !note().startsWith('Varyantlar okunuyor'))
}

describe('the filter-wide price and stock window', () => {
  it('raises every variant’s panel price by the rule, its follower with it, and names the variant the server refused', async () => {
    const onDone = vi.fn()
    await open('price', onDone)
    expect(document.querySelector('.rr-crumb, [class*="crumb"]')?.textContent).toContain('Filtredeki 1 Ürün')
    // Liste Fiyatına da Uygula comes ticked: the empty list box takes the sale box's +10 %.
    expect(mirror().checked).toBe(true)
    expect(document.querySelector<HTMLInputElement>('input[aria-label="Liste Fiyatı"]')?.placeholder).toBe('Satışla Aynı')
    type('Satış Fiyatı', '10')
    expect(note()).toBe('2 varyant değişecek')
    await act(async () => { button('Uygula')!.click() })
    await until(() => Boolean(document.querySelector('.rv-confirm-dialog')))
    expect(Array.from(document.querySelectorAll('.rv-confirm-message p')).map(line => line.textContent)[0]).toBe('Filtredeki 1 modelin 2 varyantında satış ve liste fiyatı %10 artırılacak.')
    await act(async () => { button('2 Varyantı Güncelle')!.click() })
    await until(() => onDone.mock.calls.length > 0)
    expect(sent).toHaveLength(1)
    expect(sent[0].rows.map(row => [row.variantId, row.panelPrice])).toEqual([['v-A', { expectedVersion: 3, listPrice: 132, salePrice: 110 }], ['v-B', { expectedVersion: 7, listPrice: 242, salePrice: 220 }]])
    // The marketplace that follows the panel price goes with it, at its own version.
    expect((sent[0].rows[0].offers as Array<{ offerId: string; expectedVersion: number }>).map(offer => [offer.offerId, offer.expectedVersion])).toEqual([['o-A', 5]])
    const notice = onDone.mock.calls[0][0] as FilterEditNotice
    expect(notice.title).toBe('Fiyatlar Kısmen Güncellendi')
    expect(notice.message).toBe('1 varyantın fiyatı güncellendi. 1 varyant yazılamadı; nedenleri bildirimlerde.')
    expect(notice.details).toEqual([{ label: 'kaydedilmedi: Varyant başka biri tarafından değiştirildi.', value: 'B', tone: 'error' }])
  })

  it('unticked, Liste Fiyatına da Uygula leaves the list prices and names the variants whose sale price would pass theirs', async () => {
    await open('price', vi.fn())
    await act(async () => { mirror().click() })
    expect(mirror().checked).toBe(false)
    type('Satış Fiyatı', '15')
    // A: 100 → 115 under its 120; B: 200 → 230 over its 220.
    expect(note()).toBe('1 varyant değişecek, 1 atlanacak')
    expect(document.querySelector('.fps-skips')?.textContent).toContain('Liste fiyatı satış fiyatından küçük kalır')
  })

  it('sets every variant’s stock against the on-hand it read and names the one an order moved meanwhile', async () => {
    const onDone = vi.fn()
    await open('stock', onDone)
    type('Miktar (Adet)', '0')
    expect(note()).toBe('2 varyant değişecek')
    await act(async () => { button('Uygula')!.click() })
    await until(() => Boolean(document.querySelector('.rv-confirm-dialog')))
    expect(Array.from(document.querySelectorAll('.rv-confirm-message p')).map(line => line.textContent)[0]).toBe('Filtredeki 1 modelin 2 varyantının stoğu 0 yapılacak.')
    await act(async () => { button('2 Varyantı Güncelle')!.click() })
    await until(() => onDone.mock.calls.length > 0)
    expect(sent[0].reason).toBe('Toplu stok değişikliği (filtre)')
    expect(sent[0].rows).toEqual([{ variantId: 'v-A', stock: { onHand: 0, expectedOnHand: 4 } }, { variantId: 'v-B', stock: { onHand: 0, expectedOnHand: 9 } }])
    const notice = onDone.mock.calls[0][0] as FilterEditNotice
    expect(notice.title).toBe('Stoklar Kısmen Güncellendi')
    expect(notice.details).toEqual([{ label: 'Stok başka bir işlemle değişti.', value: 'B', tone: 'error' }])
  })

  // Write-flow review (20 Dec 2026): a double click on Uygula asks once, a double click on the question's button writes once.
  it('writes once on a double click on Uygula and on the question', async () => {
    const onDone = vi.fn()
    await open('stock', onDone)
    type('Miktar (Adet)', '0')
    const apply = button('Uygula')!
    await act(async () => { apply.click(); apply.click() })
    await until(() => Boolean(document.querySelector('.rv-confirm-dialog')))
    expect(document.querySelectorAll('.rv-confirm-dialog')).toHaveLength(1)
    const yes = button('2 Varyantı Güncelle')!
    await act(async () => { yes.click(); yes.click() })
    await until(() => onDone.mock.calls.length > 0)
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    expect(sent).toHaveLength(1)
    expect(onDone).toHaveBeenCalledTimes(1)
  })
})
