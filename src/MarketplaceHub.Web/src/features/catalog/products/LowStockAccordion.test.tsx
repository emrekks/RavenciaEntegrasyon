import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { Product } from '../shared'
import { LowStockDetailsModal } from './LowStockDetailsModal'
import { settleWhileBusy } from '../../../test/render'

let busyClient: QueryClient | null = null

const card = (id: string, model: string) => ({
  id, title: `Örnek Ürün ${model}`, description: '', brandId: 'b1', categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-11-01T00:00:00Z', version: 1,
  variants: [
    {
      id: `${id}-v1`,
      sku: `${model}-S`,
      modelCode: model,
      optionSignature: 'Renk:Siyah|Beden:S',
      status: 'ACTIVE',
      version: 1,
      onHand: 0,
      available: 0,
      salePrice: 450,
      currency: 'TRY',
      mediaUrls: [],
      options: { Renk: 'Siyah', Beden: 'S' },
      productId: id
    }
  ],
  primaryImageUrl: null, familyImageUrl: null, totalStock: 0, startingPrice: 450, currency: 'TRY', modelCode: model, activePlatforms: [], platformStatuses: [], categoryPath: 'Bluz', hasCustomMediaOrder: false
}) as unknown as Product

let container: HTMLDivElement
let root: Root
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  Element.prototype.scrollIntoView = vi.fn()
  container = document.createElement('div')
  document.body.append(container)
})
afterEach(() => { act(() => root?.unmount()); container.remove() })

const cards = () => [...document.querySelectorAll<HTMLElement>('.rr-lowgrid > .rr-lowf')]
const head = (index: number) => cards()[index].querySelector<HTMLButtonElement>('.rr-lowf-t')!
const settle = () => settleWhileBusy(busyClient, 1, 10)

