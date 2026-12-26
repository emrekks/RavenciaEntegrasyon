import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return { ...original, hubApi: vi.fn(async (path: string) => { throw new Error(`Test API fixture does not handle ${path}`) }) }
})

import { hubApi } from '../../../shared/api'
import { ProductQuickEditModal } from './ProductQuickEditModal'
import type { Product } from '../shared'
import { testProduct, testVariant, testVariantPlatformStatus } from '../../../test/product'
import { answerBulkWrites, bulkWritesPath } from '../../../test/bulk-writes'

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
const results: Array<[string, string, string]> = []
const sent: Array<{ path: string; method?: string; body: { onHand?: number; expectedOnHand?: number } }> = []
// The stock and price saves of a Kaydet: one POST /variants/bulk-writes each (its single writes are recorded in sent / calls).
const batches: Array<{ key?: string; cells: number }> = []
async function render(mode: 'stock' | 'price' = 'stock', connections: unknown[] = [], products: Product[] = [product]) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  root = createRoot(container)
  await act(async () => {
    root.render(<QueryClientProvider client={
      client
    }>
      <MemoryRouter><ProductQuickEditModal mode={mode} products={products} connections={connections as never} onChanged={async () => undefined}
        onResult={(title, message, kind) => { results.push([title, message, kind]) }} onClose={() => { closed += 1 }} /></MemoryRouter>
    </QueryClientProvider>)
  })
}

async function click(element: HTMLElement) { await act(async () => { element.click() }) }
const selectAll = async () => { await click(document.body.querySelector<HTMLInputElement>('.rr-pc-chip-all input')!); await vi.waitFor(() => expect(document.body.querySelector('.rr-qe-bar')).not.toBeNull()) }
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
const dialog = () => document.body.querySelector('[role="alertdialog"]')
const dialogButton = (label: string) => Array.from(dialog()!.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === label)!
const footButton = (label: string) => Array.from(document.body.querySelectorAll<HTMLButtonElement>('footer button')).find(button => button.textContent === label)!

