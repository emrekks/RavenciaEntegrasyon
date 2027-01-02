import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return { ...original, hubApi: vi.fn(async (path: string) => { throw new Error(`Test API fixture does not handle ${path}`) }) }
})

import { ApiRequestError, hubApi } from '../../../shared/api'
import { ProductQuickEditModal } from './ProductQuickEditModal'
import type { Product } from '../shared'
import { testProduct, testVariant } from '../../../test/product'
import { answerBulkWrites, bulkWritesPath } from '../../../test/bulk-writes'

// A small server beside the window: the stock an order can lower while the window is open (L43-2, L101-1). The window gets the
// stock it reads again only through onChanged, as on the products list.
const variant = (id: string, onHand: number) => testVariant({ id, sku: `SKU-${id}`, modelCode: 'M1', optionSignature: `Renk:Bej|Beden:${id}`, onHand, available: onHand, options: { Renk: 'Bej', Beden: id } })
const productWith = (stock: Record<string, number>): Product => testProduct({ id: 'p1', title: 'Gömlek', modelCode: 'M1', variants: Object.entries(stock).map(([id, onHand]) => variant(id, onHand)) })

let container: HTMLDivElement
let root: Root
let server: Record<string, number> = {}
let writes: Array<{ id: string; onHand: number; expected: number }> = []
let lose = false
// The request never reaches the server (dead), or is refused whole before it runs (refuse).
let dead = false
let refuse = 0
// The first attempt is written, its answer is lost, and the client's own resend is refused (401 or 429).
let refuseResend = 0
const results: Array<[string, string, string]> = []
const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })

const paint = (stock: Record<string, number>) => root.render(<QueryClientProvider client={client}><MemoryRouter>
  <ProductQuickEditModal products={[productWith(stock)]} onChanged={async () => { paint({ ...server }) }}
    onResult={(title, message, kind) => { results.push([title, message, kind]) }} onClose={() => undefined} />
</MemoryRouter></QueryClientProvider>)
const show = async (stock: Record<string, number>) => { await act(async () => { paint(stock) }) }
const click = async (element: HTMLElement) => { await act(async () => { element.click() }) }
async function type(input: HTMLInputElement, value: string) {
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}
const box = (id: string) => document.body.querySelector<HTMLInputElement>(`input[aria-label="SKU-${id} stok"]`)!
const button = (within: string, label: string) => Array.from(document.body.querySelectorAll<HTMLButtonElement>(`${within} button`)).find(item => item.textContent === label)!
async function save() {
  const before = results.length
  await click(button('.rr-m-foot', 'Kaydet')); await click(button('[role="alertdialog"]', 'Kaydet'))
  await vi.waitFor(() => expect(results.length).toBeGreaterThan(before))
}
async function apply(operation: string, amount: string) {
  if (!document.body.querySelector('.rr-qe-apply')) throw new Error('nothing is selected')
  await click(document.body.querySelector<HTMLButtonElement>('button[aria-label^="Stok İşlemi"]')!)
  await click(Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.startsWith(operation))!)
  await type(document.body.querySelector<HTMLInputElement>('input[placeholder="Miktar"]')!, amount)
  await click(document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!)
}
const selectAll = async () => { await click(document.body.querySelector<HTMLInputElement>('.rr-pc-chip-all input')!); await vi.waitFor(() => expect(document.body.querySelector('.rr-qe-bar')).not.toBeNull()) }

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  writes = []; results.length = 0; lose = false; dead = false; refuse = 0; refuseResend = 0
  const single = async (path: string, init?: RequestInit) => {
    const id = path.split('/')[2]; const body = JSON.parse(String(init?.body)) as { onHand: number; expectedOnHand: number; relative?: boolean }
    writes.push({ id, onHand: body.onHand, expected: body.expectedOnHand })
    // As ManualStockSets.AlreadyThere: a count the stock holds is done, an amount only on the stock it was counted from.
    if (server[id] === body.onHand && !(body.relative && server[id] !== body.expectedOnHand)) return {} as never
    if (server[id] !== body.expectedOnHand) throw new ApiRequestError(`Stok başka bir işlemle değişti; güncel stok ${server[id]}.`, 409, 'STOCK_CHANGED')
    server[id] = body.onHand
    return {} as never
  }
  vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => {
    if (path !== bulkWritesPath) return single(path, init)
    if (dead) throw new TypeError('Failed to fetch')
    if (refuse) throw new ApiRequestError('Çok fazla istek gönderildi.', refuse, 'RATE_LIMITED')
    const answer = await answerBulkWrites(init, single)
    if (lose) throw new TypeError('Failed to fetch')
    if (refuseResend) throw Object.assign(new ApiRequestError('Çok fazla istek gönderildi.', refuseResend, 'RATE_LIMITED'), { resent: true })
    return answer as never
  })
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(() => { act(() => root.unmount()); container.remove() })