describe('Düşük Stok model cards are an accordion', () => {
  it('one click opens only that model (full row), another click swaps it, the same click closes it', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(['products', 'low-stock-details'], { items: [card('a', 'AAA001'), card('b', 'BBB002'), card('c', 'CCC003')] })
    busyClient = client
    root = createRoot(container)
    await act(async () => {
      root.render(<QueryClientProvider client={
        client
      }>
        <MemoryRouter><LowStockDetailsModal onClose={() => {}} onImageClick={() => {}} /></MemoryRouter>
      </QueryClientProvider>)
    })
    expect(cards()).toHaveLength(3)
    expect(document.querySelector('.rr-pair-left, .rr-pair-right, .rr-row-hot')).toBeNull()
    expect(head(0).title).toBe('')

    act(() => head(0).click())
    await settle()
    expect(cards().map(item => item.classList.contains('rr-lowf-full'))).toEqual([true, false, false])
    expect(head(0).getAttribute('aria-expanded')).toBe('true')
    expect(head(1).getAttribute('aria-expanded')).toBe('false')

    act(() => head(1).click())
    await settle()
    expect(cards().map(item => item.classList.contains('rr-lowf-full'))).toEqual([false, true, false])

    act(() => head(1).click())
    await settle()
    expect(cards().some(item => item.classList.contains('rr-lowf-full'))).toBe(false)
  })

  it('the pressed model stays where it is on screen, as far as the list scrolls', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(['products', 'low-stock-details'], { items: [card('a', 'AAA001'), card('b', 'BBB002'), card('c', 'CCC003')] })
    busyClient = client
    root = createRoot(container)
    await act(async () => {
      root.render(<QueryClientProvider client={client}>
        <MemoryRouter><LowStockDetailsModal onClose={() => {}} onImageClick={() => {}} /></MemoryRouter>
      </QueryClientProvider>)
    })
    // jsdom lays nothing out: a head stands 50 px under the one before it, an open model above adds 300 px, and the body scrolls from 0.
    const body = document.querySelector<HTMLElement>('.rr-m-body')!
    let scrolled = 0
    Object.defineProperty(body, 'scrollTop', { configurable: true, get: () => scrolled, set: (value: number) => { scrolled = Math.max(0, value) } })
    const spy = vi.spyOn(Element.prototype, 'getBoundingClientRect').mockImplementation(function (this: Element) {
      const index = cards().indexOf(this.parentElement as HTMLElement)
      const top = index < 0 ? 0 : 100 + index * 50 + (cards().slice(0, index).some(item => item.classList.contains('rr-open')) ? 300 : 0) - scrolled
      return { top, bottom: index < 0 ? 900 : top + 40 } as DOMRect
    })
    const top = (index: number) => cards()[index].querySelector('.rr-lowf-h')!.getBoundingClientRect().top
    const press = async (index: number) => { const before = top(index); act(() => head(index).click()); await settle(); return [before, top(index)] }
    try {
      await press(0)
      scrolled = 400
      // The open model above closes and the pressed one is pulled up by 300 px: the body scrolls back by as much.
      expect(await press(2)).toEqual([100, 100])
      expect(scrolled).toBe(100)
      scrolled = 0
      await press(0)
      // Nothing to scroll back at the list's start: the head moves up with the list and no room is kept for it.
      expect(await press(2)).toEqual([500, 200])
      expect(document.querySelector('.rr-lowgrid')!.getAttribute('style')).toBeNull()
      expect(await press(2)).toEqual([200, 200])
      expect(Element.prototype.scrollIntoView).not.toHaveBeenCalled()
    } finally {
      spy.mockRestore()
    }
  })

  it('an open model closes when the search changes', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(['products', 'low-stock-details'], { items: [card('a', 'AAA001'), card('b', 'BBB002')] })
    busyClient = client
    root = createRoot(container)
    await act(async () => {
      root.render(<QueryClientProvider client={
        client
      }>
        <MemoryRouter><LowStockDetailsModal onClose={() => {}} onImageClick={() => {}} /></MemoryRouter>
      </QueryClientProvider>)
    })
    act(() => head(0).click())
    await settle()
    expect(cards()[0].classList.contains('rr-lowf-full')).toBe(true)
    const input = document.querySelector<HTMLInputElement>('input[aria-label="Stok eksiklerinde ara"]')!
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, 'AAA')
      input.dispatchEvent(new Event('input', { bubbles: true }))
    })
    await settle()
    expect(document.querySelector('.rr-lowf-full')).toBeNull()
  })
  it('each colour row shows its own picture, or the neutral no-photo mark, never the model or another colour image', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    busyClient = client
    root = createRoot(container)
    const withImage = { ...card('a', 'AAA001'), primaryImageUrl: 'https://cdn.example.com/siyah.jpg' } as Product
    const without = { ...card('b', 'AAA001'), primaryImageUrl: null } as Product
    client.setQueryData(['products', 'low-stock-details'], { items: [withImage, without] })
    await act(async () => {
      root.render(<QueryClientProvider client={client}><MemoryRouter><LowStockDetailsModal onClose={() => {}} onImageClick={() => {}} /></MemoryRouter></QueryClientProvider>)
    })
    act(() => head(0).click())
    await settle()
    const rows = [...document.querySelectorAll<HTMLElement>('.rr-lowc > .rr-lowc-h')]
    expect(rows).toHaveLength(2)
    const pictures = rows.map(row => (row.parentElement!.querySelector<HTMLImageElement>(':scope > .rr-thumb img') ?? row.querySelector<HTMLImageElement>('.rr-thumb img')))
    expect(pictures.filter(Boolean)).toHaveLength(1)
    const own = pictures.find(Boolean)!
    expect(own.getAttribute('src')).toContain('siyah.jpg')
    expect(own.getAttribute('alt')).toBe('')
    expect(own.getAttribute('loading')).toBe('lazy')
    expect(own.getAttribute('decoding')).toBe('async')
    expect(own.getAttribute('width')).toBeTruthy()
    expect(own.getAttribute('height')).toBeTruthy()
    const bare = rows[pictures.indexOf(null)]
    expect(bare.querySelector('.rr-thumb .rr-thumb-none')).not.toBeNull()
  })
  it('a press on a colour thumbnail enlarges that colour image and does not toggle the row; the row press toggles and enlarges nothing; no photo is not pressable', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    busyClient = client
    root = createRoot(container)
    const opened: Array<[string, string, string | undefined, string | undefined]> = []
    const withImage = { ...card('a', 'AAA001'), primaryImageUrl: 'https://cdn.example.com/siyah.jpg' } as Product
    const without = { ...card('b', 'AAA001'), primaryImageUrl: null } as Product
    client.setQueryData(['products', 'low-stock-details'], { items: [withImage, without] })
    await act(async () => {
      root.render(<QueryClientProvider client={
        client
      }>
        <MemoryRouter><LowStockDetailsModal onClose={() => {}} onImageClick={(url, title, code, colour) => opened.push([url, title, code, colour])} /></MemoryRouter>
      </QueryClientProvider>)
    })
    act(() => head(0).click())
    await settle()
    const colours = [...document.querySelectorAll<HTMLElement>('.rr-lowc')]
    const press = colours.map(colour => colour.querySelector<HTMLButtonElement>(':scope > button.rr-thumb'))
    expect(press.filter(Boolean)).toHaveLength(1)
    expect(colours.every(colour => colour.querySelector('.rr-lowc-h button') === null)).toBe(true)
    const index = press.findIndex(Boolean)
    const toggle = (i: number) => colours[i].querySelector<HTMLButtonElement>('.rr-lowc-h')!
    act(() => press[index]!.click())
    expect(opened).toEqual([['https://cdn.example.com/siyah.jpg', withImage.title, 'AAA001', 'Siyah']])
    expect(toggle(index).getAttribute('aria-expanded')).toBe('false')
    act(() => toggle(index).click())
    await settle()
    expect(toggle(index).getAttribute('aria-expanded')).toBe('true')
    expect(opened).toHaveLength(1)
    const other = 1 - index
    expect(colours[other].querySelector('button.rr-thumb')).toBeNull()
  })
})

// L43-11: the search and the category of one list stayed on the other, which then looked empty.
it('starts the other list without the search and the category of this one', async () => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['products', 'low-stock-details'], { items: [card('a', 'AAA001')] })
  client.setQueryData(['products', 'sold-out-variant-details'], { items: [card('d', 'DDD004')] })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><LowStockDetailsModal onClose={() => {}} onImageClick={() => {}} /></MemoryRouter></QueryClientProvider>) })
  const search = () => document.querySelector<HTMLInputElement>('input[aria-label="Stok eksiklerinde ara"]')!
  await act(async () => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(search(), 'aaa'); search().dispatchEvent(new Event('input', { bubbles: true })) })
  expect(cards()).toHaveLength(1)
  await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('[role="tab"]')].find(tab => tab.textContent?.includes('Tükenen Varyantlar'))!.click() })
  expect(search().value).toBe('')
  expect(cards()).toHaveLength(1)
})
