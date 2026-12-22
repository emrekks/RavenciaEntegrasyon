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
import { queryKeys } from '../../../shared/api/query-keys'
import { ProductQuickEditModal } from './ProductQuickEditModal'
import type { Product } from '../shared'
import { testProduct, testVariant } from '../../../test/product'
import { waitFor } from '../../../test/render'

// Maliyet in the products page's Toplu Düzenleme (owner, 19 Dec 2026): the panel's own unit cost, one box a variant like Stok,
// written alone by Kaydet (POST /variants/cost-writes); nothing goes to a marketplace.
const variant = (id: string, size: string, costPrice: number | null) => testVariant({
  id, sku: `SKU-${id}`, modelCode: 'M1', optionSignature: `Renk:Bej|Beden:${size}`, onHand: 3, available: 3, inventoryVersion: 1, currency: 'TRY', platformStatuses: [],
  defaultListPrice: 500, defaultSalePrice: 450, version: 4, costPrice, options: { Renk: 'Bej', Beden: size }
})
const product: Product = testProduct({ id: 'p1', title: 'Gömlek', updatedAt: '2026-11-01T00:00:00Z', modelCode: 'M1', activePlatforms: [], totalStock: 6, variants: [variant('v1', 'S', 40), variant('v2', 'XL', 100)] })

let container: HTMLDivElement
let root: Root
const calls: Array<{ path: string; body: { writes?: Array<{ variantId: string; expectedVersion: number; costPrice: number }> } }> = []
const results: Array<[string, string, string]> = []
// Uygula and Kaydet load the write module first: what they change is waited for, not read at once.
const wait = (check: () => void) => waitFor(() => { check(); return true }, 4000)
async function render(role?: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  if (role) client.setQueryData(queryKeys.me(), { role })
  root = createRoot(container)
  await act(async () => {
    root.render(<QueryClientProvider client={client}>
      <MemoryRouter><ProductQuickEditModal products={[product]} connections={[]} onChanged={async () => undefined} onResult={(title, message, kind) => { results.push([title, message, kind]) }} onClose={() => undefined} /></MemoryRouter>
    </QueryClientProvider>)
  })
}
async function click(element: HTMLElement) { await act(async () => { element.click() }) }
async function type(input: HTMLInputElement, value: string) {
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}
const trigger = () => document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!
const options = async () => { await click(trigger()); return Array.from(document.body.querySelectorAll('[role="option"]')).map(item => item.textContent) }
async function pickCost() { await click(trigger()); await click(Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.startsWith('Maliyet'))!) }
const costBox = (sku: string) => document.body.querySelector<HTMLInputElement>(`input[aria-label="${sku} maliyet"]`)!
const stepField = () => document.body.querySelector<HTMLInputElement>('.rr-qe-applyrow input[aria-label^="Maliyet"]')!
const selectAll = async () => { await click(document.body.querySelector<HTMLInputElement>('.rr-pc-chip-all input')!); await wait(() => expect(document.body.querySelector('.rr-qe-bar')).not.toBeNull()) }
const footBar = () => document.body.querySelector('.rr-m-foot')
const barButton = (label: string) => Array.from(footBar()!.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === label)!
const dialog = () => document.body.querySelector('[role="alertdialog"]')
const dialogButton = (label: string) => Array.from(dialog()!.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === label)!
async function chooseOperation(label: string) {
  await click(document.body.querySelector<HTMLButtonElement>('button[aria-label^="İşlem"]')!)
  await click(Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent === label)!)
}

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  calls.length = 0; results.length = 0
  vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => {
    const body = JSON.parse(String(init?.body ?? '{}'))
    calls.push({ path, body })
    if (path === '/variants/cost-writes') return { writes: (body.writes as Array<{ variantId: string; expectedVersion: number }>).map(write => ({ id: write.variantId, status: 200, version: write.expectedVersion + 1 })) } as never
    return {} as never
  })
  container = document.createElement('div')
  document.body.append(container)
})
afterEach(() => {
  act(() => root?.unmount())
  container.remove()
})

