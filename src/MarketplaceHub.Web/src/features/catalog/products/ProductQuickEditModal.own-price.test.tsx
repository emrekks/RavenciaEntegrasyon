import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return { ...original, hubApi: vi.fn(async (path: string) => { throw new Error(`Test API fixture does not handle ${path}`) }) }
})

import { hubApi } from '../../../shared/api'
import { ProductQuickEditModal } from './ProductQuickEditModal'
import type { Product } from '../shared'
import { testProduct, testVariant, testVariantPlatformStatus } from '../../../test/product'
import { answerBulkWrites, bulkWritesPath } from '../../../test/bulk-writes'

const product: Product = testProduct({
  id: 'p1', title: 'Gömlek', modelCode: 'M1',
  variants: [['v1', 'S'], ['v2', 'XL']].map(([id, size]) => testVariant({
    id, sku: `SKU-${id}`, modelCode: 'M1', optionSignature: `Renk:Bej|Beden:${size}`, options: { Renk: 'Bej', Beden: size }, currency: 'TRY', defaultListPrice: 500, defaultSalePrice: 450, version: 1
  }))
})

let container: HTMLDivElement
let root: Root
const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
const sent: Array<{ path: string; method?: string; body: unknown }> = []
async function render(shown: Product) {
  await act(async () => {
    root.render(<QueryClientProvider client={client}>
      <MemoryRouter><ProductQuickEditModal mode="price" products={[shown]} connections={[{ id: 'c1', displayName: 'Trendyol', platformCode: 'TRENDYOL' }] as never} onChanged={async () => undefined} onClose={() => undefined} /></MemoryRouter>
    </QueryClientProvider>)
  })
}
async function click(element: HTMLElement) { await act(async () => { element.click() }) }
async function pickTrendyolSale() {
  await click(document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!)
  await click(Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.startsWith('Trendyol'))!)
}
async function type(input: HTMLInputElement, value: string) {
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}
const bar = () => document.body.querySelector('.rr-m-foot')
const buttonIn = (within: Element, label: string) => Array.from(within.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === label)!
const barButton = (label: string) => buttonIn(bar()!, label)
const dialogButton = (label: string) => buttonIn(document.body.querySelector('[role="alertdialog"]')!, label)

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  sent.length = 0
  const single = async (path: string, init?: RequestInit) => { sent.push({ path, method: init?.method, body: init?.body ? JSON.parse(String(init.body)) : {} }); return {} as never }
  vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => path === bulkWritesPath ? answerBulkWrites(init, single) as never : single(path, init))
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(() => { act(() => root.unmount()); container.remove() })