// Kaydet and Uygula download these on their first use (ProductQuickEditModal: await import(...)); the window only starts the downloads
// when it opens. A test that pressed Kaydet before they arrived looked for the request too early, and the late request then fell
// into the next test. They are here before any test starts, so a press finds them at once.
beforeAll(async () => {
  await Promise.all([import('./quick-price-adjust'), import('./quick-edit-applied'), import('./quick-edit-report'), import('./quick-edit-cost-write'), import('./quick-edit-draft-apply')])
})

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  closed = 0
  results.length = 0
  sent.length = 0
  batches.length = 0
  const single = async (path: string, init?: RequestInit) => {
    sent.push({ path, method: init?.method, body: init?.body ? JSON.parse(String(init.body)) : {} })
    return {} as never
  }
  vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => {
    if (path !== bulkWritesPath) return single(path, init)
    batches.push({ key: (init?.headers as Record<string, string> | undefined)?.['Idempotency-Key'], cells: JSON.parse(String(init?.body)).rows.length })
    return answerBulkWrites(init, single) as never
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
    expect(bar()?.textContent).toContain('Değişiklik yok')
    expect(document.body.querySelectorAll('button.rv-draftbar-save')).toHaveLength(1)
    expect(bar()?.querySelector<HTMLButtonElement>('button.rv-draftbar-save')?.disabled).toBe(true)
    const box = stockBox('SKU-1')
    await act(async () => { box.focus() })
    await type(box, '9')
    await act(async () => { box.blur() })
    await act(async () => { box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })) })
    expect(sent).toEqual([])
    expect(box.value).toBe('9')
    expect(bar()?.textContent).toContain('1 değişiklik kaydedilmedi')
    expect(box.closest('.rr-draft')).not.toBeNull()
    expect(box.title).toContain('kayıtlı stok: 3')
  })

  it('Kaydet asks once, then writes one request carrying the stock it replaces', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    await click(barButton('Kaydet'))
    expect(sent).toEqual([])
    expect(dialog()?.querySelector('h2')?.textContent).toBe('Stok Kaydedilsin mi?')
    expect(Array.from(dialog()!.querySelectorAll('p')).map(line => line.textContent)).toEqual(['1 varyantın stoğu değişecek.', 'Toplam 6 adet eklenecek.', 'Otomatik gönderimi açık pazaryerlerine de gider.'])
    await click(dialogButton('Kaydet'))
    expect(sent.map(call => [call.path, call.method, call.body.onHand, call.body.expectedOnHand])).toEqual([['/inventory/v1/on-hand', 'PUT', 9, 3]])
    expect(bar()?.textContent).toContain('1 varyantın stoğu kaydedildi')
  })

  it('Vazgeç puts the saved value back and sends nothing', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    await type(stockBox('SKU-2'), '4')
    expect(bar()?.textContent).toContain('2 değişiklik kaydedilmedi')
    await click(barButton('Vazgeç'))
    expect(sent).toEqual([])
    expect(stockBox('SKU-1').value).toBe('3')
    expect(stockBox('SKU-2').value).toBe('3')
    expect(bar()?.textContent).toContain('Değişiklik yok')
  })

  it('Esc in one box takes back that box only', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    await type(stockBox('SKU-2'), '4')
    await act(async () => { stockBox('SKU-1').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })) })
    expect(stockBox('SKU-1').value).toBe('3')
    expect(stockBox('SKU-2').value).toBe('4')
    expect(bar()?.textContent).toContain('1 değişiklik kaydedilmedi')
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
    await click(dialogButton('Kaydet'))
    expect(sent).toHaveLength(1)
    expect(stockBox('SKU-1').value).toBe('9')
    expect(stockBox('SKU-1').title).toContain('Stok başka bir işlemle değişti')
    expect(bar()?.textContent).toContain('Başarısız')
  })

  // Write-flow review (20 Dec 2026): a Kaydet the server answers in part. The saved stock leaves the drafts and is not sent
  // again; the refused one stays a draft, and the next Kaydet sends only it, as a request of its own (a new key).
  it('after a partly saved Kaydet the next Kaydet sends only the refused stock, under a new key', async () => {
    const { ApiRequestError } = await import('../../../shared/api')
    let refuse = true
    const single = async (path: string, init?: RequestInit) => {
      sent.push({ path, method: init?.method, body: init?.body ? JSON.parse(String(init.body)) : {} })
      if (refuse && path === '/inventory/v1/on-hand') throw new ApiRequestError('Stok başka bir işlemle değişti.', 409, 'STOCK_CHANGED')
      return {} as never
    }
    vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => {
      if (path !== bulkWritesPath) return single(path, init)
      batches.push({ key: (init?.headers as Record<string, string> | undefined)?.['Idempotency-Key'], cells: JSON.parse(String(init?.body)).rows.length })
      return answerBulkWrites(init, single) as never
    })
    await render()
    await type(stockBox('SKU-1'), '9')
    await type(stockBox('SKU-2'), '7')
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    expect(batches.map(batch => batch.cells)).toEqual([2])
    expect(stockBox('SKU-1').value).toBe('9')
    expect(stockBox('SKU-1').closest('.rr-draft')).not.toBeNull()
    expect(stockBox('SKU-2').closest('.rr-draft')).toBeNull()
    expect(bar()?.textContent).toContain('1 varyantın stoğu kaydedildi, 1 değişiklik kaydedilemedi. SKU-1: stok: Stok başka bir işlemle değişti.')

    refuse = false
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    expect(batches.map(batch => batch.cells)).toEqual([2, 1])
    expect(batches[1].key).toMatch(/^variant-bulk-writes:/)
    expect(batches[1].key).not.toBe(batches[0].key)
    expect(sent.filter(call => call.path === '/inventory/v2/on-hand')).toHaveLength(1)
    expect(sent.filter(call => call.path === '/inventory/v1/on-hand')).toHaveLength(2)
  })

  it('closing with a draft asks first; staying keeps it, leaving drops it', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    await act(async () => { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })) })
    expect(closed).toBe(0)
    expect(dialog()?.querySelector('h2')?.textContent).toBe('Kaydedilmemiş Değişiklikler Var')
    expect(dialog()?.textContent).toContain('Kapatırsanız 1 değişiklik silinir.')
    await click(dialogButton('Düzenlemeye Dön'))
    expect(dialog()).toBeNull()
    expect(bar()?.textContent).toContain('1 değişiklik kaydedilmedi')
    await act(async () => { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })) })
    await click(dialogButton('Sil ve Kapat'))
    expect(closed).toBe(1)
    expect(sent).toEqual([])
  })

  it('a panel price typed in a cell is a draft too: nothing goes out until Kaydet is confirmed', async () => {
    await render('price')
    const sale = document.body.querySelector<HTMLInputElement>('input[aria-label="Bej S satış fiyatı"]')!
    await act(async () => { sale.focus() })
    await type(sale, '460')
    await act(async () => { sale.blur() })
    expect(sent).toEqual([])
    expect(bar()?.textContent).toContain('1 değişiklik kaydedilmedi')
    await click(barButton('Kaydet'))
    expect(sent).toEqual([])
    expect(dialog()?.querySelector('h2')?.textContent).toBe('Fiyat Kaydedilsin mi?')
    expect(dialog()?.textContent).toContain('1 fiyat hücresi değişecek')
    await click(dialogButton('Kaydet'))
    expect(sent.some(call => call.path.endsWith('/default-prices') && call.method === 'PATCH')).toBe(true)
    expect(batches).toEqual([{ key: expect.stringMatching(/^variant-bulk-writes:/), cells: 1 }])
  })

  it('a double click on Kaydet in the dialog saves once', async () => {
    await render('price')
    const sale = document.body.querySelector<HTMLInputElement>('input[aria-label="Bej S satış fiyatı"]')!
    await type(sale, '460')
    await click(barButton('Kaydet'))
    const confirm = dialogButton('Kaydet')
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
    expect(bar()?.textContent).toContain('1 değişiklik kaydedilmedi')
    await click(barButton('Kaydet'))
    expect(sent).toEqual([])
    expect(dialog()?.textContent).toContain('1 kanalda Özel Fiyat seçimi değişecek')
    await click(dialogButton('Kaydet'))
    expect(sent.map(call => [call.path, call.method])).toEqual([['/channel-offers/panel-price-follow', 'PUT']])
    expect(toggle.checked).toBe(false)
    expect(bar()?.textContent).toContain('1 kanalda Özel Fiyat seçimi kaydedildi')
  })

  it('keeps a draft when the edited value changes, marking the dropdown that holds it', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    expect(valueTrigger().querySelector('.rr-mx-dot')).not.toBeNull()
    await pickValue('Panel', 'Satış')
    expect(document.body.querySelector('input[aria-label$="stok"]')).toBeNull()
    expect(bar()?.textContent).toContain('1 değişiklik kaydedilmedi')
    await pickValue('Stok')
    expect(stockBox('SKU-1').value).toBe('9')
    expect(sent).toEqual([])
  })

  it('Uygula sits at the end of the value row, is off while the boxes are empty and only writes drafts; there is one Kaydet', async () => {
    await render(); await selectAll()
    const apply = document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!
    expect(apply.textContent).toBe('Uygula')
    expect(apply.closest('.rr-qe-applyrow')).not.toBeNull()
    expect(apply.disabled).toBe(true)
    await type(document.body.querySelector<HTMLInputElement>('input[placeholder="Miktar"]')!, '7')
    expect(apply.disabled).toBe(false)
    await click(apply)
    expect(sent).toEqual([])
    expect(bar()?.textContent).toContain('2 hücre taslak oldu')
    expect(document.body.querySelectorAll('button.rv-draftbar-save')).toHaveLength(1)
    expect(document.body.textContent).not.toContain('Tümüne Uygula')
    expect(document.body.querySelector('.rv-draftbar')).toBeNull()
  })

  it('adding stock twice adds twice: add works on the cell’s draft, not on the saved stock', async () => {
    await render(); await selectAll()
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
    await render('price'); await selectAll()
    const applyValue = async (row: string, value: string) => {
      await pickValue('Panel', row)
      await type(document.body.querySelector<HTMLInputElement>(`.rr-qe-applyrow input[aria-label="${row === 'Satış' ? 'Satış' : 'Liste'} Fiyatı (₺)"]`)!, value)
      await click(document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!)
    }
    await applyValue('Liste', '800')
    await applyValue('Satış', '700')
    expect(document.body.textContent).not.toContain('liste fiyatı satış fiyatından küçük olamaz')
    await pickValue('Panel', 'Liste')
    expect(document.body.querySelector<HTMLInputElement>('input[aria-label="Bej S liste fiyatı"]')!.value).toContain('800')
    await pickValue('Panel', 'Satış')
    expect(document.body.querySelector<HTMLInputElement>('input[aria-label="Bej S satış fiyatı"]')!.value).toContain('700')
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
  const box = (sku: string, side: 'satış' | 'liste') => document.body.querySelector<HTMLInputElement>(`input[aria-label="${sku === 'SKU-1' ? 'Bej S' : 'Bej XL'} ${side} fiyatı"]`)!
  const stepField = (label: string) => document.body.querySelector<HTMLInputElement>(`.rr-qe-applyrow input[aria-label="${label}"]`)!
  const operation = async (label: string) => {
    await act(async () => { document.body.querySelector<HTMLButtonElement>('button[aria-label^="İşlem"]')!.click() })
    await act(async () => { Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent === label)!.click() })
  }
  const apply = () => click(document.body.querySelector<HTMLButtonElement>('button.rr-qe-apply')!); const untick = () => click(document.body.querySelector<HTMLInputElement>('.rr-qe-mirror input')!)
  const saveAll = async () => { await click(barButton('Kaydet')); await click(dialogButton('Kaydet')) }
  const panelWrites = () => (sent as Array<{ path: string; body: Record<string, unknown> }>).filter(call => call.path.endsWith('/default-prices')).map(call => [call.path, call.body.listPrice, call.body.salePrice])

  it('Satış ve Liste Fiyatı shows both prices in each cell, applies both to the selection and saves them in one request', async () => {
    await render('price', [], [priced]); await selectAll()
    await pickValue('Panel', 'Satış ve Liste')
    expect(document.body.querySelector('.rr-mx-pair')).not.toBeNull()
    expect(box('SKU-1', 'satış').value).toBe('450,00')
    expect(box('SKU-1', 'liste').value).toBe('500,00')
    await type(stepField('Satış Fiyatı (₺)'), '725')
    await type(stepField('Liste Fiyatı (₺)'), '900')
    await apply()
    expect([box('SKU-1', 'satış').value, box('SKU-1', 'liste').value, box('SKU-2', 'satış').value, box('SKU-2', 'liste').value]).toEqual(['725,00', '900,00', '725,00', '900,00'])
    expect(bar()?.textContent).toContain('2 hücre taslak oldu')
    await saveAll()
    expect(batches).toHaveLength(1)
    expect(panelWrites()).toEqual([['/variants/v1/default-prices', 900, 725], ['/variants/v2/default-prices', 900, 725]])
  })

  it('in a two-price cell only the changed box is marked, and the keys go down the sizes (Left and Right between the boxes of a size); Enter in either box never applies step 2', async () => {
    await render('price', [], [priced]); await selectAll()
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
    // Down and Enter go to the same box of the next size, Up to the previous one; Left and Right between the two boxes of a row (at the text's edge).
    expect(await press(box('SKU-1', 'satış'), 'ArrowDown')).toEqual({ prevented: true, focus: 'Bej XL satış fiyatı' })
    expect(await press(box('SKU-1', 'liste'), 'Enter')).toEqual({ prevented: true, focus: 'Bej XL liste fiyatı' })
    // The last size of the last colour: Enter is still taken (the window's form is not submitted), the cursor stays.
    expect(await press(box('SKU-2', 'liste'), 'Enter')).toEqual({ prevented: true, focus: 'Bej XL liste fiyatı' })
    expect(await press(box('SKU-2', 'liste'), 'ArrowUp')).toEqual({ prevented: true, focus: 'Bej S liste fiyatı' })
    expect(await press(box('SKU-1', 'satış'), 'ArrowRight')).toEqual({ prevented: true, focus: 'Bej S liste fiyatı' })
    expect(await press(box('SKU-2', 'liste'), 'ArrowLeft')).toEqual({ prevented: true, focus: 'Bej XL satış fiyatı' })
    // Step 2's 725 was not applied (a box not in focus shows its money text).
    expect([box('SKU-1', 'satış').value, box('SKU-2', 'liste').value]).toEqual(['450,00', '520,00'])
    expect(bar()?.textContent).toContain('2 değişiklik kaydedilmedi')
  })

  it('a field left empty leaves that price as it is; the list-not-below-sale check still holds', async () => {
    await render('price', [], [priced]); await selectAll()
    await pickValue('Panel', 'Satış ve Liste')
    await type(stepField('Liste Fiyatı (₺)'), '510')
    await apply()
    expect([box('SKU-1', 'satış').value, box('SKU-1', 'liste').value]).toEqual(['450,00', '510,00'])
    // SKU-2 sells at 470: a 460 list price would be below it.
    await type(stepField('Liste Fiyatı (₺)'), '460')
    await apply()
    expect(document.body.textContent).toContain('liste fiyatı satış fiyatından küçük olamaz')
  })

  // One value a marketplace (no Satış / Liste split): an empty price box keeps that price, whatever the İşlem, once Liste Fiyatına da Uygula is unticked.
  describe('an empty price box keeps its price (one Fiyat value)', () => {
    const again = async () => { sent.length = 0; await act(async () => root.unmount()); await render('price', [], [priced]); await selectAll() }
    it('opens on the panel price with Satış and Liste columns on the card head and no Satış / Liste choice in the list', async () => {
      await render('price', [], [priced]); expect(valueTrigger().textContent).toContain('Panel Fiyatı')
      expect(Array.from(document.body.querySelectorAll('.rr-pc-col')).map(item => item.textContent)).toEqual(['Satış', 'Liste'])
      await act(async () => { valueTrigger().click() })
      expect(Array.from(document.body.querySelectorAll('[role="option"]')).some(option => /Satış|Liste/.test(option.textContent ?? ''))).toBe(false)
    })
    it('a sale price typed in a cell, or Değeri Yaz with one box, leaves the other price as saved', async () => {
      await render('price', [], [priced]); await selectAll()
      await type(box('SKU-1', 'satış'), '460'); await saveAll()
      expect(panelWrites()).toEqual([['/variants/v1/default-prices', 500, 460]])
      await again(); await untick(); await type(stepField('Satış Fiyatı (₺)'), '480'); await apply(); await saveAll()
      expect(panelWrites()).toEqual([['/variants/v1/default-prices', 500, 480], ['/variants/v2/default-prices', 520, 480]])
      await again(); await type(stepField('Liste Fiyatı (₺)'), '900'); await apply(); await saveAll()
      expect(panelWrites()).toEqual([['/variants/v1/default-prices', 900, 450], ['/variants/v2/default-prices', 900, 470]])
    })
    it('Yüzde Artır and Tutar Artır with one box move only that price', async () => {
      await render('price', [], [priced]); await selectAll(); await operation('Yüzde Artır'); await untick()
      await type(stepField('Satış Fiyatı (%)'), '10'); await apply(); await saveAll()
      expect(panelWrites()).toEqual([['/variants/v1/default-prices', 500, 495], ['/variants/v2/default-prices', 520, 517]])
      await again(); await operation('Tutar Artır (₺)'); await type(stepField('Liste Fiyatı (₺)'), '100'); await apply(); await saveAll()
      expect(panelWrites()).toEqual([['/variants/v1/default-prices', 600, 450], ['/variants/v2/default-prices', 620, 470]])
    })
    it('a sale above the list price, or a list under the sale price, is refused with the way to move both', async () => {
      await render('price', [], [priced]); await selectAll(); await untick(); await type(stepField('Satış Fiyatı (₺)'), '600'); await apply()
      const notice = () => document.body.querySelector('.rr-m-foot .rv-draftbar-l1')!.textContent!
      expect(notice()).toContain('liste fiyatı satış fiyatından küçük olamaz')
      expect(notice()).toContain('Satış ve Liste Fiyatı kutularını birlikte doldurun; boş bıraktığınız fiyat değişmez.')
      await type(stepField('Satış Fiyatı (₺)'), ''); await type(stepField('Liste Fiyatı (₺)'), '400'); await apply()
      expect(notice()).toContain('liste fiyatı satış fiyatından küçük olamaz')
      expect([box('SKU-1', 'satış').value, box('SKU-1', 'liste').value, sent.length]).toEqual(['450,00', '500,00', 0])
    })
  })

  it('Yüzde Artır moves each selected variant from its own price, keeping their difference', async () => {
    await render('price', [], [priced]); await selectAll()
    await pickValue('Panel', 'Satış')
    await operation('Yüzde Artır'); await untick()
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
    await render('price', [], [priced]); await selectAll()
    await pickValue('Panel', 'Satış')
    await type(stepField('Satış Fiyatı (₺)'), '500')
    await operation('Yüzde Artır')
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 0)) })
    const field = stepField('Satış Fiyatı (%)')
    expect(field.value).toBe('')
    expect(document.activeElement).toBe(field)
  })

  it('warns before Uygula when an adjustment would double a price or cut it by more than half, and still applies', async () => {
    await render('price', [], [priced]); await selectAll()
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
    await render('price', [], [priced]); await selectAll()
    await pickValue('Panel', 'Satış')
    await operation('Yüzde Artır'); await untick()
    await type(stepField('Satış Fiyatı (%)'), '20')
    await apply()
    const notice = document.body.querySelector('.rr-m-foot .rv-draftbar-l1')!.textContent!
    expect(notice).toContain('liste fiyatı satış fiyatından küçük olamaz')
    expect(notice).toContain('Satış ve Liste Fiyatı kutularını birlikte doldurun; boş bıraktığınız fiyat değişmez.')
    expect(notice).not.toContain('Değer olarak')
  })

  it('Tutar Azalt refuses a cell whose price would reach zero; the others still get theirs', async () => {
    await render('price', [], [priced]); await selectAll()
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
    vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => path === bulkWritesPath ? answerBulkWrites(init, single) as never : single(path, init))
  })

  // BUG 1: only the list price was typed; the sale price is taken as it is stored now, never the value the window opened with.
  it('after a version conflict sends the edited list price with the sale price another user saved meanwhile', async () => {
    await render('price', trendyol, [ownOffer(1, 450)])
    await pickValue('Trendyol', 'Liste')
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="Bej S liste fiyatı"]')!, '550')
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    expect(calls.map(call => [call.path, call.ifMatch, call.body.listPrice, call.body.salePrice])).toEqual([['/channel-offers/o-v1', '"v1"', 550, 450]])
    // Another user raised the sale price to 470; the window reads the list again.
    await redraw([ownOffer(2, 470)])
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    expect(calls.slice(1).map(call => [call.path, call.ifMatch, call.body.listPrice, call.body.salePrice])).toEqual([['/channel-offers/o-v1', '"v2"', 550, 470]])
  })

  it('after a version conflict stops with the validation message when the fresh sale price is above the edited list price', async () => {
    await render('price', trendyol, [ownOffer(1, 450)])
    await pickValue('Trendyol', 'Liste')
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="Bej S liste fiyatı"]')!, '550')
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    await redraw([{ ...ownOffer(2, 600), variants: ownOffer(2, 600).variants.map(item => ({ ...item, platformStatuses: item.platformStatuses!.map(status => ({ ...status, listPrice: 650 })) })) }])
    expect(barButton('Kaydet').disabled).toBe(true)
    expect(bar()?.textContent).toContain('Liste fiyatı satış fiyatından küçük olamaz.')
    await click(barButton('Kaydet'))
    expect(calls).toHaveLength(1)
  })

  it('drops a price draft whose sides all equal the stored prices read again, counting and sending nothing', async () => {
    await render('price', trendyol, [ownOffer(1, 450)])
    await pickValue('Trendyol', 'Satış')
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="Bej S satış fiyatı"]')!, '470')
    expect(bar()?.textContent).toContain('1 değişiklik kaydedilmedi')
    // Another user saved the same 470 meanwhile.
    await redraw([ownOffer(2, 470)])
    expect(bar()?.textContent).toContain('Değişiklik yok')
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
    await click(dialogButton('Kaydet'))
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
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="Bej S satış fiyatı"]')!, '480')
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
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
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="Bej XL satış fiyatı"]')!, '480')
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    expect(calls.map(call => [call.path, call.method, call.ifMatch, call.body.listPrice, call.body.salePrice, call.body.followsPanelPrice])).toEqual([
      ['/variants/v2/default-prices', 'PATCH', '"v1"', 500, 480, undefined],
      ['/channel-offers/x-v2', 'PATCH', '"v3"', 500, 480, true],
    ])
  })
})

