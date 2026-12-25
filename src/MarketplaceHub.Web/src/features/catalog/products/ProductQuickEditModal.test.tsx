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
import type { Product, Variant } from '../shared'
import { testProduct, testVariant, testVariantPlatformStatus } from '../../../test/product'
import { answerBulkWrites, bulkWritesPath } from '../../../test/bulk-writes'
import { until } from '../../../test/render'

function variant(id: string, color: string, size: string): Variant {
  return testVariant({ id, sku: `SKU-${id}`, modelCode: 'M1', optionSignature: `Renk:${color}|Beden:${size}`, onHand: 3, available: 3, inventoryVersion: 1, currency: 'TRY', options: { Renk: color, Beden: size } })
}

const product: Product = testProduct({
  id: 'p1', title: 'Gömlek', updatedAt: '2026-11-01T00:00:00Z',
  variants: [variant('b-s', 'Bej', 'S'), variant('b-xl', 'Bej', 'XL'), variant('s-s', 'Siyah', 'S'), variant('s-xl', 'Siyah', 'XL')],
  totalStock: 12, modelCode: 'M1', activePlatforms: []
})

let container: HTMLDivElement
let root: Root
const errors: unknown[] = []
const onError = (event: ErrorEvent) => { errors.push(event.error); event.preventDefault() }

async function render(products: Product[] = [product]) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  root = createRoot(container, { onUncaughtError: error => { errors.push(error) } })
  await act(async () => {
    root.render(<QueryClientProvider client={client}><MemoryRouter><ProductQuickEditModal mode="stock" products={products} connections={[]} onChanged={async () => undefined} onClose={() => undefined} /></MemoryRouter></QueryClientProvider>)
  })
}

// The tick in a card's head, and the pill of the same colour in the line of pills above the cards (both named by the colour).
const groupBox = (color: string) => document.body.querySelector<HTMLInputElement>(`.rr-pc-card input[aria-label="${color} rengindeki tüm varyantları seç"]`)!
const colorPill = (color: string) => document.body.querySelector<HTMLInputElement>(`.rr-pc-chips-color input[aria-label="${color} rengindeki tüm varyantları seç"]`)!
const stateOf = (box: HTMLInputElement) => box.checked ? 'on' : box.indeterminate ? 'mixed' : 'off'
// What the floating bar says about the selection ("2 Seçili" and what they are), or the note shown when a colour and a size meet nowhere.
const note = () => document.body.querySelector('.rr-qe-bar:not(.is-idle) .rr-qe-scope, .rr-qe-none')?.textContent ?? ''
const bar = () => document.body.querySelector('.rr-qe-bar:not(.is-idle)')
// Design F: the value boxes and Uygula are in the floating bar, shown while something is selected; "Tümü" selects every variant.
const selectAllVariants = () => click(document.body.querySelector<HTMLInputElement>('.rr-pc-chip-all input')!)
// The bar is a chunk of its own, loaded on the first selection: a click that selects something waits for it.
async function click(element: HTMLElement) {
  await act(async () => { element.click() })
  await until(() => !document.body.querySelector('.rr-pc-row.rr-on') || document.body.querySelector('.rr-qe-bar, .rr-qe-none'), 'the floating bar')
}
const valueTrigger = () => document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!
const valueOptions = () => Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]'))
// Opens the "Düzenlenen Değer" list and picks a row: 'Stok', or a marketplace group and the row under it ('Satış' / 'Liste' / none for a single row).
async function pickValue(group: string, row?: string) {
  await act(async () => { valueTrigger().click() })
  const children = Array.from(document.body.querySelectorAll<HTMLElement>('.pm-pop > *'))
  const at = children.findIndex(item => item.textContent?.startsWith(group))
  // Stok is an option of its own; a marketplace is a heading, its rows follow it.
  const target = children[at].getAttribute('role') === 'option' ? children[at] : row === undefined ? children[at + 1] : children.slice(at + 1).find(item => item.getAttribute('role') === 'option' && item.textContent?.startsWith(row))
  await act(async () => { target!.click() })
}

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  errors.length = 0
  window.addEventListener('error', onError)
  container = document.createElement('div')
  document.body.append(container)
})

afterEach(() => {
  act(() => root?.unmount())
  window.removeEventListener('error', onError)
  container.remove()
})

describe('ProductQuickEditModal variant barcodes', () => {
  // The barcode is what marketplaces match on: it is on screen under every variant, not only in the box's tooltip.
  it('shows each variant barcode whole under its cell, and Barkod Yok when it has none', async () => {
    const withCodes: Product = { ...product, variants: product.variants.map((item, index) => ({ ...item, barcode: index === 3 ? null : `86900000000${index}` })) }
    await render([withCodes])
    const lines = Array.from(document.body.querySelectorAll('.rr-pc-row .rr-pc-bc')).map(line => line.textContent)
    expect(lines).toEqual(['869000000000', '869000000001', '869000000002', 'Barkod Yok'])
    expect(document.body.querySelector('.rr-pc-head .rr-pc-bc')).toBeNull()
  })
})