// Owner, 23 Dec 2026 ("Tutar Zorunlu Olsun"): turned on, Özel Fiyat is saved only with an amount typed for each variant; the price
// the marketplace held so far (200 here, the panel sells at 450) is neither shown as the own price nor taken for it.
describe('ProductQuickEditModal Özel Fiyat turned on', () => {
  const following: Product = {
    ...product,
    variants: product.variants.map(item => (
      { ...item, platformStatuses: [testVariantPlatformStatus({ platform: 'Trendyol', platformCode: 'TRENDYOL', connectionId: 'c1', offerId: `o-${item.id}`, offerVersion: 1, listPrice: 200, salePrice: 200, currency: 'TRY', followsPanelPrice: true })] }
    ))
  }
  const saved = (id: string, salePrice: number): Product => ({ ...following, variants: following.variants.map(item => item.id !== id ? item : { ...item, platformStatuses: item.platformStatuses!.map(status => ({ ...status, offerVersion: 2, listPrice: salePrice, salePrice, followsPanelPrice: false })) }) })
  const toggle = () => document.body.querySelector<HTMLInputElement>('input.rr-qt-switch')!
  const cell = (size: string) => document.body.querySelector<HTMLInputElement>(`input[aria-label="Bej ${size} satış fiyatı"]`)!
  async function turnOn() {
    await render(following)
    await pickTrendyolSale()
    await click(toggle())
  }

  it('asks for the amount of every variant: empty marked cells, Kaydet off with the reason', async () => {
    await turnOn()
    expect([cell('S').value, cell('XL').value]).toEqual(['', ''])
    expect(cell('S').getAttribute('aria-invalid')).toBe('true')
    expect(cell('S').title).toContain('Tutar yazın')
    expect(barButton('Kaydet').disabled).toBe(true)
    expect(bar()?.textContent).toContain("Tutar yazın ya da Özel Fiyat'ı kapatın.")
    await type(cell('S'), '480')
    expect(cell('S').getAttribute('aria-invalid')).toBeNull()
    expect(cell('XL').getAttribute('aria-invalid')).toBe('true')
    expect(barButton('Kaydet').disabled).toBe(true)
    // A 0 is no amount.
    await type(cell('XL'), '0')
    expect(barButton('Kaydet').disabled).toBe(true)
    expect(sent).toEqual([])
  })

  // Owner, 24 Dec 2026: a store price the product file named while the switch was off is in its cell, ready for Kaydet.
  it('opens a cell with the price the product file left waiting, and sends it with Kaydet', async () => {
    await render({ ...following, variants: following.variants.map(item => item.id !== 'v1' ? item : { ...item, platformStatuses: item.platformStatuses!.map(status => ({ ...status, ownListPrice: 799, ownSalePrice: 749 })) }) })
    await pickTrendyolSale()
    await click(toggle())
    expect([cell('S').value, cell('XL').value]).toEqual(['749,00', ''])
    expect(cell('S').getAttribute('aria-invalid')).toBeNull()
    expect(barButton('Kaydet').disabled).toBe(true)
    await type(cell('XL'), '480')
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    expect(sent.map(call => [call.path, call.body])).toMatchObject([
      ['/channel-offers/o-v1', { listPrice: 799, salePrice: 749, followsPanelPrice: false }],
      ['/channel-offers/o-v2', { salePrice: 480, followsPanelPrice: false }]
    ])
  })

  it('saves the choice with each price, the price it held so far too when it is typed', async () => {
    await turnOn()
    await type(cell('S'), '480')
    await type(cell('XL'), '200')
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    expect(sent.map(call => [call.path, call.method, call.body])).toMatchObject([
      ['/channel-offers/o-v1', 'PATCH', { listPrice: 480, salePrice: 480, followsPanelPrice: false }],
      ['/channel-offers/o-v2', 'PATCH', { listPrice: 200, salePrice: 200, followsPanelPrice: false }]
    ])
    expect(toggle().checked).toBe(true)
    expect(bar()?.textContent).toContain('1 kanalda Özel Fiyat seçimi kaydedildi')
  })

  it('keeps the switch as a draft when one of its prices was refused', async () => {
    await turnOn()
    await type(cell('S'), '480')
    await type(cell('XL'), '490')
    const answer = vi.mocked(hubApi).getMockImplementation()!
    vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => path === bulkWritesPath
      ? answerBulkWrites(init, async (single: string) => { if (single === '/channel-offers/o-v2') throw new Error('Reddedildi.'); return {} as never }) as never
      : answer(path, init))
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    // The list read again: the written variant keeps its own price now, the refused one still waits for its own.
    await render(saved('v1', 480))
    expect(bar()?.textContent).not.toContain('Özel Fiyat seçimi kaydedildi')
    expect(cell('S').value).toBe('480,00')
    expect(cell('XL').value).toBe('490,00')
    expect(bar()?.textContent).toContain('Reddedildi.')
    expect(toggle().checked).toBe(true)
  })

  // Bej S was written with 480, Bej XL refused: the store is mixed on the server, so turning the switch off has to reach it.
  it('after a partly refused Kaydet, turning the switch off is sent; Vazgeç shows the store as mixed', async () => {
    await turnOn()
    await type(cell('S'), '480')
    await type(cell('XL'), '490')
    const answer = vi.mocked(hubApi).getMockImplementation()!
    vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => path === bulkWritesPath
      ? answerBulkWrites(init, async (single: string) => { if (single === '/channel-offers/o-v2') throw new Error('Reddedildi.'); return {} as never }) as never
      : answer(path, init))
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    await render(saved('v1', 480))
    await click(barButton('Vazgeç'))
    expect(toggle().indeterminate).toBe(true)
    expect(cell('S').value).toBe('480,00')
    expect(cell('XL')).toBeNull()
    await click(toggle())
    await click(toggle())
    expect(toggle().checked).toBe(false)
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    expect(sent.map(call => [call.path, call.method, call.body])).toEqual([['/channel-offers/panel-price-follow', 'PUT', { connectionId: 'c1', variantIds: ['v1'], followsPanelPrice: true }]])
  })

  it('the switch turned off right after a partly refused Kaydet is a change to save', async () => {
    await turnOn()
    await type(cell('S'), '480')
    await type(cell('XL'), '490')
    vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === bulkWritesPath) return answerBulkWrites(init, async (single: string) => { if (single === '/channel-offers/o-v2') throw new Error('Reddedildi.'); return {} as never }) as never
      sent.push({ path, method: init?.method, body: JSON.parse(String(init?.body)) }); return {} as never
    })
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    await render(saved('v1', 480))
    await click(toggle())
    expect(bar()?.textContent).toContain('1 değişiklik kaydedilmedi')
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    expect(sent.map(call => call.path)).toEqual(['/channel-offers/panel-price-follow'])
  })

  const unpriced = (isLinked: boolean): Product => ({ ...product, variants: product.variants.map(item => ({ ...item, platformStatuses: [testVariantPlatformStatus({ platform: 'Trendyol', platformCode: 'TRENDYOL', connectionId: 'c1', isLinked, isMatched: isLinked })] })) })
  it('asks for the amount of a variant linked to the store without a price record, and opens the record with it', async () => {
    await render(unpriced(true))
    await pickTrendyolSale()
    await click(toggle())
    expect(cell('S').getAttribute('aria-invalid')).toBe('true')
    expect(barButton('Kaydet').disabled).toBe(true)
    await type(cell('S'), '480')
    await type(cell('XL'), '490')
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    expect(sent.map(call => [call.path, call.method, call.body])).toMatchObject([
      ['/channel-offers', 'POST', { variantId: 'v1', salePrice: 480, followsPanelPrice: false }],
      ['/channel-offers', 'POST', { variantId: 'v2', salePrice: 490, followsPanelPrice: false }]
    ])
    expect(bar()?.textContent).toContain('1 kanalda Özel Fiyat seçimi kaydedildi')
  })

  it('on a store no variant is linked to, Kaydet stays off until an amount is typed', async () => {
    await render(unpriced(false))
    await pickTrendyolSale()
    await click(toggle())
    expect(cell('S').getAttribute('aria-invalid')).toBeNull()
    expect(barButton('Kaydet').disabled).toBe(true)
    expect(bar()?.textContent).toContain('Tutar yazın')
    await type(cell('S'), '480')
    expect(barButton('Kaydet').disabled).toBe(false)
    expect(sent).toEqual([])
  })

  it('turned off again asks for no amount and leaves nothing to save', async () => {
    await turnOn()
    await click(toggle())
    expect(bar()?.textContent).toContain('Değişiklik yok')
    expect(bar()?.textContent).not.toContain('Tutar yazın')
  })
})
