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

// Several models in one window (owner report, 2 Jan 2027: 33 models, about 2.000 variants). The rows drawn are only those near the screen;
// what is applied and saved is every variant picked, drawn or not. After Kaydet the saved variants are no longer ticked.
const colours = ['Bej', 'Gri', 'Siyah', 'Yeşil']
const sizes = ['S', 'M', 'L', 'XL', '2XL']
const catalogue = (models: number, priceOf: (id: string) => number): Product[] => Array.from({ length: models }, (_, model) => colours.map(colour => testProduct({
  id: `m${model}-${colour}`, title: `Model ${model}`, modelCode: `M${model}`,
  variants: sizes.map(size => {
    const id = `m${model}-${colour}-${size}`
    return testVariant({ id, productId: `m${model}-${colour}`, sku: id, modelCode: `M${model}`, optionSignature: `Renk: ${colour} | Beden: ${size}`, options: { Renk: colour, Beden: size }, onHand: 4, currency: 'TRY', defaultListPrice: priceOf(id) + 100, defaultSalePrice: priceOf(id), platformStatuses: [] })
  })
}))).flat()

let container: HTMLDivElement
let root: Root
let prices: Map<string, number>
let writes: Array<{ id: string; sale: number }> = []
let refuse: ReadonlySet<string> = new Set()
const results: Array<[string, string]> = []
const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
const open = async (models: number) => {
  prices = new Map(catalogue(models, () => 500).flatMap(card => card.variants.map(variant => [variant.id, 500])))
  await show(models)
}
const paint = (models: number) => root.render(<QueryClientProvider client={client}><MemoryRouter>
    <ProductQuickEditModal mode="price" products={catalogue(models, id => prices.get(id)!)} onChanged={async () => { paint(models) }} onResult={(title, _message, kind) => { results.push([title, kind]) }} onClose={() => undefined} />
  </MemoryRouter></QueryClientProvider>)
const show = (models: number) => act(async () => { paint(models) })
const click = async (element: HTMLElement) => { await act(async () => { element.click() }) }
async function type(input: HTMLInputElement, value: string) {
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}
const all = <T extends HTMLElement>(selector: string) => Array.from(document.body.querySelectorAll<T>(selector))
const ticked = () => all('.rr-pc-row.rr-on')
const draftCount = () => all('.rr-pc-row .rr-mx-changed').length
const tick = (colour: string) => click(all<HTMLInputElement>(`.rr-pc-chips input[aria-label="${colour} rengindeki tüm varyantları seç"]`)[0])
const row = (id: string) => document.body.querySelector(`.rr-pc-tick[aria-label="${id.split('-').slice(1).join(' ')} varyantını seç"]`)!.closest('.rr-pc-row')!
async function apply(sale: string) {
  await vi.waitFor(() => expect(document.body.querySelector('.rr-qe-apply')).not.toBeNull())
  await type(document.body.querySelector<HTMLInputElement>('.rr-qe-bar input[aria-label^="Satış"]')!, sale)
  await click(document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!)
  await vi.waitFor(() => expect(document.body.querySelector('.rr-qe-applied')?.textContent).not.toBe(''))
}
const button = (within: string, label: RegExp) => all<HTMLButtonElement>(`${within} button`).find(item => label.test(item.textContent ?? ''))!
async function save() {
  const before = results.length
  await click(button('.rr-m-foot', /^Kaydet/)); await click(button('[role="alertdialog"]', /^Kaydet/))
  await vi.waitFor(() => expect(results.length).toBeGreaterThan(before))
}

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  writes = []; refuse = new Set(); results.length = 0
  const single = async (path: string, init?: RequestInit) => {
    const id = decodeURIComponent(path.match(/^\/variants\/(.+)\/default-prices$/)![1]); const { salePrice } = JSON.parse(String(init?.body)) as { salePrice: number }
    if (refuse.has(id)) throw new ApiRequestError('Fiyat reddedildi.', 422, 'PRICE_REFUSED')
    writes.push({ id, sale: salePrice }); prices.set(id, salePrice)
    return {}
  }
  vi.mocked(hubApi).mockImplementation((async (path: string, init?: RequestInit) => {
    if (path === bulkWritesPath) return answerBulkWrites(init, single)
    throw new Error(`Test API fixture does not handle ${path}`)
  }) as typeof hubApi)
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(async () => {
  await act(async () => { root.unmount() })
  container.remove()
  vi.unstubAllGlobals()
})