describe('ProductQuickEditModal variant selection', () => {
  // The group checkbox read event.currentTarget inside the state updater; React has cleared it by then whenever the
  // update is not computed eagerly (any click after the first), and the modal crashed.
  it('ticks and unticks a colour group on every click without an error', async () => {
    await render()
    for (let round = 0; round < 3; round++) {
      await click(groupBox('Bej'))
      expect(groupBox('Bej').checked).toBe(true)
      expect(note()).toContain('2 Seçili')
      await click(groupBox('Siyah'))
      expect(note()).toContain('4 Seçili')
      await click(groupBox('Bej'))
      expect(groupBox('Bej').checked).toBe(false)
      await click(groupBox('Siyah'))
      expect(bar()).toBeNull()
    }
    expect(errors).toEqual([])
  })

  it('ticks a size in every colour, a single variant and all of them; a half-ticked row shows the mixed state', async () => {
    await render()
    const columnBox = (size: string) => document.body.querySelector<HTMLInputElement>(`input[aria-label="${size} bedenindeki tüm varyantları seç"]`)!
    const cellBox = (sku: string) => document.body.querySelector<HTMLInputElement>(`input[aria-label="${sku} varyantını seç"]`)!
    const corner = document.body.querySelector<HTMLInputElement>('.rr-pc-chips:not(.rr-pc-chips-color) .rr-pc-chip-all input')!
    await click(columnBox('XL'))
    expect(note()).toContain('2 Seçili')
    expect(groupBox('Bej').indeterminate).toBe(true)
    expect(groupBox('Bej').checked).toBe(false)
    await click(cellBox('Bej S'))
    expect(groupBox('Bej').checked).toBe(true)
    expect(note()).toContain('3 Seçili')
    await click(corner)
    expect(note()).toContain('4 Seçili')
    expect(corner.checked).toBe(true)
    await click(corner)
    expect(bar()).toBeNull()
    expect(Array.from(document.body.querySelectorAll<HTMLButtonElement>('button[type="submit"]:not(.rr-qe-bar button)')).map(button => button.textContent)).toEqual([])
    expect(errors).toEqual([])
  })

  // Owner, 16 Dec 2026: "Renkleri seçtim, sonra L'yi seçtim: o renklerin sadece L'sini almak istiyorum" (it took every size of them and every L).
  it('a colour and a size ticked together take only where they meet, in either order; the boxes show what was ticked', async () => {
    await render()
    const columnBox = (size: string) => document.body.querySelector<HTMLInputElement>(`input[aria-label="${size} bedenindeki tüm varyantları seç"]`)!
    const ticked = () => Array.from(document.body.querySelectorAll<HTMLInputElement>('.rr-pc-row.rr-on input[type="checkbox"]')).map(item => item.getAttribute('aria-label'))
    const boxes = () => [groupBox('Bej'), groupBox('Siyah'), columnBox('S'), columnBox('XL')].map(item => item.checked ? 'on' : item.indeterminate ? 'mixed' : 'off')
    await click(groupBox('Bej'))
    expect(boxes()).toEqual(['on', 'off', 'mixed', 'mixed'])
    await click(columnBox('S'))
    expect(ticked()).toEqual(['Bej S varyantını seç'])
    expect(bar()).toBeNull()
    expect(boxes()).toEqual(['mixed', 'off', 'on', 'off'])
    await click(columnBox('XL'))
    expect(ticked()).toEqual(['Bej S varyantını seç', 'Bej XL varyantını seç'])
    await click(columnBox('S'))
    expect(ticked()).toEqual(['Bej XL varyantını seç'])
    await click(columnBox('XL'))
    expect(note()).toContain('2 Seçili')
    await click(groupBox('Bej'))
    // The size first.
    await click(columnBox('XL'))
    await click(groupBox('Siyah'))
    expect(ticked()).toEqual(['Siyah XL varyantını seç'])
    expect(errors).toEqual([])
  })

  it('a ticked colour without the ticked size leaves nothing to apply to: not every variant, and Uygula is off', async () => {
    await render([{ ...product, variants: product.variants.filter(item => item.id !== 's-xl') }])
    const applyButton = () => document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!
    // An amount is typed first, so only the empty selection can switch Uygula off.
    await click(groupBox('Bej'))
    const amount = document.body.querySelector<HTMLInputElement>('.rr-qe-applyrow input.rr-in')!
    await act(async () => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(amount, '3'); amount.dispatchEvent(new Event('input', { bubbles: true })) })
    expect(applyButton().disabled).toBe(false)
    await click(groupBox('Bej'))
    await click(groupBox('Siyah'))
    await click(document.body.querySelector<HTMLInputElement>('input[aria-label="XL bedenindeki tüm varyantları seç"]')!)
    expect(document.body.querySelectorAll('.rr-pc-row.rr-on')).toHaveLength(0)
    expect(note()).toBe('Seçilen renklerde bu beden yok')
    expect(applyButton().disabled).toBe(true)
    expect(applyButton().closest('.rr-qe-bar')?.hasAttribute('inert')).toBe(true)
  })

  // Owner, 17 Dec 2026 (design F): the value step is a floating bar that exists only while variants are selected.
  it('shows the floating bar only while something is selected: count, what it is, İşlem boxes, Uygula and Seçimi Temizle', async () => {
    await render()
    expect(bar()).toBeNull()
    expect(document.body.textContent).not.toContain('Değeri Düzenle')
    await click(groupBox('Bej'))
    expect(bar()!.querySelector('.rr-qe-scope b')?.textContent).toBe('2 Seçili')
    expect(bar()!.querySelector('.rr-qe-scope small')?.textContent).toBe('Bej, 2 varyant')
    expect(bar()!.querySelector('button.rr-qe-apply')?.textContent).toBe('Uygula')
    expect(bar()!.querySelector('button[aria-label="Seçimi Temizle"]')).not.toBeNull()
    await click(groupBox('Siyah'))
    expect(bar()!.querySelector('.rr-qe-scope small')?.textContent).toBe('2 renk, 4 varyant')
    await click(bar()!.querySelector<HTMLButtonElement>('button[aria-label="Seçimi Temizle"]')!)
    expect(document.body.querySelectorAll('.rr-pc-row.rr-on')).toHaveLength(0)
    expect(groupBox('Bej').checked).toBe(false)
    await until(() => !bar(), 'the floating bar to close')
  })

  it('"Tümü" is the command chip that selects every variant', async () => {
    await render()
    const all = document.body.querySelector<HTMLElement>('.rr-pc-chip-all')!
    expect(all.textContent).toBe('Tümü')
    expect(all.querySelector('svg')).not.toBeNull()
    await selectAllVariants()
    expect(note()).toContain('4 Seçili')
    expect(document.body.querySelectorAll('.rr-pc-row.rr-on')).toHaveLength(4)
  })

  it('shows the product picture left of the head and enlarges it on a press; without a picture there is no box', async () => {
    await render()
    expect(document.body.querySelector('.rr-qe-thumb')).toBeNull()
    await act(async () => root.unmount())
    await render([{ ...product, primaryImageUrl: 'https://img.test/a.jpg' }])
    // The picture is 2:3 and the head low (owner, 25 Dec 2026).
    const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: string, encoding: 'utf8'): string }
    const css = fs.readFileSync('src/features/catalog/products/quick-edit-matrix.css', 'utf8')
    expect(css).toMatch(/\.rr-qe-thumb \{ flex: none; width: 32px; height: 48px;/)
    expect(css).toMatch(/\.rr-qe-modal \.rr-m-head \{ align-items: center; padding: 8px 16px; \}/)
    const thumb = document.body.querySelector<HTMLButtonElement>('.rr-qe-thumb')!
    expect(thumb.getAttribute('aria-label')).toBe('Ürün görselini büyüt')
    expect(thumb.querySelector('img')?.getAttribute('src')).toBe('https://img.test/a.jpg')
    expect(document.body.querySelector('.rr-m-head h2')?.textContent).toBe('Gömlek')
    await click(thumb)
    expect(document.body.querySelectorAll('.rr-m-head').length).toBeGreaterThan(1)
  })

  it('Uygula says in the window what it did, in a polite live line', async () => {
    await render()
    await click(groupBox('Bej'))
    await click(document.body.querySelector<HTMLButtonElement>('button[aria-label^="Stok İşlemi"]')!)
    await click(Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="option"]')).find(option => option.textContent === 'Bu Kadar Ekle (+)')!)
    const amount = document.body.querySelector<HTMLInputElement>('input[placeholder="Miktar"]')!
    await act(async () => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(amount, '3'); amount.dispatchEvent(new Event('input', { bubbles: true })) })
    await click(document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!)
    const line = document.body.querySelector('.rr-qe-applied')!
    expect(line.getAttribute('aria-live')).toBe('polite')
    expect(line.textContent).toBe('Bej: 2 varyanta +3 adet eklendi.Kaydet’e basınca kaydedilir.')
  })

  it('says above the cards how to select and what to type', async () => {
    await render()
    expect(document.body.querySelector('.rr-lead')?.textContent).toBe('Satıra basarak seçin, stoğu kutuya yazın.')
  })

  it('draws one card per colour with a row for each size in size order, a box on each row', async () => {
    await render()
    expect(Array.from(document.body.querySelectorAll('.rr-pc-card .rr-pc-color b')).map(item => item.textContent)).toEqual(['Bej', 'Siyah'])
    const sizesOf = (color: string) => Array.from(groupBox(color).closest('.rr-pc-card')!.querySelectorAll('.rr-pc-size b')).map(item => item.textContent)
    expect(sizesOf('Bej')).toEqual(['S', 'XL'])
    expect(sizesOf('Siyah')).toEqual(['S', 'XL'])
    expect(document.body.querySelectorAll('.rr-pc-row input.rr-mx-in')).toHaveLength(4)
    expect(Array.from(groupBox('Bej').closest('.rr-pc-card')!.querySelectorAll('.rr-pc-col')).map(item => item.textContent)).toEqual(['Stok'])
    // No table and no matrix: the card is a group named by its colour.
    expect(document.body.querySelector('table.rr-mx, th.rr-mx-size, .rr-vgroup, .rr-vg-t, .rr-qtable, .rr-cr')).toBeNull()
    expect(groupBox('Bej').closest('[role="group"]')?.getAttribute('aria-label')).toBe('Bej')
    expect(groupBox('Bej').classList.contains('rr-pc-tick')).toBe(true)
    // The row is the tick's label: a press anywhere on it (but on a box) ticks the variant.
    const tick = document.body.querySelector('.rr-pc-row .rr-pc-tick')!
    expect(tick.closest('label.rr-pc-row')).not.toBeNull()
  })

  it('draws no row at all for a size a colour does not have', async () => {
    const missing: Product = { ...product, variants: product.variants.filter(item => item.id !== 's-xl') }
    await render([missing])
    expect(groupBox('Siyah').closest('.rr-pc-card')!.querySelectorAll('.rr-pc-row')).toHaveLength(1)
    expect(groupBox('Bej').closest('.rr-pc-card')!.querySelectorAll('.rr-pc-row')).toHaveLength(2)
    expect(document.body.querySelectorAll('.rr-pc-row input.rr-mx-in')).toHaveLength(3)
  })

  it('two lines of pills under the picker: Tümü and one pill per colour above, one pill per size below', async () => {
    await render()
    const lines = Array.from(document.body.querySelectorAll('.rr-pc-pills .rr-pc-chips')).map(line => Array.from(line.querySelectorAll('.rr-pc-chip')).map(item => item.textContent))
    expect(lines).toEqual([['Tümü', 'Bej', 'Siyah'], ['Tümü', 'S', 'XL']])
    expect(document.body.querySelectorAll('.rr-pc-chips .rr-pc-chip input[type="checkbox"]')).toHaveLength(6)
  })

  it('a model with one colour has one line of pills, Tümü among the sizes', async () => {
    await render([{ ...product, variants: product.variants.filter(item => item.options?.Renk === 'Bej') }])
    expect(document.body.querySelector('.rr-pc-chips-color')).toBeNull()
    expect(Array.from(document.body.querySelectorAll('.rr-pc-chips .rr-pc-chip')).map(item => item.textContent)).toEqual(['Tümü', 'S', 'XL'])
  })

  it('each line has its own Tümü: colours, sizes, both, with one colour, and clearing', async () => {
    await render()
    const all = (axis: 'color' | 'size') => document.body.querySelector<HTMLInputElement>(`.rr-pc-chips${axis === 'color' ? '.rr-pc-chips-color' : ':not(.rr-pc-chips-color)'} .rr-pc-chip-all input`)!
    const rows = () => document.body.querySelectorAll('.rr-pc-row.rr-on').length
    await click(all('color'))
    expect(rows()).toBe(4); expect(stateOf(all('color'))).toBe('on'); expect(stateOf(all('size'))).toBe('off')
    await click(all('color'))
    expect(rows()).toBe(0)
    await click(all('size'))
    expect(rows()).toBe(4); expect(stateOf(all('size'))).toBe('on')
    await click(all('color'))
    expect(rows()).toBe(4); expect(stateOf(all('color'))).toBe('on')
    await click(all('size'))
    expect(rows()).toBe(4); expect(stateOf(all('size'))).toBe('off')
    await click(all('color'))
    await click(colorPill('Bej'))
    expect(stateOf(all('color'))).toBe('mixed')
    await click(all('size'))
    expect(rows()).toBe(2); expect(stateOf(all('size'))).toBe('on')
    await click(all('size'))
    expect(rows()).toBe(2)
  })

  it('a colour card head shows the dash while only some of its variants are selected, and is checked only when all are', async () => {
    await render()
    await click(colorPill('Bej'))
    await click(document.body.querySelector<HTMLInputElement>('.rr-pc-chips:not(.rr-pc-chips-color) input[aria-label="XL bedenindeki tüm varyantları seç"]')!)
    expect(stateOf(groupBox('Bej'))).toBe('mixed')
    expect(stateOf(colorPill('Bej'))).toBe('on')
    await click(document.body.querySelector<HTMLInputElement>('.rr-pc-chips:not(.rr-pc-chips-color) input[aria-label="XL bedenindeki tüm varyantları seç"]')!)
    expect(stateOf(groupBox('Bej'))).toBe('on')
  })

  it('the apply row holds its place in the footer at 0, 1 and 3 selected, so the window never changes size; only two or more make it live', async () => {
    await render()
    const rows = () => document.body.querySelectorAll('.rr-m-foot .rr-qe-bar')
    const ticks = () => document.body.querySelectorAll<HTMLInputElement>('.rr-pc-row input.rr-pc-tick')
    const shape = () => `${rows().length}:${rows()[0]?.querySelectorAll('button').length}`
    const idle = () => rows()[0]?.classList.contains('is-idle')
    const before = shape()
    expect(idle()).toBe(true)
    await click(ticks()[0])
    expect(shape()).toBe(before); expect(idle()).toBe(true)
    await click(ticks()[1]); await click(ticks()[2])
    expect(shape()).toBe(before); expect(idle()).toBe(false)
  })

  it('the apply row appears in the window footer from two selected variants on, and one selected shows none', async () => {
    await render()
    await click(document.body.querySelector<HTMLInputElement>('.rr-pc-row input.rr-pc-tick')!)
    expect(bar()).toBeNull()
    await click(document.body.querySelectorAll<HTMLInputElement>('.rr-pc-row input.rr-pc-tick')[1])
    expect(document.body.querySelector('.rr-m-foot .rr-qe-bar')).not.toBeNull()
    expect(document.body.querySelector('.rr-qe-hide, .rr-qe-pill')).toBeNull()
    await click(document.body.querySelector<HTMLInputElement>('.rr-pc-row input.rr-pc-tick')!)
    expect(bar()).toBeNull()
  })

  it('a colour pill is the tick in that colour\'s card head: same state, same result, half ticked and all', async () => {
    await render()
    expect(['Bej', 'Siyah'].map(color => [stateOf(colorPill(color)), stateOf(groupBox(color))])).toEqual([['off', 'off'], ['off', 'off']])
    await click(colorPill('Bej'))
    expect(stateOf(groupBox('Bej'))).toBe('on')
    expect(document.body.querySelectorAll('.rr-pc-row.rr-on')).toHaveLength(2)
    // One variant of Siyah by hand: the pill and the head tick are half ticked together.
    await click(document.body.querySelectorAll<HTMLInputElement>('.rr-pc-card')[1].querySelector('.rr-pc-row input.rr-pc-tick')!)
    expect([stateOf(colorPill('Siyah')), stateOf(groupBox('Siyah'))]).toEqual(['mixed', 'mixed'])
    await click(groupBox('Siyah'))
    expect([stateOf(colorPill('Siyah')), stateOf(groupBox('Siyah'))]).toEqual(['on', 'on'])
    await click(colorPill('Bej'))
    expect([stateOf(colorPill('Bej')), stateOf(groupBox('Bej'))]).toEqual(['off', 'off'])
  })

  it('a colour pill and a size pill together take only where they meet, and a ticked head shows on the pill', async () => {
    await render()
    const sizePill = (size: string) => document.body.querySelector<HTMLInputElement>(`.rr-pc-chips:not(.rr-pc-chips-color) input[aria-label="${size} bedenindeki tüm varyantları seç"]`)!
    await click(colorPill('Siyah'))
    await click(sizePill('XL'))
    expect(Array.from(document.body.querySelectorAll('.rr-pc-row.rr-on input[type="checkbox"]')).map(item => item.getAttribute('aria-label'))).toEqual(['Siyah XL varyantını seç'])
    await click(groupBox('Bej'))
    expect(stateOf(colorPill('Bej'))).toBe('on')
    expect(Array.from(document.body.querySelectorAll('.rr-pc-row.rr-on input[type="checkbox"]')).map(item => item.getAttribute('aria-label'))).toEqual(['Bej XL varyantını seç', 'Siyah XL varyantını seç'])
    expect(errors).toEqual([])
  })

  it('a draft typed in a box stays when a colour pill is ticked or unticked', async () => {
    await render()
    const box = () => document.body.querySelector<HTMLInputElement>('.rr-pc-row input.rr-mx-in')!
    await act(async () => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(box(), '77'); box().dispatchEvent(new Event('input', { bubbles: true })) })
    expect(box().value).toBe('77')
    await click(colorPill('Siyah'))
    await click(colorPill('Siyah'))
    expect(box().value).toBe('77')
  })

  it('a row ticks its variant and turns purple', async () => {
    await render()
    const row = document.body.querySelector('.rr-pc-row')!
    expect(row.classList.contains('rr-on')).toBe(false)
    await click(row.querySelector<HTMLInputElement>('.rr-pc-row input.rr-pc-tick')!)
    expect(row.classList.contains('rr-on')).toBe(true)
    expect(bar()).toBeNull()
    await click(document.body.querySelectorAll<HTMLInputElement>('.rr-pc-row input.rr-pc-tick')[1])
    expect(note()).toContain('2 Seçili')
  })

  it('moves down the sizes with Down, Up and Enter, over the next colour, and stays at the ends', async () => {
    await render()
    const box = (sku: string) => document.body.querySelector<HTMLInputElement>(`input[aria-label="${sku} stok"]`)!
    const press = async (element: HTMLElement, key: string) => { await act(async () => { element.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true })) }) }
    box('SKU-b-s').focus()
    await press(box('SKU-b-s'), 'ArrowDown')
    expect(document.activeElement).toBe(box('SKU-b-xl'))
    await press(box('SKU-b-xl'), 'ArrowDown')
    expect(document.activeElement).toBe(box('SKU-s-s'))
    await press(box('SKU-s-s'), 'ArrowUp')
    expect(document.activeElement).toBe(box('SKU-b-xl'))
    await press(box('SKU-b-xl'), 'Enter')
    expect(document.activeElement).toBe(box('SKU-s-s'))
    // One box a row: Left and Right stay, and the last Enter stays too (the window's form is not submitted).
    await press(box('SKU-s-s'), 'ArrowRight')
    expect(document.activeElement).toBe(box('SKU-s-s'))
    box('SKU-s-xl').focus()
    await press(box('SKU-s-xl'), 'Enter')
    expect(document.activeElement).toBe(box('SKU-s-xl'))
  })
})

