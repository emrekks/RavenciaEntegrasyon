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
import { testProduct, testVariant } from '../../../test/product'
import { answerBulkWrites, bulkWritesPath } from '../../../test/bulk-writes'

// Toplu Düzenleme › Liste Fiyatına da Uygula (19 Dec 2026, ticked at first), the list box left empty: a percent or an amount moves the
// list price too, so "%10 artır" moves both prices of a 999 / 999 variant instead of refusing it for a sale price above its list price;
// Değeri Yaz raises only a list price below the new sale price, so a discount is never lost. A list price typed is used as typed;
// unticked, the empty box keeps each list price as before.
const variant = (id: string, size: string, list: number, sale: number) => testVariant({
  id, sku: `SKU-${size}`, modelCode: 'M1', optionSignature: `Renk:Bej|Beden:${size}`, onHand: 3, available: 3, inventoryVersion: 1, currency: 'TRY',
  platformStatuses: [], defaultListPrice: list, defaultSalePrice: sale, version: 1, options: { Renk: 'Bej', Beden: size }
})
const product = testProduct({ id: 'p1', title: 'Gömlek', modelCode: 'M1', activePlatforms: [], variants: [variant('v1', 'S', 500, 450), variant('v2', 'XL', 999, 999)] })

let container: HTMLDivElement
let root: Root
const sent: Array<{ path: string; body: { listPrice?: number; salePrice?: number } }> = []
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  sent.length = 0
  const single = async (path: string, init?: RequestInit) => { sent.push({ path, body: init?.body ? JSON.parse(String(init.body)) : {} }); return {} as never }
  vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => path === bulkWritesPath ? answerBulkWrites(init, single) as never : single(path, init))
  container = document.createElement('div')
  document.body.append(container)
})
afterEach(() => {
  act(() => root?.unmount())
  container.remove()
})

async function render() {
  root = createRoot(container)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () => {
    root.render(<QueryClientProvider client={client}><MemoryRouter><ProductQuickEditModal mode="price" products={[product]} connections={[]} onChanged={async () => undefined}
      onResult={() => undefined} onClose={() => undefined} /></MemoryRouter></QueryClientProvider>)
  })
  await click(document.body.querySelector<HTMLInputElement>('.rr-pc-chip-all input')!)
  await vi.waitFor(() => expect(document.body.querySelector('.rr-qe-bar')).not.toBeNull())
}
async function click(element: HTMLElement) { await act(async () => { element.click() }) }
async function type(label: string, value: string) {
  const input = document.body.querySelector<HTMLInputElement>(`.rr-qe-applyrow input[aria-label="${label}"]`)!
  await act(async () => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value); input.dispatchEvent(new Event('input', { bubbles: true })) })
}
async function percentUp() {
  await click(document.body.querySelector<HTMLButtonElement>('button[aria-label^="İşlem"]')!)
  await click(Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent === 'Yüzde Artır')!)
}
const mirror = () => document.body.querySelector<HTMLInputElement>('.rr-qe-mirror input[type="checkbox"]')!
const button = (root: ParentNode | null, label: string) => Array.from(root!.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent === label)!
async function applyAndSave() {
  await click(document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!)
  await click(button(document.body.querySelector('.rr-m-foot'), 'Kaydet'))
  await click(button(document.body.querySelector('[role="alertdialog"]'), 'Kaydet'))
  return sent.filter(call => call.path.endsWith('/default-prices')).map(call => [call.path, call.body.listPrice, call.body.salePrice])
}

describe('ProductQuickEditModal › Liste Fiyatına da Uygula', () => {
  it('comes ticked under the price row: the sale box’s change moves each list price too', async () => {
    await render(); await percentUp()
    expect(mirror().checked).toBe(true)
    expect(mirror().closest('label')?.textContent).toBe('Liste Fiyatına da Uygula')
    expect(document.body.querySelector<HTMLInputElement>('.rr-qe-applyrow input[aria-label="Liste Fiyatı (%)"]')!.placeholder).toBe('Satışla Aynı')
    await type('Satış Fiyatı (%)', '10')
    expect(await applyAndSave()).toEqual([['/variants/v1/default-prices', 550, 495], ['/variants/v2/default-prices', 1098.9, 1098.9]])
  })

  it('takes a list price typed as typed', async () => {
    await render(); await percentUp()
    await type('Satış Fiyatı (%)', '10'); await type('Liste Fiyatı (%)', '20')
    expect(await applyAndSave()).toEqual([['/variants/v1/default-prices', 600, 495], ['/variants/v2/default-prices', 1198.8, 1098.9]])
  })

  it('Değeri Yaz raises only a list price below the new sale price, and the cells show it before Kaydet', async () => {
    await render()
    expect(mirror().checked).toBe(true)
    expect(document.body.querySelector<HTMLInputElement>('.rr-qe-applyrow input[aria-label="Liste Fiyatı (₺)"]')!.placeholder).toBe('Gerekirse Yükselir')
    await type('Satış Fiyatı (₺)', '700')
    await click(document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!)
    const cell = (name: string) => document.body.querySelector<HTMLInputElement>(`input[aria-label="${name} liste fiyatı"]`)!.value
    // Bej S (500 / 450) rises to 700; Bej XL (999 / 999) keeps its 999 over the new 700.
    expect([cell('Bej S'), cell('Bej XL')]).toEqual(['700,00', '999,00'])
    await click(button(document.body.querySelector('.rr-m-foot'), 'Kaydet'))
    await click(button(document.body.querySelector('[role="alertdialog"]'), 'Kaydet'))
    expect(sent.filter(call => call.path.endsWith('/default-prices')).map(call => [call.path, call.body.listPrice, call.body.salePrice]))
      .toEqual([['/variants/v1/default-prices', 700, 700], ['/variants/v2/default-prices', 999, 700]])
  })

  it('unticked, keeps each list price and refuses the variant whose sale price would pass it', async () => {
    await render(); await percentUp()
    await click(mirror())
    expect(mirror().checked).toBe(false)
    await type('Satış Fiyatı (%)', '10')
    await click(document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!)
    expect(document.body.querySelector('.rr-m-foot .rv-draftbar-l1')!.textContent).toContain('liste fiyatı satış fiyatından küçük olamaz')
  })

  it('is not offered for the stock', async () => {
    await render()
    await click(document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!)
    await click(Array.from(document.body.querySelectorAll<HTMLElement>('.pm-pop [role="option"]')).find(item => item.textContent?.startsWith('Stok'))!)
    expect(document.body.querySelector('.rr-qe-mirror')).toBeNull()
  })
})