describe('quick edit of many models', () => {
  it('draws only the rows near the screen, and applies and saves every picked variant', async () => {
    vi.stubGlobal('IntersectionObserver', class { observe() {} unobserve() {} disconnect() {} })
    await open(10)
    const count = 10 * colours.length * sizes.length
    expect(all('[data-block]').length).toBeGreaterThan(10)
    expect(all('.rr-pc-row')).toHaveLength(12)
    // Two colours: half of the variants, none of them more than a few rows on screen.
    await tick('Gri'); await tick('Yeşil')
    await apply('450')
    await save()
    const asked = catalogue(10, () => 0).flatMap(card => card.variants).filter(variant => /Gri|Yeşil/.test(variant.id)).map(variant => variant.id)
    expect(asked).toHaveLength(count / 2)
    expect(writes.map(write => write.id).sort()).toEqual([...asked].sort())
    expect(new Set(writes.map(write => write.sale))).toEqual(new Set([450]))
    expect([...prices].filter(([id]) => !asked.includes(id)).every(([, price]) => price === 500)).toBe(true)
    expect(document.body.querySelector('.rr-qe-apply')).toBeNull()
    expect(all('.rr-pc-row')).toHaveLength(12)
  })

  it('draws a single model whole', async () => {
    vi.stubGlobal('IntersectionObserver', class { observe() {} unobserve() {} disconnect() {} })
    await open(6)
    expect(all('.rr-pc-row')).toHaveLength(120)
  })
})

describe('the ticks after Kaydet', () => {
  it('go from every saved variant, one that had the price already too', async () => {
    await open(1)
    prices.set('m0-Gri-L', 450); await show(1)
    await tick('Gri')
    await apply('450')
    expect(ticked()).toHaveLength(5)
    await save()
    expect(writes.map(write => write.id).sort()).toEqual(['m0-Gri-2XL', 'm0-Gri-M', 'm0-Gri-S', 'm0-Gri-XL'])
    expect(ticked()).toHaveLength(0)
    expect(all('.rr-pc-chips input:checked')).toHaveLength(0)
    // The next colour is ticked alone: nothing of the saved one comes back.
    await tick('Siyah')
    expect(ticked()).toHaveLength(5)
  })

  it('stay on a variant that was not saved, beside its draft', async () => {
    await open(1); await tick('Gri')
    await apply('450')
    refuse = new Set(['m0-Gri-M'])
    await save()
    expect(results.at(-1)).toEqual(['Hızlı Düzenleme Tamamlanamadı', 'error'])
    expect(ticked()).toEqual([row('m0-Gri-M')])
    expect(draftCount()).toBe(1)
  })

  it('stay on variants ticked since, whose value was not applied', async () => {
    await open(1); await tick('Gri')
    await apply('450')
    await click(row('m0-Siyah-S').querySelector<HTMLInputElement>('.rr-pc-tick')!)
    await save()
    expect(ticked()).toEqual([row('m0-Siyah-S')])
  })

  it('leave the colour ticked for the next values a colour: a size narrows it, and only those variants are written', async () => {
    await open(2); await tick('Gri')
    await apply('450')
    await tick('Siyah')
    await save()
    expect(ticked()).toHaveLength(10)
    await click(all<HTMLInputElement>('.rr-pc-chips input[aria-label="M bedenindeki tüm varyantları seç"]')[0])
    writes = []
    await apply('300')
    await save()
    expect(writes).toEqual([{ id: 'm0-Siyah-M', sale: 300 }, { id: 'm1-Siyah-M', sale: 300 }])
    expect(ticked()).toHaveLength(0)
  })

  it('stay on a variant whose draft was taken back before Kaydet', async () => {
    await open(1); await tick('Gri')
    await apply('450')
    const box = row('m0-Gri-M').querySelector<HTMLInputElement>('input.rr-mx-in')!
    await act(async () => { box.focus(); box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) })
    expect(draftCount()).toBe(4)
    await save()
    expect(writes.map(write => write.id)).not.toContain('m0-Gri-M')
    expect(ticked()).toEqual([row('m0-Gri-M')])
  })

  it('go from the variants already at the applied value too, unless they were unticked and ticked again for the next values', async () => {
    await open(1); await tick('Gri')
    await apply('500')
    await tick('Gri'); await tick('Siyah')
    await apply('450')
    await tick('Gri')
    await save()
    expect(ticked()).toEqual(['S', 'M', 'L', 'XL', '2XL'].map(size => row(`m0-Gri-${size}`)))
  })

  it('stay when nothing was saved: Uygula alone, and Vazgeç', async () => {
    await open(1); await tick('Gri')
    await apply('450')
    expect(ticked()).toHaveLength(5)
    await click(button('.rr-m-foot', /^Vazgeç$/))
    expect(draftCount()).toBe(0)
    expect(ticked()).toHaveLength(5)
    // The values taken back are not done with: a save of another cell leaves their ticks.
    await type(row('m0-Bej-S').querySelector<HTMLInputElement>('input.rr-mx-in')!, '480')
    await save()
    expect(ticked()).toHaveLength(5)
  })
})