// Live MZ028IH (6 Nov 2026): ten colour cards of one variant each. The window reads every card by id, and a card read by
// id lists the whole family's variants, so each colour showed ten rows of the same variant ("1 varyant varken 10").
describe('ProductQuickEditModal price mode tabs', () => {
  async function renderPrices() {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    root = createRoot(container, { onUncaughtError: error => { errors.push(error) } })
    await act(async () => {
      root.render(<QueryClientProvider client={
        client
      }>
        <MemoryRouter>
          <ProductQuickEditModal mode="price"
            products={
            [product]
          }
            connections={
            [{ id: 'c1', displayName: 'Trendyol', platformCode: 'TRENDYOL' }, { id: 'c2', displayName: 'N11', platformCode: 'N11' }] as never
          }
            onChanged={
            async () => undefined
          }
            onClose={
            () => undefined
          } />
        </MemoryRouter>
      </QueryClientProvider>)
    })
  }

  it('offers one flat list, a row a marketplace (no headings, no Satış/Liste split), the window starting on the panel price', async () => {
    await renderPrices()
    expect(valueTrigger().textContent).toContain('Panel Fiyatı')
    expect(document.body.querySelector('[role="tab"], .rr-mx-tablist')).toBeNull()
    await act(async () => { valueTrigger().click() })
    expect(document.body.querySelector('.pm-pop > .rr-opt-group')).toBeNull()
    const texts = valueOptions().map(option => option.textContent)
    expect(texts[0]).toBe('Stok')
    expect(texts).toContain('Panel Fiyatı')
    expect(texts.slice(1, 3)).toEqual(['Panel Fiyatı', 'Maliyet'])
    expect(texts.slice(3).every(text => text.endsWith('Fiyatı'))).toBe(true)
    expect(texts.some(text => /Satış|Liste/.test(text))).toBe(false)
    // A marketplace that takes a list price shows both prices on every row: two boxes a variant, the card head names them.
    expect(document.body.querySelectorAll('.rr-pc-row input.rr-mx-in')).toHaveLength(8)
    expect(Array.from(document.body.querySelectorAll('.rr-pc-card')[0].querySelectorAll('.rr-pc-col')).map(item => item.textContent)).toEqual(['Satış', 'Liste'])
  })

  it('names the value in the card heads and in step 2, and both follow the picked value', async () => {
    await renderPrices()
    const heads = () => Array.from(document.body.querySelector('.rr-pc-card')!.querySelectorAll('.rr-pc-col')).map(item => item.textContent)
    expect(heads()).toEqual(['Satış', 'Liste'])
    expect(document.body.querySelector('.rr-cr-band')).toBeNull()
    expect(bar()).toBeNull()
    await selectAllVariants()
    expect(Array.from(document.body.querySelectorAll('.rr-qe-applyrow input.rr-in')).map(input => input.getAttribute('aria-label'))).toEqual(['Satış Fiyatı (₺)', 'Liste Fiyatı (₺)'])
    await pickValue('Trendyol')
    expect(heads()).toEqual(['Satış', 'Liste'])
    await pickValue('Stok')
    expect(heads()).toEqual(['Stok'])
  })

  it('keeps what was typed for a value when another value is shown, and marks it with a dot', async () => {
    await renderPrices()
    await selectAllVariants()
    const amount = () => document.body.querySelector<HTMLInputElement>('.rr-qe-applyrow input[aria-label="Satış Fiyatı (₺)"]')!
    await act(async () => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(amount(), '150'); amount().dispatchEvent(new Event('input', { bubbles: true })) })
    await pickValue('Trendyol')
    expect(amount().value).toBe('')
    await act(async () => { valueTrigger().click() })
    expect(Array.from(document.body.querySelectorAll('.pm-pop .rr-mx-dot')).length).toBeGreaterThan(0)
    await act(async () => { document.body.querySelector<HTMLElement>('.pm-pop [role="option"]')!.click() })
    await pickValue('Panel')
    expect(amount().value).toBe('150')
  })

  it('puts the Özel Fiyat switch beside a marketplace value only', async () => {
    await renderPrices()
    expect(document.body.querySelector('.rr-mx-tabs input[role="switch"]')).toBeNull()
    await pickValue('Trendyol')
    expect(document.body.querySelector('.rr-mx-tabs input[role="switch"]')?.getAttribute('aria-label')).toBe('Trendyol özel fiyat')
    await pickValue('N11')
    expect(document.body.querySelector('.rr-mx-tabs input[role="switch"]')?.getAttribute('aria-label')).toBe('N11 özel fiyat')
  })

  it('the stock window opens on Stok and offers the prices too', async () => {
    await render()
    expect(valueTrigger().textContent).toContain('Stok')
    await act(async () => { valueTrigger().click() })
    expect(valueOptions().map(option => option.textContent)).toContain('Panel Fiyatı')
  })
})