// Kaydet and leaving ask in a small dialog above the window (its own backdrop); the window's foot keeps ONE calm line.
describe('ProductQuickEditModal save and leave dialogs', () => {
  const footLine = () => document.body.querySelector<HTMLElement>('.rr-m-foot .rv-draftbar-text-foot')!
  const press = async (key: string, init: KeyboardEventInit = {}, target: EventTarget = document.body) => { await act(async () => { target.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...init })) }) }
  const settle = () => act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
  const pricedOne: Product = { ...product, variants: product.variants.map(item => ({ ...item, defaultListPrice: 500, defaultSalePrice: 450 })) }

  it('Kaydet opens a dialog over the window with its own backdrop, focus on Kaydet, and sends nothing', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    await click(barButton('Kaydet'))
    expect(dialog()).not.toBeNull()
    expect(dialog()!.getAttribute('aria-modal')).toBe('true')
    expect(document.body.querySelectorAll('.rr-layer .rr-overlay')).toHaveLength(2)
    expect(dialog()!.closest('.rr-layer')).not.toBe(document.body.querySelector('.rr-qe-modal')!.closest('.rr-layer'))
    expect(Array.from(dialog()!.querySelectorAll('button')).map(button => button.textContent)).toEqual(['Vazgeç', 'Kaydet'])
    await settle()
    expect(document.activeElement).toBe(dialogButton('Kaydet'))
    expect(sent).toEqual([])
    // the in-place confirmation is gone: the foot keeps its own buttons
    expect(Array.from(bar()!.querySelectorAll('button:not(.rr-qe-bar button)')).map(button => button.textContent)).toEqual(['Vazgeç', 'Kaydet'])
  })

  it('Vazgeç, Esc and a press outside go back to editing with every draft kept', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    for (const way of ['button', 'escape', 'outside'] as const) {
      await click(barButton('Kaydet'))
      expect(dialog()).not.toBeNull()
      if (way === 'button') await click(dialogButton('Vazgeç'))
      else if (way === 'escape') await press('Escape')
      else await act(async () => { dialog()!.parentElement!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true })) })
      expect(dialog()).toBeNull()
      expect(stockBox('SKU-1').value).toBe('9')
      expect(bar()?.textContent).toContain('1 değişiklik kaydedilmedi')
    }
    expect(sent).toEqual([])
    expect(closed).toBe(0)
  })

  it('Enter and Ctrl+Enter save; a second press does not save twice', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    await click(barButton('Kaydet'))
    await act(async () => { dialog()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })); dialog()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })) })
    expect(sent).toHaveLength(1)
    expect(dialog()).toBeNull()
    await type(stockBox('SKU-2'), '5')
    await click(barButton('Kaydet'))
    await press('Enter', { ctrlKey: true }, dialog()!)
    expect(sent).toHaveLength(2)
  })

  it('Enter on Vazgeç is Vazgeç, not a save', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    await click(barButton('Kaydet'))
    await press('Enter', {}, dialogButton('Vazgeç'))
    expect(sent).toEqual([])
  })

  it('names stock, price and mixed saves in the dialog title and in the toast', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    await click(barButton('Kaydet'))
    expect(dialog()!.querySelector('h2')!.textContent).toBe('Stok Kaydedilsin mi?')
    await click(dialogButton('Kaydet'))
    expect(results).toEqual([['Stok Kaydedildi', expect.stringContaining('1 varyantın stoğu'), 'success']])
    await act(async () => root.unmount())
    results.length = 0
    await render('price', [], [pricedOne])
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="Bej S satış fiyatı"]')!, '460')
    await click(barButton('Kaydet'))
    expect(dialog()!.querySelector('h2')!.textContent).toBe('Fiyat Kaydedilsin mi?')
    await click(dialogButton('Kaydet'))
    expect(results[0]).toEqual(['Fiyat Kaydedildi', 'M1 modelinde 1 varyantın satış fiyatı güncellendi.', 'success'])
    await act(async () => root.unmount())
    results.length = 0
    await render('price', [], [pricedOne])
    await pickValue('Stok')
    await type(stockBox('SKU-1'), '9')
    await pickValue('Panel', 'Satış')
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="Bej S satış fiyatı"]')!, '460')
    await click(barButton('Kaydet'))
    expect(dialog()!.querySelector('h2')!.textContent).toBe('Değişiklikler Kaydedilsin mi?')
    await click(dialogButton('Kaydet'))
    expect(results[0][0]).toBe('Değişiklikler Kaydedildi')
  })

  it('a price jump is named in the dialog in the warning tone', async () => {
    await render('price', [], [pricedOne])
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="Bej S satış fiyatı"]')!, '100')
    await click(barButton('Kaydet'))
    const warn = dialog()!.querySelectorAll('.rv-draftbar-warn')
    expect(warn).toHaveLength(1)
    expect(warn[0].textContent).toContain('Yarıdan Fazla Düşüyor')
  })

  it('a failed save closes the dialog, keeps the drafts and says so in red on one line with the full text as tooltip', async () => {
    const { ApiRequestError } = await import('../../../shared/api')
    vi.mocked(hubApi).mockImplementation(async () => { throw new ApiRequestError('Stok başka bir işlemle değişti.', 409, 'STOCK_CHANGED') })
    await render()
    await type(stockBox('SKU-1'), '9')
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    expect(dialog()).toBeNull()
    expect(stockBox('SKU-1').value).toBe('9')
    expect(footLine().classList.contains('rv-draftbar-warn')).toBe(true)
    expect(footLine().querySelector('small')).toBeNull()
    expect(footLine().textContent).toMatch(/^Başarısız:/)
    expect(footLine().querySelector('span')!.title).toBe(footLine().textContent)
    expect(results[0][0]).toBe('Hızlı Düzenleme Tamamlanamadı')
    expect(results).toHaveLength(1)
  })

  it('the foot says one thing at a time: none, unsaved, problem, saving, saved with a tick until the next edit', async () => {
    await render()
    expect(footLine().textContent).toBe('Değişiklik yok. Toplu uygulamak için en az iki varyant seçin.')
    await type(stockBox('SKU-1'), '9')
    expect(footLine().textContent).toBe('1 değişiklik kaydedilmedi')
    await type(stockBox('SKU-1'), '-2')
    expect(footLine().textContent).toContain('sıfır veya pozitif')
    expect(footLine().classList.contains('rv-draftbar-warn')).toBe(true)
    await type(stockBox('SKU-1'), '9')
    await click(barButton('Kaydet'))
    await click(dialogButton('Kaydet'))
    expect(footLine().textContent).toBe('1 varyantın stoğu kaydedildi')
    expect(footLine().classList.contains('rv-draftbar-ok')).toBe(true)
    expect(footLine().querySelector('small')).toBeNull()
    await type(stockBox('SKU-2'), '5')
    expect(footLine().textContent).toBe('1 değişiklik kaydedilmedi')
    expect(footLine().classList.contains('rv-draftbar-ok')).toBe(false)
  })

  it('leaving with drafts asks in a dialog; Düzenlemeye Dön keeps them, Sil ve Kapat drops them and closes', async () => {
    await render()
    await type(stockBox('SKU-1'), '9')
    await click(barButton('Vazgeç'))
    expect(stockBox('SKU-1').value).toBe('3')
    await type(stockBox('SKU-1'), '9')
    await press('Escape')
    expect(dialog()!.querySelector('h2')!.textContent).toBe('Kaydedilmemiş Değişiklikler Var')
    expect(Array.from(dialog()!.querySelectorAll('button')).map(button => button.textContent)).toEqual(['Düzenlemeye Dön', 'Sil ve Kapat'])
    expect(dialogButton('Sil ve Kapat').classList.contains('rr-danger')).toBe(true)
    await settle()
    expect(document.activeElement).toBe(dialogButton('Düzenlemeye Dön'))
    await press('Enter', {}, dialogButton('Düzenlemeye Dön'))
    expect(closed).toBe(0)
    await press('Escape')
    expect(dialog()).toBeNull()
    await press('Escape')
    await click(dialogButton('Sil ve Kapat'))
    expect(closed).toBe(1)
  })
})
