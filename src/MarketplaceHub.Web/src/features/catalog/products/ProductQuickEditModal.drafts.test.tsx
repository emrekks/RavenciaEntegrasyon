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
import { answerPriceWrites, priceWritesPath } from '../../../test/price-writes'

// Typing in the quick edit table makes drafts only (owner, 18 Nov 2026): no request goes out until Kaydet is pressed and
// confirmed; Tümüne Uygula fills drafts too; Vazgeç and Esc put the saved values back; closing asks first.
const product: Product = testProduct({
  id: 'p1', title: 'Gömlek', updatedAt: '2026-11-01T00:00:00Z', modelCode: 'M1', activePlatforms: [], totalStock: 6,
  variants: [
    testVariant({
      id: 'v1',
      sku: 'SKU-1',
      modelCode: 'M1',
      optionSignature: 'Renk:Bej|Beden:S',
      onHand: 3,
      available: 3,
      inventoryVersion: 1,
      currency: 'TRY',
      platformStatuses: [],
      defaultListPrice: 500,
      defaultSalePrice: 450,
      version: 1,
      options: { Renk: 'Bej', Beden: 'S' }
    }),
    testVariant({
      id: 'v2',
      sku: 'SKU-2',
      modelCode: 'M1',
      optionSignature: 'Renk:Bej|Beden:XL',
      onHand: 3,
      available: 3,
      inventoryVersion: 1,
      currency: 'TRY',
      platformStatuses: [],
      defaultListPrice: 500,
      defaultSalePrice: 450,
      version: 1,
      options: { Renk: 'Bej', Beden: 'XL' }
    })
  ]
})

let container: HTMLDivElement
let root: Root
let closed = 0
const sent: Array<{ path: string; method?: string; body: { onHand?: number; expectedOnHand?: number } }> = []
// The price saves of a Kaydet: one POST /variants/price-writes each (its single writes are recorded in sent / calls).
const batches: Array<{ key?: string; cells: number }> = []

async function render(mode: 'stock' | 'price' = 'stock', connections: unknown[] = [], products: Product[] = [product]) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  root = createRoot(container)
  await act(async () => {
    root.render(<QueryClientProvider client={
      client
    }>
      <MemoryRouter><ProductQuickEditModal mode={mode} products={products} connections={connections as never} onChanged={async () => undefined} onClose={() => { closed += 1 }} /></MemoryRouter>
    </QueryClientProvider>)
  })
}

async function click(element: HTMLElement) { await act(async () => { element.click() }) }
const valueTrigger = () => document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!
// Opens the "Düzenlenen Değer" list and picks a row: 'Stok', or a marketplace group and the row under it ('Satış' / 'Liste' / none for a single row).
async function pickValue(group: string, row?: string) {
  await act(async () => { valueTrigger().click() })
  const children = Array.from(document.body.querySelectorAll<HTMLElement>('.pm-pop > *'))
  const at = children.findIndex(item => item.textContent?.startsWith(group))
  // Stok is an option of its own; a marketplace is a heading, its rows follow it.
  const target = children[at].getAttribute('role') === 'option' ? children[at] : row === undefined ? children[at + 1] : children.slice(at + 1).find(item => item.getAttribute('role') === 'option' && item.textContent?.startsWith(row))
  await act(async () => { target!.click() })
}

async function type(input: HTMLInputElement, value: string) {
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}
const stockBox = (sku: string) => document.body.querySelector<HTMLInputElement>(`input[aria-label="${sku} stok"]`)!
const bar = () => document.body.querySelector('.rr-m-foot')
const barButton = (label: string) => Array.from(bar()!.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === label)!
const footButton = (label: string) => Array.from(document.body.querySelectorAll<HTMLButtonElement>('footer button')).find(button => button.textContent === label)!

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  closed = 0
  sent.length = 0
  batches.length = 0
  const single = async (path: string, init?: RequestInit) => {
    sent.push({ path, method: init?.method, body: init?.body ? JSON.parse(String(init.body)) : {} })
    return {} as never
  }
  vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => {
    if (path !== priceWritesPath) return single(path, init)
    batches.push({ key: (init?.headers as Record<string, string> | undefined)?.['Idempotency-Key'], cells: JSON.parse(String(init?.body)).cells.length })
    return answerPriceWrites(init, single) as never
  })
  container = document.createElement('div')
  document.body.append(container)
})