describe('ProductQuickEditModal on a family of colour cards', () => {
  const colors = ['Bordo', 'Füme', 'Gri']
  const familyVariants = colors.map((color, index) => ({ ...variant(`v${index}`, color, 'Standart'), productId: `card${index}`, onHand: index + 1 }))
  // Each card as GET /products/{id} returns it: its own fields, every card's variants.
  const cards = colors.map((color, index) => ({ ...product, id: `card${index}`, title: `${color} Hırka`, variants: familyVariants }) as Product)

  it('shows each variant once, under its own colour', async () => {
    await render(cards)
    for (const color of colors) expect(groupBox(color).closest('.rr-pc-card')!.querySelectorAll('input.rr-mx-in')).toHaveLength(1)
    await selectAllVariants()
    expect(note()).toContain('3 varyant')
    // One row per colour, each with its own variant in the one size column.
    const rowsOf =
      (color: string) =>
      Array.from(document.body.querySelectorAll('.rr-pc-card')).filter(row =>
      row.querySelector('.rr-pc-color b')?.textContent === color).flatMap(row =>
      Array.from(row.querySelectorAll('input.rr-mx-in')).map(input =>
      input.getAttribute('aria-label')))
    expect(rowsOf('Bordo')).toEqual(['SKU-v0 stok'])
    expect(rowsOf('Füme')).toEqual(['SKU-v1 stok'])
    expect(rowsOf('Gri')).toEqual(['SKU-v2 stok'])
    expect(errors).toEqual([])
  })

  it('Tümüne Uygula only fills drafts; Kaydet then writes the stock of each variant once, by its own id', async () => {
    const calls: Array<{ path: string; body: { onHand: number; expectedOnHand: number } }> = []
    const single = async (path: string, init?: RequestInit) => {
      if (init?.method === 'PUT' && path.startsWith('/inventory/')) calls.push({ path, body: JSON.parse(String(init.body)) })
      return {} as never
    }
    const bulks: number[] = []
    vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => {
      if (path !== bulkWritesPath) return single(path, init)
      bulks.push(JSON.parse(String(init?.body)).rows.length)
      return answerBulkWrites(init, single) as never
    })
    // Every variant ticked with Tümü: the stock goes to all of them.
    await render(cards)
    await selectAllVariants()
    const amount = document.body.querySelector<HTMLInputElement>('input[placeholder="Miktar"]')!
    await click(document.body.querySelector<HTMLButtonElement>('button[aria-label^="Stok İşlemi"]')!)
    await click(Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="option"]')).find(option => option.textContent === 'Bu Kadar Ekle (+)')!)
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(amount, '5')
      amount.dispatchEvent(new Event('input', { bubbles: true }))
    })
    await act(async () => { document.body.querySelector<HTMLFormElement>('#product-quick-edit-form')!.requestSubmit() })
    expect(calls).toEqual([])
    const foot = () => document.body.querySelector('.rr-m-foot')!
    expect(foot().textContent).toContain('3 hücre taslak oldu')
    await click(Array.from(foot().querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === 'Kaydet')!)
    expect(calls).toEqual([])
    await click(Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="alertdialog"] button')).find(button => button.textContent === 'Kaydet')!)
    expect(calls.map(call => call.path).sort()).toEqual(['/inventory/v0/on-hand', '/inventory/v1/on-hand', '/inventory/v2/on-hand'])
    expect(Object.fromEntries(calls.map(call => [call.path, call.body.onHand]))).toEqual({ '/inventory/v0/on-hand': 6, '/inventory/v1/on-hand': 7, '/inventory/v2/on-hand': 8 })
    expect(calls.every(call => call.body.onHand - call.body.expectedOnHand === 5)).toBe(true)
    // One request for the three (owner report 19 Dec 2026: one request a variant before).
    expect(bulks).toEqual([3])
  })
})