describe('quick edit stock against a stock that moves', () => {
  it('an added amount refused for an order in between is counted again from the new stock: 4 + 5 = 9, not 10', async () => {
    server = { S: 5, M: 7 }
    await show({ ...server }); await selectAll()
    await apply('Bu Kadar Ekle', '5')
    expect([box('S').value, box('M').value]).toEqual(['10', '12'])
    server.S = 4
    await save()
    expect(server).toEqual({ S: 4, M: 12 })
    expect(box('S').value).toBe('9')
    await save()
    expect(writes.at(-1)).toEqual({ id: 'S', onHand: 9, expected: 4 })
    expect(server).toEqual({ S: 9, M: 12 })
  })

  it('an amount taken off follows the stock too, and one below zero cannot be saved', async () => {
    server = { S: 5, M: 7 }
    await show({ ...server }); await selectAll()
    await apply('Bu Kadar Çıkar', '4')
    await show({ S: 4, M: 7 })
    expect(box('S').value).toBe('0')
    await show({ S: 3, M: 7 })
    expect(button('.rr-m-foot', 'Kaydet').disabled).toBe(true)
    expect(writes).toEqual([])
  })

  it('an amount whose answer was lost is never added twice', async () => {
    server = { S: 5, M: 7 }
    await show({ ...server }); await selectAll()
    await apply('Bu Kadar Ekle', '5')
    lose = true
    await save()
    lose = false
    expect(server).toEqual({ S: 10, M: 12 })
    if (!button('.rr-m-foot', 'Kaydet').disabled) await save()
    expect(server).toEqual({ S: 10, M: 12 })
    expect(document.body.querySelector('.rr-m-foot')!.textContent).not.toContain('kaydedilmedi')
  })

  it('an amount taken off is not taken as done when an order brought the stock to that very number: 5 - 1 - 1 = 3', async () => {
    server = { S: 5, M: 7 }
    await show({ ...server }); await selectAll()
    await apply('Bu Kadar Çıkar', '1')
    server.S = 4
    await save()
    expect(server).toEqual({ S: 4, M: 6 })
    expect(box('S').value).toBe('3')
    await save()
    expect(server).toEqual({ S: 3, M: 6 })
  })

  it('an amount that never arrived is asked for again once an order moved the stock, never put over it: not 10', async () => {
    server = { S: 5, M: 7 }
    await show({ ...server }); await selectAll()
    await apply('Bu Kadar Ekle', '5')
    dead = true
    await save()
    dead = false
    expect(server).toEqual({ S: 5, M: 7 })
    server.S = 4
    await save()
    expect(server).toEqual({ S: 4, M: 12 })
    expect(box('S').value).toBe('4')
    expect(results.at(-1)?.[1]).toContain('miktarı yeniden uygulayın')
    expect(button('.rr-m-foot', 'Kaydet')?.disabled ?? true).toBe(true)
    expect(writes.filter(write => write.id === 'S')).toHaveLength(1)
  })

  it('an amount taken off that never arrived is not taken as done when an order brought the stock to that very number', async () => {
    server = { S: 5, M: 7 }
    await show({ ...server }); await selectAll()
    await apply('Bu Kadar Çıkar', '1')
    dead = true
    await save()
    dead = false
    server.S = 4
    await save()
    expect(server).toEqual({ S: 4, M: 6 })
    expect(results.at(-1)?.[1]).toContain('miktarı yeniden uygulayın')
    expect(box('S').value).toBe('4')
    // M is saved and has lost its tick; S was not and keeps its own.
    expect([...document.body.querySelectorAll('.rr-pc-row.rr-on input[data-mr]')].map(input => input.getAttribute('aria-label'))).toEqual(['SKU-S stok'])
    await selectAll()
    await apply('Bu Kadar Çıkar', '1')
    expect(box('S').value).toBe('3')
  })

  it.each([401, 403, 429])('a request refused whole (%i) wrote nothing: the amount stays an amount', async status => {
    server = { S: 5, M: 7 }
    await show({ ...server }); await selectAll()
    await apply('Bu Kadar Ekle', '5')
    refuse = status
    await save()
    refuse = 0
    server.S = 4
    await show({ ...server })
    expect(box('S').value).toBe('9')
    await save()
    expect(server).toEqual({ S: 9, M: 12 })
  })

  it.each([401, 429])('a written amount whose resend was refused (%i) is not added twice: 5 + 5 stays 10, never 15', async status => {
    server = { S: 5, M: 7 }
    await show({ ...server }); await selectAll()
    await apply('Bu Kadar Ekle', '5')
    refuseResend = status
    await save()
    refuseResend = 0
    expect(server).toEqual({ S: 10, M: 12 })
    expect(box('S').value).toBe('10')
    if (!(button('.rr-m-foot', 'Kaydet')?.disabled ?? true)) await save()
    expect(server).toEqual({ S: 10, M: 12 })
  })

  it.each([['05', 5], ['1.000', 1000]] as const)('"%s" typed over the same stock is no change, and its draft leaves with Kaydet', async (text, stock) => {
    server = { S: stock, M: 7 }
    await show({ ...server })
    await type(box('S'), text)
    await save()
    expect(results.at(-1)?.[0]).toBe('Değişiklik Yok')
    expect(writes).toEqual([])
    expect(box('S').value).toBe(String(stock))
    expect(button('.rr-m-foot', 'Kaydet')?.disabled ?? true).toBe(true)
  })

  it('a count typed equal to what the old list showed is sent when the stock read since is another', async () => {
    server = { S: 3, M: 7 }
    await show({ S: 5, M: 7 })
    await show({ ...server })
    expect(box('S').value).toBe('3')
    await type(box('S'), '5')
    await save()
    expect(writes).toEqual([{ id: 'S', onHand: 5, expected: 3 }])
    expect(results.at(-1)?.[0]).toBe('Stok Kaydedildi')
  })

  it('a typed count that was refused is sent against the stock read since, once the person saves again', async () => {
    server = { S: 5, M: 7 }
    await show({ ...server })
    await type(box('S'), '10')
    server.S = 4
    await save()
    expect(server.S).toBe(4)
    expect(box('S').value).toBe('10')
    expect(results.at(-1)?.[0]).toBe('Hızlı Düzenleme Tamamlanamadı')
    await save()
    expect(writes).toEqual([{ id: 'S', onHand: 10, expected: 5 }, { id: 'S', onHand: 10, expected: 4 }])
  })
})