afterEach(() => {
  act(() => root?.unmount())
  container.remove()
})

describe('ProductQuickEditModal drafts', () => {
  it('writing in a stock box and leaving it sends nothing and shows an unsaved bar', async () => {
    await render()
    expect(bar()?.textContent).toContain('Değişiklik Yok')
    expect(document.body.querySelectorAll('button.rv-draftbar-save')).toHaveLength(1)
    expect(bar()?.querySelector<HTMLButtonElement>('button.rv-draftbar-save')?.disabled).toBe(true)
    const box = stockBox('SKU-1')
    await act(async () => { box.focus() })
    await type(box, '9')
    await act(async () => { box.blur() })
    await act(async () => { box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })) })
    expect(sent).toEqual([])
    expect(box.value).toBe('9')
    expect(bar()?.textContent).toContain('1 Değişiklik')
    expect(box.closest('.rr-draft')).not.toBeNull()
    expect(box.title).toContain('kayıtlı stok: 3')
  })

  it('Kaydet asks once, then writes one request carrying the stock it replaces', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    await click(barButton('Kaydet'))
    expect(sent).toEqual([])
    expect(bar()?.textContent).toContain('1 varyantın stoğu değişecek: toplam 6 adet eklenecek.')
    expect(bar()?.textContent).toContain('Otomatik dış yazması açık pazaryerlerine gönderilir')
    await click(barButton('Onayla ve Kaydet'))
    expect(sent.map(call => [call.path, call.method, call.body.onHand, call.body.expectedOnHand])).toEqual([['/inventory/v1/on-hand', 'PUT', 9, 3]])
    expect(bar()?.textContent).toContain('Değişiklik Yok')
  })

  it('Vazgeç puts the saved value back and sends nothing', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    await type(stockBox('SKU-2'), '4')
    expect(bar()?.textContent).toContain('2 Değişiklik')
    await click(barButton('Vazgeç'))
    expect(sent).toEqual([])
    expect(stockBox('SKU-1').value).toBe('3')
    expect(stockBox('SKU-2').value).toBe('3')
    expect(bar()?.textContent).toContain('Değişiklik Yok')
  })

  it('Esc in one box takes back that box only', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    await type(stockBox('SKU-2'), '4')
    await act(async () => { stockBox('SKU-1').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })) })
    expect(stockBox('SKU-1').value).toBe('3')
    expect(stockBox('SKU-2').value).toBe('4')
    expect(bar()?.textContent).toContain('1 Değişiklik')
    expect(closed).toBe(0)
  })

  it('a draft that fails its check keeps Kaydet off and says why', async () => {
    await render()
    await type(stockBox('SKU-1'), '-2')
    expect(barButton('Kaydet').disabled).toBe(true)
    expect(bar()?.textContent).toContain('sıfır veya pozitif bir tam sayı')
    expect(stockBox('SKU-1').getAttribute('aria-invalid')).toBe('true')
    await click(barButton('Kaydet'))
    expect(sent).toEqual([])
  })

  it('a refused (changed meanwhile) stock stays a draft with its reason', async () => {
    const { ApiRequestError } = await import('../../../shared/api')
    vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => {
      sent.push({ path, method: init?.method, body: {} })
      throw new ApiRequestError('Stok başka bir işlemle değişti.', 409, 'STOCK_CHANGED')
    })
    await render()
    await type(stockBox('SKU-1'), '9')
    await click(barButton('Kaydet'))
    await click(barButton('Onayla ve Kaydet'))
    expect(sent).toHaveLength(1)
    expect(stockBox('SKU-1').value).toBe('9')
    expect(stockBox('SKU-1').title).toContain('Stok başka bir işlemle değişti')
    expect(bar()?.textContent).toContain('1 Değişiklik')
  })

  it('closing with a draft asks first; staying keeps it, leaving drops it', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    await act(async () => { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })) })
    expect(closed).toBe(0)
    expect(bar()?.textContent).toContain('Kaydedilmemiş değişiklikler var')
    await click(barButton('Düzenlemeye Dön'))
    expect(bar()?.textContent).toContain('1 Değişiklik')
    await act(async () => { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })) })
    await click(barButton('Değişiklikleri Sil ve Kapat'))
    expect(closed).toBe(1)
    expect(sent).toEqual([])
  })

  it('a panel price typed in a cell is a draft too: nothing goes out until Kaydet is confirmed', async () => {
    await render('price')
    const sale = document.body.querySelector<HTMLInputElement>('input[aria-label="SKU-1 Panel Ana Fiyatı satış fiyatı"], input[aria-label^="SKU-1"][aria-label$="satış fiyatı"]')!
    await act(async () => { sale.focus() })
    await type(sale, '460')
    await act(async () => { sale.blur() })
    expect(sent).toEqual([])
    expect(bar()?.textContent).toContain('1 Değişiklik')
    await click(barButton('Kaydet'))
    expect(sent).toEqual([])
    expect(bar()?.textContent).toContain('1 fiyat hücresi değişecek')
    await click(barButton('Onayla ve Kaydet'))
    expect(sent.some(call => call.path.endsWith('/default-prices') && call.method === 'PATCH')).toBe(true)
    expect(batches).toEqual([{ key: expect.stringMatching(/^quick-edit-prices:/), cells: 1 }])
  })

  it('a double click on Onayla ve Kaydet saves once', async () => {
    await render('price')
    const sale = document.body.querySelector<HTMLInputElement>('input[aria-label^="SKU-1"][aria-label$="satış fiyatı"]')!
    await type(sale, '460')
    await click(barButton('Kaydet'))
    const confirm = barButton('Onayla ve Kaydet')
    await act(async () => { confirm.click(); confirm.click() })
    expect(batches).toHaveLength(1)
    expect(sent.filter(call => call.path.endsWith('/default-prices'))).toHaveLength(1)
  })

  it('the Özel Fiyat switch is a draft too: saved only with Kaydet, and named in the confirmation', async () => {
    const withOffers: Product = {
      ...product,
      variants: product.variants.map(item => (
        {
          ...item,
          platformStatuses: [testVariantPlatformStatus({ platform: 'Trendyol', platformCode: 'TRENDYOL', connectionId: 'c1', offerId: `o-${item.id}`, offerVersion: 1, listPrice: 500, salePrice: 450, currency: 'TRY', followsPanelPrice: false })]
        }
      ))
    }
    await render('price', [{ id: 'c1', displayName: 'Trendyol', platformCode: 'TRENDYOL' }], [withOffers])
    await pickValue('Trendyol', 'Satış')
    const toggle = document.body.querySelector<HTMLInputElement>('input.rr-qt-switch')!
    expect(toggle.checked).toBe(true)
    await click(toggle)
    expect(toggle.checked).toBe(false)
    expect(sent).toEqual([])
    expect(bar()?.textContent).toContain('1 Değişiklik')
    await click(barButton('Kaydet'))
    expect(sent).toEqual([])
    expect(bar()?.textContent).toContain('1 kanalda Özel Fiyat seçimi değişecek')
    await click(barButton('Onayla ve Kaydet'))
    expect(sent.map(call => [call.path, call.method])).toEqual([['/channel-offers/panel-price-follow', 'PUT']])
    expect(toggle.checked).toBe(false)
    expect(bar()?.textContent).toContain('Değişiklik Yok')
  })

  it('keeps a draft when the edited value changes, marking the dropdown that holds it', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    expect(valueTrigger().querySelector('.rr-mx-dot')).not.toBeNull()
    await pickValue('Panel', 'Satış')
    expect(document.body.querySelector('input[aria-label$="stok"]')).toBeNull()
    expect(bar()?.textContent).toContain('1 Değişiklik')
    await pickValue('Stok')
    expect(stockBox('SKU-1').value).toBe('9')
    expect(sent).toEqual([])
  })

  it('Uygula sits at the end of the value row, is off while the boxes are empty and only writes drafts; there is one Kaydet', async () => {
    await render()
    const apply = document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!
    expect(apply.textContent).toBe('Uygula')
    expect(apply.closest('.rr-qe-applyrow')).not.toBeNull()
    expect(apply.disabled).toBe(true)
    await type(document.body.querySelector<HTMLInputElement>('input[placeholder="Miktar"]')!, '7')
    expect(apply.disabled).toBe(false)
    await click(apply)
    expect(sent).toEqual([])
    expect(bar()?.textContent).toContain('2 Değişiklik')
    expect(document.body.querySelectorAll('button.rv-draftbar-save')).toHaveLength(1)
    expect(document.body.textContent).not.toContain('Tümüne Uygula')
    expect(document.body.querySelector('.rv-draftbar')).toBeNull()
  })

  it('adding stock twice adds twice: add works on the cell’s draft, not on the saved stock', async () => {
    await render()
    await act(async () => { document.body.querySelector<HTMLButtonElement>('button[aria-label^="Stok İşlemi"]')!.click() })
    await act(async () => { Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.startsWith('Bu Kadar Ekle'))!.click() })
    await type(document.body.querySelector<HTMLInputElement>('input[placeholder="Miktar"]')!, '3')
    const apply = document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!
    await click(apply)
    expect(stockBox('SKU-1').value).toBe('6')
    await click(apply)
    expect(stockBox('SKU-1').value).toBe('9')
  })

  it('a sale price applied after a list price keeps both drafts, and the check runs on the pair', async () => {
    await render('price')
    const applyValue = async (row: string, value: string) => {
      await pickValue('Panel', row)
      await type(document.body.querySelector<HTMLInputElement>(`.rr-qe-applyrow input[aria-label="${row === 'Satış' ? 'Satış' : 'Liste'} Fiyatı (₺)"]`)!, value)
      await click(document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!)
    }
    await applyValue('Liste', '800')
    await applyValue('Satış', '700')
    expect(document.body.textContent).not.toContain('liste fiyatı satış fiyatından küçük olamaz')
    await pickValue('Panel', 'Liste')
    expect(document.body.querySelector<HTMLInputElement>('input[aria-label^="SKU-1"][aria-label$="liste fiyatı"]')!.value).toContain('800')
    await pickValue('Panel', 'Satış')
    expect(document.body.querySelector<HTMLInputElement>('input[aria-label^="SKU-1"][aria-label$="satış fiyatı"]')!.value).toContain('700')
  })

  it('closing without a draft closes at once', async () => {
    await render()
    await click(footButton('Kapat'))
    expect(closed).toBe(1)
  })
})