describe('ProductQuickEditModal with the products list copies', () => {
  // The products list leaves out each variant's channel offers (platformStatuses); the window shows the list copies until
  // each product is read by id. The "Özel Fiyat" choice must come from the read copies, never from the list's.
  // (null here, absent on the wire: the window treats both as not read)
  const listCopy: Product = { ...product, variants: product.variants.map(item => ({ ...item, platformStatuses: null })) }
  const readCopy = (followsPanelPrice: boolean): Product => (
    {
      ...product,
      variants: product.variants.map(item => (
        { ...item, platformStatuses: [testVariantPlatformStatus({ platform: 'Trendyol', platformCode: 'TRENDYOL', connectionId: 'c1', offerId: `o-${item.id}`, offerVersion: 1, listPrice: 500, salePrice: 450, currency: 'TRY', followsPanelPrice })] }
      ))
    }
  )
  const switches = () => Array.from(document.body.querySelectorAll<HTMLInputElement>('input.rr-qt-switch'))
  async function renderInTurn(...steps: Product[][]) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const view = (products: Product[]) => <QueryClientProvider client={
      client
    }>
      <MemoryRouter><ProductQuickEditModal mode="price" products={products} connections={[{ id: 'c1', displayName: 'Trendyol', platformCode: 'TRENDYOL' }] as never} onChanged={async () => undefined} onClose={() => undefined} /></MemoryRouter>
    </QueryClientProvider>
    root = createRoot(container, { onUncaughtError: error => { errors.push(error) } })
    for (const [index, products] of steps.entries()) {
      await act(async () => { root.render(view(products)) })
      // The switch sits beside a marketplace value: choose it.
      if (index === 0) await pickValue('Trendyol', 'Satış')
    }
  }

  it('counts every marketplace as ticked while only the list copies are shown', async () => {
    await renderInTurn([listCopy])
    expect(switches().length).toBeGreaterThan(0)
    expect(switches().every(item => item.checked)).toBe(true)
    expect(errors).toEqual([])
  })

  it('takes the stored choice of the read copies when the list copies came first', async () => {
    await renderInTurn([listCopy], [readCopy(true)])
    // The offers follow the panel price: the switch is off, read from the offers, not fixed by the list copies.
    expect(switches().length).toBeGreaterThan(0)
    expect(switches().every(item => !item.checked)).toBe(true)
  })

  it('ends the tip of a price that follows the panel as a sentence before the stock code', async () => {
    await renderInTurn([readCopy(true)])
    const tips = Array.from(document.body.querySelectorAll('.rr-pc-row [title*="Trendyol"]')).map(item => item.getAttribute('title'))
    expect(tips).toHaveLength(4)
    expect(tips[0]).toBe('Trendyol ana fiyatla satılır: panel fiyatı kaydedilince bu fiyat da güncellenir. SKU-b-s')
    expect(tips.filter(tip => tip?.includes('.,'))).toEqual([])
  })

  it('says of the following variant of a mixed marketplace that its Özel Fiyat is off', async () => {
    const own = readCopy(false)
    const mixed: Product = { ...own, variants: own.variants.map((item, index) => index === 0 ? readCopy(true).variants[0] : item) }
    await renderInTurn([mixed])
    const tips = Array.from(document.body.querySelectorAll('.rr-pc-row [title*="Özel Fiyatı kapalı"]')).map(item => item.getAttribute('title'))
    expect(tips).toEqual(['Trendyol: bu varyantın Özel Fiyatı kapalı, panel fiyatıyla satılır. SKU-b-s'])
  })

  it('keeps a marketplace ticked when its read offers keep their own price', async () => {
    await renderInTurn([listCopy], [readCopy(false)])
    expect(switches().every(item => item.checked)).toBe(true)
  })
})