describe('ProductQuickEditModal Maliyet value', () => {
  it('is in the Değer list right under Stok and Panel Fiyatı, and not offered to READONLY', async () => {
    await render('OPERATIONS')
    expect(await options()).toEqual(['Stok', 'Panel Fiyatı', 'Maliyet'])
  })

  it('READONLY is not given the cost, so the list has no Maliyet', async () => {
    await render('READONLY')
    expect(await options()).toEqual(['Stok', 'Panel Fiyatı'])
  })

  it('shows one box a variant with its stored cost, an empty box where none is entered', async () => {
    await render()
    await pickCost()
    expect(costBox('SKU-v1').value).toBe('40,00')
    expect(document.body.querySelector('.rr-mx-pair')).toBeNull()
    expect(document.body.textContent).toContain('Maliyet')
  })

  it('Değeri Yaz, Yüzde and Tutar change the cost of the selected variants as drafts and Kaydet writes only costs, at each variant version', async () => {
    await render(); await pickCost(); await selectAll()
    await click(document.body.querySelector<HTMLButtonElement>('button[aria-label^="İşlem"]')!)
    const labels = Array.from(document.body.querySelectorAll('[role="option"]')).map(item => item.textContent)
    await click(document.body.querySelector<HTMLButtonElement>('button[aria-label^="İşlem"]')!)
    expect(labels).toEqual(['Değeri Yaz', 'Yüzde Artır', 'Yüzde Azalt', 'Tutar Artır (₺)', 'Tutar Azalt (₺)'])
    await chooseOperation('Yüzde Artır')
    await type(stepField(), '10')
    await click(document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!)
    await wait(() => expect([costBox('SKU-v1').value, costBox('SKU-v2').value]).toEqual(['44,00', '110,00']))
    expect(footBar()?.textContent).toContain('2 hücre taslak oldu')
    expect(calls).toEqual([])
    await chooseOperation('Tutar Azalt (₺)')
    await type(stepField(), '4')
    await click(document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!)
    await wait(() => expect([costBox('SKU-v1').value, costBox('SKU-v2').value]).toEqual(['40,00', '106,00']))
    await click(barButton('Kaydet'))
    expect(dialog()?.querySelector('h2')?.textContent).toBe('Maliyet Kaydedilsin mi?')
    expect(Array.from(dialog()!.querySelectorAll('p')).map(line => line.textContent)).toEqual(['1 varyantın maliyeti değişecek.', 'Pazaryerine bir şey gönderilmez.'])
    await click(dialogButton('Kaydet'))
    await wait(() => expect(calls).toEqual([{ path: '/variants/cost-writes', body: { writes: [{ variantId: 'v2', expectedVersion: 4, costPrice: 106 }] } }]))
    await wait(() => expect(footBar()?.textContent).toContain('1 varyantın maliyeti kaydedildi'))
    await wait(() => expect(results.at(-1)?.[0]).toBe('Maliyet Kaydedildi'))
  })

  it('a typed cost writes a value; 0 and an emptied box are "not entered", a negative cost keeps Kaydet off', async () => {
    await render(); await pickCost()
    await type(costBox('SKU-v1'), '0')
    expect(barButton('Kaydet').disabled).toBe(false)
    await type(costBox('SKU-v2'), '-5')
    expect(barButton('Kaydet').disabled).toBe(true)
    expect(footBar()?.textContent).toContain('Maliyet negatif olamaz.')
    expect(costBox('SKU-v2').getAttribute('aria-invalid')).toBe('true')
    await type(costBox('SKU-v2'), '')
    await click(barButton('Kaydet')); await click(dialogButton('Kaydet'))
    await wait(() => expect(calls.map(call => call.body.writes?.map(write => [write.variantId, write.costPrice]))).toEqual([[['v1', 0], ['v2', 0]]]))
  })

  it('a percent cannot move a variant that has no cost', async () => {
    const empty: Product = { ...product, variants: [variant('v1', 'S', null), variant('v2', 'XL', 100)] }
    const client = new QueryClient()
    root = createRoot(container)
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><ProductQuickEditModal products={[empty]} connections={[]} onClose={() => undefined} /></MemoryRouter></QueryClientProvider>) })
    await pickCost(); await selectAll()
    await chooseOperation('Yüzde Artır')
    await type(stepField(), '10')
    await click(document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!)
    await wait(() => expect(costBox('SKU-v2').value).toBe('110,00'))
    expect(footBar()?.textContent).toContain('maliyet yok')
  })
})