// Owner, 15 Dec 2026: both panel prices in one go, and a price moved by a percent or an amount from each variant's own value.
describe('ProductQuickEditModal both prices and price adjustments', () => {
  // SKU-1 sells at 450 (list 500), SKU-2 at 470 (list 520): an adjustment keeps their difference.
  const priced: Product = { ...product, variants: product.variants.map(item => item.id === 'v2' ? { ...item, defaultListPrice: 520, defaultSalePrice: 470 } : item) }
  const box = (sku: string, side: 'satış' | 'liste') => document.body.querySelector<HTMLInputElement>(`input[aria-label="${sku} Panel Fiyatı ${side} fiyatı"]`)!
  const stepField = (label: string) => document.body.querySelector<HTMLInputElement>(`.rr-qe-applyrow input[aria-label="${label}"]`)!
  const operation = async (label: string) => {
    await act(async () => { document.body.querySelector<HTMLButtonElement>('button[aria-label^="İşlem"]')!.click() })
    await act(async () => { Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent === label)!.click() })
  }
  const apply = () => click(document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!)
  const saveAll = async () => { await click(barButton('Kaydet')); await click(barButton('Onayla ve Kaydet')) }
  const panelWrites = () => (sent as Array<{ path: string; body: Record<string, unknown> }>).filter(call => call.path.endsWith('/default-prices')).map(call => [call.path, call.body.listPrice, call.body.salePrice])

  it('Satış ve Liste Fiyatı shows both prices in each cell, applies both to the selection and saves them in one request', async () => {
    await render('price', [], [priced])
    await pickValue('Panel', 'Satış ve Liste')
    expect(document.body.querySelector('.rr-mx-pair')).not.toBeNull()
    expect(box('SKU-1', 'satış').value).toBe('450,00')
    expect(box('SKU-1', 'liste').value).toBe('500,00')
    await type(stepField('Satış Fiyatı (₺)'), '725')
    await type(stepField('Liste Fiyatı (₺)'), '900')
    await apply()
    expect([box('SKU-1', 'satış').value, box('SKU-1', 'liste').value, box('SKU-2', 'satış').value, box('SKU-2', 'liste').value]).toEqual(['725,00', '900,00', '725,00', '900,00'])
    expect(bar()?.textContent).toContain('2 Değişiklik')
    await saveAll()
    expect(batches).toHaveLength(1)
    expect(panelWrites()).toEqual([['/variants/v1/default-prices', 900, 725], ['/variants/v2/default-prices', 900, 725]])
  })

  it('in a two-price cell only the changed box is marked, and the keys go sale, list, then the next cell; Enter in either box never applies step 2', async () => {
    await render('price', [], [priced])
    await pickValue('Panel', 'Satış ve Liste')
    await type(box('SKU-1', 'liste'), '650')
    expect([box('SKU-1', 'satış'), box('SKU-1', 'liste'), box('SKU-2', 'liste')].map(input => input.classList.contains('rr-mx-changed'))).toEqual([false, true, false])
    await type(box('SKU-2', 'satış'), '300')
    expect([box('SKU-2', 'satış'), box('SKU-2', 'liste')].map(input => input.classList.contains('rr-mx-changed'))).toEqual([true, false])
    await type(stepField('Satış Fiyatı (₺)'), '725')
    const press = async (input: HTMLInputElement, key: string) => {
      const event = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true })
      await act(async () => { input.focus(); input.setSelectionRange(key === 'ArrowLeft' ? 0 : input.value.length, key === 'ArrowLeft' ? 0 : input.value.length); input.dispatchEvent(event) })
      return { prevented: event.defaultPrevented, focus: document.activeElement?.getAttribute('aria-label') }
    }
    expect(await press(box('SKU-1', 'satış'), 'ArrowDown')).toEqual({ prevented: true, focus: 'SKU-1 Panel Fiyatı liste fiyatı' })
    expect(await press(box('SKU-1', 'satış'), 'Enter')).toEqual({ prevented: true, focus: 'SKU-1 Panel Fiyatı liste fiyatı' })
    // The last box of the last colour: Enter is still taken (the window's form is not submitted), the cursor stays.
    expect(await press(box('SKU-1', 'liste'), 'Enter')).toEqual({ prevented: true, focus: 'SKU-1 Panel Fiyatı liste fiyatı' })
    expect(await press(box('SKU-1', 'liste'), 'ArrowUp')).toEqual({ prevented: true, focus: 'SKU-1 Panel Fiyatı satış fiyatı' })
    expect(await press(box('SKU-1', 'liste'), 'ArrowRight')).toEqual({ prevented: true, focus: 'SKU-2 Panel Fiyatı liste fiyatı' })
    expect(await press(box('SKU-2', 'satış'), 'ArrowLeft')).toEqual({ prevented: true, focus: 'SKU-1 Panel Fiyatı satış fiyatı' })
    // Step 2's 725 was not applied (the focused box shows its number as typed).
    expect([box('SKU-1', 'satış').value, box('SKU-2', 'liste').value]).toEqual(['450', '520,00'])
    expect(bar()?.textContent).toContain('2 Değişiklik')
  })

  it('a field left empty leaves that price as it is; the list-not-below-sale check still holds', async () => {
    await render('price', [], [priced])
    await pickValue('Panel', 'Satış ve Liste')
    await type(stepField('Liste Fiyatı (₺)'), '510')
    await apply()
    expect([box('SKU-1', 'satış').value, box('SKU-1', 'liste').value]).toEqual(['450,00', '510,00'])
    // SKU-2 sells at 470: a 460 list price would be below it.
    await type(stepField('Liste Fiyatı (₺)'), '460')
    await apply()
    expect(document.body.textContent).toContain('liste fiyatı satış fiyatından küçük olamaz')
  })

  it('Yüzde Artır moves each selected variant from its own price, keeping their difference', async () => {
    await render('price', [], [priced])
    await pickValue('Panel', 'Satış')
    await operation('Yüzde Artır')
    await type(stepField('Panel Satış Fiyatı (%)'.replace('Panel ', '')), '5')
    await apply()
    expect([box('SKU-1', 'satış').value, box('SKU-2', 'satış').value]).toEqual(['472,50', '493,50'])
    // Applied again it moves from the drafts: 472,50 × 1,05 = 496,125 → 496,13.
    await apply()
    expect(box('SKU-1', 'satış').value).toBe('496,13')
    await saveAll()
    expect(panelWrites()).toEqual([['/variants/v1/default-prices', 500, 496.13], ['/variants/v2/default-prices', 520, 518.18]])
  })

  it('changing İşlem clears the typed value and puts the cursor in it, so 500 written as a price is never taken as 500 %', async () => {
    await render('price', [], [priced])
    await pickValue('Panel', 'Satış')
    await type(stepField('Satış Fiyatı (₺)'), '500')
    await operation('Yüzde Artır')
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 0)) })
    const field = stepField('Satış Fiyatı (%)')
    expect(field.value).toBe('')
    expect(document.activeElement).toBe(field)
  })

  it('warns before Uygula when an adjustment would double a price or cut it by more than half, and still applies', async () => {
    await render('price', [], [priced])
    await pickValue('Panel', 'Satış')
    await operation('Yüzde Artır')
    await type(stepField('Satış Fiyatı (%)'), '150')
    expect(Array.from(document.body.querySelectorAll('.rr-qe-modal [role="alert"].rv-draftbar-warn')).map(item => item.textContent)).toEqual(['2 Varyantın Fiyatı İki Katından Fazla Artacak: 450,00 → 1.125,00'])
    await type(stepField('Satış Fiyatı (%)'), '50')
    expect(document.body.querySelector('.rr-qe-modal .rv-draftbar-warn')).toBeNull()
    await operation('Tutar Azalt (₺)')
    await type(stepField('Satış Fiyatı (₺)'), '300')
    expect(document.body.querySelector('.rr-qe-modal .rv-draftbar-warn')?.textContent).toBe('2 Varyantın Fiyatı Yarıdan Fazla Düşecek: 450,00 → 150,00')
    await apply()
    expect([box('SKU-1', 'satış').value, box('SKU-2', 'satış').value]).toEqual(['150,00', '170,00'])
  })

  it('a sale price refused for passing the list price says once how to move both prices', async () => {
    await render('price', [], [priced])
    await pickValue('Panel', 'Satış')
    await operation('Yüzde Artır')
    await type(stepField('Satış Fiyatı (%)'), '20')
    await apply()
    const notice = document.body.querySelector('.rr-m-foot .rr-qe-result')!.textContent!
    expect(notice).toContain('liste fiyatı satış fiyatından küçük olamaz')
    expect(notice.match(/Satış ve Liste Fiyatı/g)).toHaveLength(1)
    expect(notice).toContain('Liste fiyatı da değişsin istiyorsanız Değer olarak “Satış ve Liste Fiyatı”nı seçin.')
  })

  it('Tutar Azalt refuses a cell whose price would reach zero; the others still get theirs', async () => {
    await render('price', [], [priced])
    await pickValue('Panel', 'Satış ve Liste')
    await operation('Tutar Azalt (₺)')
    await type(stepField('Satış Fiyatı (₺)'), '460')
    await apply()
    expect(box('SKU-1', 'satış').value).toBe('450,00')
    expect(box('SKU-2', 'satış').value).toBe('10,00')
    expect(document.body.textContent).toContain('yeni satış fiyatı sıfırdan büyük olmalıdır')
    expect(sent).toEqual([])
  })
})

// Review of 24 Nov 2026 (b16618668), two HIGH price faults in Toplu Düzenle.
describe('ProductQuickEditModal price conflicts and per-offer following', () => {
  const trendyol = [{ id: 'c1', displayName: 'Trendyol', platformCode: 'TRENDYOL' }]
  const ownOffer = (
    offerVersion: number,
    salePrice: number
  ): Product => (
    {
      ...product,
      variants: product.variants.map(item => (
        { ...item, platformStatuses: [testVariantPlatformStatus({ platform: 'Trendyol', platformCode: 'TRENDYOL', connectionId: 'c1', offerId: `o-${item.id}`, offerVersion, listPrice: 500, salePrice, currency: 'TRY', followsPanelPrice: false })] }
      ))
    }
  )
  const calls: Array<{ path: string; method?: string; ifMatch?: string; body: Record<string, unknown> }> = []
  // The list as read again after a refusal: the same window, new products.
  async function redraw(products: Product[]) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    await act(async () => {
      root.render(<QueryClientProvider client={
        client
      }>
        <MemoryRouter><ProductQuickEditModal mode="price" products={products} connections={trendyol as never} onChanged={async () => undefined} onClose={() => { closed += 1 }} /></MemoryRouter>
      </QueryClientProvider>)
    })
  }
  beforeEach(async () => {
    calls.length = 0
    const { ApiRequestError } = await import('../../../shared/api')
    let refused = false
    const single = async (path: string, init?: RequestInit) => {
      calls.push({ path, method: init?.method, ifMatch: (init?.headers as Record<string, string> | undefined)?.['If-Match'], body: init?.body ? JSON.parse(String(init.body)) : {} })
      // The first offer write is refused: another user changed the offer meanwhile.
      if (!refused && path.startsWith('/channel-offers/o-') && init?.method === 'PATCH') { refused = true; throw new ApiRequestError('Fiyat başka bir işlemle değişti.', 412, 'PRECONDITION_FAILED') }
      return {} as never
    }
    vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => path === priceWritesPath ? answerPriceWrites(init, single) as never : single(path, init))
  })

  // BUG 1: only the list price was typed; the sale price is taken as it is stored now, never the value the window opened with.
  it('after a version conflict sends the edited list price with the sale price another user saved meanwhile', async () => {
    await render('price', trendyol, [ownOffer(1, 450)])
    await pickValue('Trendyol', 'Liste')
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="SKU-1 Trendyol liste fiyatı"]')!, '550')
    await click(barButton('Kaydet'))
    await click(barButton('Onayla ve Kaydet'))
    expect(calls.map(call => [call.path, call.ifMatch, call.body.listPrice, call.body.salePrice])).toEqual([['/channel-offers/o-v1', '"v1"', 550, 450]])
    // Another user raised the sale price to 470; the window reads the list again.
    await redraw([ownOffer(2, 470)])
    await click(barButton('Kaydet'))
    await click(barButton('Onayla ve Kaydet'))
    expect(calls.slice(1).map(call => [call.path, call.ifMatch, call.body.listPrice, call.body.salePrice])).toEqual([['/channel-offers/o-v1', '"v2"', 550, 470]])
  })

  it('after a version conflict stops with the validation message when the fresh sale price is above the edited list price', async () => {
    await render('price', trendyol, [ownOffer(1, 450)])
    await pickValue('Trendyol', 'Liste')
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="SKU-1 Trendyol liste fiyatı"]')!, '550')
    await click(barButton('Kaydet'))
    await click(barButton('Onayla ve Kaydet'))
    await redraw([{ ...ownOffer(2, 600), variants: ownOffer(2, 600).variants.map(item => ({ ...item, platformStatuses: item.platformStatuses!.map(status => ({ ...status, listPrice: 650 })) })) }])
    expect(barButton('Kaydet').disabled).toBe(true)
    expect(bar()?.textContent).toContain('Liste fiyatı satış fiyatından küçük olamaz.')
    await click(barButton('Kaydet'))
    expect(calls).toHaveLength(1)
  })

  it('drops a price draft whose sides all equal the stored prices read again, counting and sending nothing', async () => {
    await render('price', trendyol, [ownOffer(1, 450)])
    await pickValue('Trendyol', 'Satış')
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="SKU-1 Trendyol satış fiyatı"]')!, '470')
    expect(bar()?.textContent).toContain('1 Değişiklik')
    // Another user saved the same 470 meanwhile.
    await redraw([ownOffer(2, 470)])
    expect(bar()?.textContent).toContain('Değişiklik Yok')
    expect(barButton('Kaydet').disabled).toBe(true)
    expect(calls).toEqual([])
  })

  // An Özel Fiyat switch saved by an earlier Kaydet of this window does not decide later saves: another user may have
  // turned one variant's Özel Fiyat on since, and that offer keeps its own price.
  it('leaves an offer turned own meanwhile alone after an earlier Kaydet switched the marketplace to follow', async () => {
    await render('price', trendyol, [ownOffer(1, 450)])
    await pickValue('Trendyol', 'Satış')
    await click(document.body.querySelector<HTMLInputElement>('input.rr-qt-switch')!)
    await click(barButton('Kaydet'))
    await click(barButton('Onayla ve Kaydet'))
    expect(calls.map(call => [call.path, call.method, call.body.followsPanelPrice])).toEqual([['/channel-offers/panel-price-follow', 'PUT', true]])
    // Read again: both follow now, but another user turned SKU-1's Özel Fiyat on (550).
    const after = ownOffer(2, 450)
    await redraw([
      {
        ...after,
        variants: after.variants.map(item => ({ ...item, platformStatuses: item.platformStatuses!.map(status => item.id === 'v1' ? { ...status, salePrice: 550, listPrice: 600, followsPanelPrice: false } : { ...status, followsPanelPrice: true }) }))
      }
    ])
    await pickValue('Panel', 'Satış')
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="SKU-1 Panel Fiyatı satış fiyatı"]')!, '480')
    await click(barButton('Kaydet'))
    await click(barButton('Onayla ve Kaydet'))
    expect(calls.slice(1).map(call => [call.path, call.method])).toEqual([['/variants/v1/default-prices', 'PATCH']])
  })

  // BUG 2: one Trendyol variant keeps Özel Fiyat, the other follows the panel; the follower's panel price change reaches its offer.
  it('writes a panel price to the following offer of a marketplace where another variant keeps its own price', async () => {
    const mixed: Product = {
      ...product,
      variants: product.variants.map(item => (
        {
          ...item,
          platformStatuses: [
            testVariantPlatformStatus({
              platform: 'Trendyol',
              platformCode: 'TRENDYOL',
              connectionId: 'c1',
              offerId: `x-${item.id}`,
              offerVersion: 3,
              listPrice: item.id === 'v1' ? 600 : 500,
              salePrice: item.id === 'v1' ? 550 : 450,
              currency: 'TRY',
              followsPanelPrice: item.id === 'v1' ? false : null
            })
          ]
        }
      ))
    }
    await render('price', trendyol, [mixed])
    await pickValue('Panel', 'Satış')
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="SKU-2 Panel Fiyatı satış fiyatı"]')!, '480')
    await click(barButton('Kaydet'))
    await click(barButton('Onayla ve Kaydet'))
    expect(calls.map(call => [call.path, call.method, call.ifMatch, call.body.listPrice, call.body.salePrice, call.body.followsPanelPrice])).toEqual([
      ['/variants/v2/default-prices', 'PATCH', '"v1"', 500, 480, undefined],
      ['/channel-offers/x-v2', 'PATCH', '"v3"', 500, 480, true],
    ])
  })
})
