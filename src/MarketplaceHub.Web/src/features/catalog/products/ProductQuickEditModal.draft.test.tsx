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
import { quickEditDraftValues, type QuickEditDraftChange, type QuickEditDraftRow } from './quick-edit-draft'
import { applyQuickEditDraft } from './quick-edit-draft-apply'

const row = (
  key: string,
  color: string,
  size: string,
  values: Partial<QuickEditDraftRow> = {}
): QuickEditDraftRow => (
  { key, optionSignature: `Renk:${color}|Beden:${size}`, options: { Renk: color, Beden: size }, sku: `SKU-${key}`, barcode: '', stock: 3, salePrice: 100, listPrice: 120, costPrice: null, ...values }
)
const rows = [row('b-s', 'Bej', 'S'), row('b-xl', 'Bej', 'XL'), row('s-s', 'Siyah', 'S', { costPrice: 40 })]
const noBulk = { listPrice: '', salePrice: '', costPrice: '', stockAction: 'SET' as const, stockAmount: '' }
const cells = (list = rows) => Object.fromEntries(list.map(item => [item.key, quickEditDraftValues(item)]))

describe('applyQuickEditDraft', () => {
  it('gives the bulk values to the ticked rows only and returns just the rows that changed', () => {
    const result = applyQuickEditDraft(rows, cells(), new Set(['b-s', 'b-xl']), { listPrice: '250', salePrice: '199,90', costPrice: '80', stockAction: 'ADD', stockAmount: '2' })
    expect(result).toEqual({ ok: true, changes: [
      { key: 'b-s', stock: 5, listPrice: 250, salePrice: 199.9, costPrice: 80 },
      { key: 'b-xl', stock: 5, listPrice: 250, salePrice: 199.9, costPrice: 80 }
    ] })
  })

  it('takes a cell typed by hand, with a decimal comma, and leaves an untouched row out', () => {
    const typed = cells(); typed['s-s'] = { ...typed['s-s'], costPrice: '45,5', stock: '9' }
    expect(applyQuickEditDraft(rows, typed, new Set(), noBulk)).toEqual({ ok: true, changes: [{ key: 's-s', stock: 9, listPrice: 120, salePrice: 100, costPrice: 45.5 }] })
  })

  it('refuses a list price below the sale price, a zero price and a stock below zero, naming the variant', () => {
    expect(applyQuickEditDraft(rows, cells(), new Set(['b-s']), { ...noBulk, salePrice: '150' }, item => item.sku)).toEqual({ ok: false, message: 'SKU-b-s: liste fiyatı satış fiyatından küçük olamaz.' })
    expect(applyQuickEditDraft(rows, cells(), new Set(['b-s']), { ...noBulk, salePrice: '0' })).toMatchObject({ ok: false })
    expect(applyQuickEditDraft(rows, cells(), new Set(['b-s']), { ...noBulk, stockAction: 'SUBTRACT', stockAmount: '4' })).toMatchObject({ ok: false, message: expect.stringContaining('sıfırın altına') })
  })

  it('keeps an emptied cost unknown (null), never 0', () => {
    const typed = cells(); typed['s-s'] = { ...typed['s-s'], costPrice: '' }
    expect(applyQuickEditDraft(rows, typed, new Set(), noBulk)).toEqual({ ok: true, changes: [{ key: 's-s', stock: 3, listPrice: 120, salePrice: 100, costPrice: null }] })
  })
})

let container: HTMLDivElement
let root: Root

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  vi.mocked(hubApi).mockClear()
  container = document.createElement('div')
  document.body.append(container)
})

afterEach(() => {
  act(() => root?.unmount())
  container.remove()
})

async function click(element: HTMLElement) { await act(async () => { element.click() }) }
async function type(input: HTMLInputElement, value: string) {
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}
async function pickValue(name: string) {
  await act(async () => { document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!.click() })
  await act(async () => { Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.startsWith(name))!.click() })
}
const field = (label: string) => Array.from(document.body.querySelectorAll('label.rr-fld')).find(item => item.querySelector('small')?.textContent === label)!.querySelector('input')!

describe('ProductQuickEditModal opened from the product editor', () => {
  it('applies to the editor rows without calling the server, and shows Maliyet', async () => {
    const onApply = vi.fn<(changes: QuickEditDraftChange[]) => void>()
    const onClose = vi.fn()
    root = createRoot(container)
    await act(async () => { root.render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><ProductQuickEditModal onClose={onClose} draft={{ title: 'Gömlek', modelCode: 'MZ070', rows, onApply }} /></MemoryRouter></QueryClientProvider>) })

    expect(document.body.textContent).toContain('Model Kodu: MZ070')
    expect(document.body.textContent).not.toContain('Fiyat Kanalı')
    await click(document.body.querySelector<HTMLInputElement>('input[aria-label="Bej rengindeki tüm varyantları seç"]')!)
    // One value shows at a time (named in the band above the sizes); what was typed for the others is kept and applied together.
    expect(Array.from(document.body.querySelector('.rr-pc-card')!.querySelectorAll('.rr-pc-col')).map(item => item.textContent)).toEqual(['Stok'])
    await type(field('Miktar (Adet)'), '8')
    await pickValue('Fiyat')
    expect(Array.from(document.body.querySelector('.rr-pc-card')!.querySelectorAll('.rr-pc-col')).map(item => item.textContent)).toEqual(['Satış', 'Liste'])
    await type(field('Satış Fiyatı (₺)'), '150')
    await type(field('Liste Fiyatı (₺)'), '180')
    await pickValue('Maliyet')
    expect(Array.from(document.body.querySelector('.rr-pc-card')!.querySelectorAll('.rr-pc-col')).map(item => item.textContent)).toEqual(['Maliyet'])
    await type(field('Maliyet (₺)'), '70')
    // A hand-typed cell is applied too; the tabs name the editable values.
    await act(async () => { document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!.click() })
    expect(Array.from(document.body.querySelectorAll('[role="option"]')).map(item => item.textContent)).toEqual(['Stok', 'Maliyet', 'Fiyat'])
    await act(async () => { document.body.querySelector<HTMLElement>('[role="option"]')!.click() })
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label="Siyah S stok"]')!, '11')
    await click(Array.from(document.body.querySelectorAll<HTMLButtonElement>('button[type="submit"]')).find(item => item.textContent === 'Varyantlara Uygula')!)

    expect(onApply).toHaveBeenCalledWith([
      { key: 'b-s', stock: 8, listPrice: 180, salePrice: 150, costPrice: 70 },
      { key: 'b-xl', stock: 8, listPrice: 180, salePrice: 150, costPrice: 70 },
      { key: 's-s', stock: 11, listPrice: 120, salePrice: 100, costPrice: 40 }
    ])
    expect(onClose).toHaveBeenCalled()
    expect(hubApi).not.toHaveBeenCalled()
  })

  it('applies the values to every row when no variant is ticked', async () => {
    const onApply = vi.fn()
    root = createRoot(container)
    await act(async () => {
      root.render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><ProductQuickEditModal onClose={() => undefined} draft={{ title: 'Gömlek', modelCode: 'MZ070', rows, onApply }} /></MemoryRouter></QueryClientProvider>)
    })
    expect(document.body.querySelector('.rr-note')?.textContent).toContain('Seçim yok: 3 varyantın tümüne')
    await pickValue('Maliyet')
    await type(field('Maliyet (₺)'), '55')
    await click(Array.from(document.body.querySelectorAll<HTMLButtonElement>('button[type="submit"]')).find(item => item.textContent === 'Varyantlara Uygula')!)
    expect(onApply).toHaveBeenCalledWith(rows.map(item => ({ key: item.key, stock: 3, listPrice: 120, salePrice: 100, costPrice: 55 })))
  })

  it('keeps the window open and applies nothing when a value breaks a rule', async () => {
    const onApply = vi.fn()
    root = createRoot(container)
    await act(async () => {
      root.render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><ProductQuickEditModal onClose={() => undefined} draft={{ title: 'Gömlek', modelCode: 'MZ070', rows, onApply }} /></MemoryRouter></QueryClientProvider>)
    })
    await click(document.body.querySelector<HTMLInputElement>('input[aria-label="Bej rengindeki tüm varyantları seç"]')!)
    await pickValue('Fiyat')
    await type(field('Satış Fiyatı (₺)'), '500')
    await click(Array.from(document.body.querySelectorAll<HTMLButtonElement>('button[type="submit"]')).find(item => item.textContent === 'Varyantlara Uygula')!)
    expect(onApply).not.toHaveBeenCalled()
    expect(document.body.querySelector('.rr-m-foot .rr-qe-result')?.textContent).toContain('liste fiyatı satış fiyatından küçük olamaz')
  })
})

describe('the editor window with marketplace prices', () => {
  const offers: Record<string, { list: string; sale: string }> = { 'b-s': { list: '180', sale: '150' }, 'b-xl': { list: '180', sale: '150' } }
  type Channels = NonNullable<import('./ProductQuickEditModal').QuickEditDraft['channels']>
  const channels = (custom: boolean, toggle = vi.fn()): Channels => [{ connectionId: 'c-ty', name: 'Trendyol', platformCode: 'TRENDYOL', takesListPrice: true, custom, onToggleCustom: toggle }]
  async function mount(extra: Partial<import('./ProductQuickEditModal').QuickEditDraft>) {
    root = createRoot(container)
    const onApplyChannelPrices = vi.fn()
    await act(async () => {
      root.render(<QueryClientProvider client={
        new QueryClient()
      }>
        <MemoryRouter><ProductQuickEditModal onClose={() => undefined} draft={{ title: 'Gömlek', modelCode: 'MZ070', rows, onApply: () => undefined, channelPrice: key => offers[key] ?? null, onApplyChannelPrices, ...extra }} /></MemoryRouter>
      </QueryClientProvider>)
    })
    return onApplyChannelPrices
  }

  it('lists a marketplace as one flat row (its logo, no heading) and names it in the band', async () => {
    await mount({ channels: channels(true) })
    await act(async () => { document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!.click() })
    // One flat row a marketplace, no headings and no Satış / Liste split.
    expect(document.body.querySelector('.pm-pop > .rr-opt-group')).toBeNull()
    expect(Array.from(document.body.querySelectorAll('[role="option"]')).map(item => item.textContent)).toEqual(['Stok', 'Maliyet', 'Fiyat', 'Trendyol Fiyatı'])
    await act(async () => { Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.startsWith('Trendyol'))!.click() })
    expect(Array.from(document.body.querySelector('.rr-pc-card')!.querySelectorAll('.rr-pc-col')).map(item => item.textContent)).toEqual(['Satış', 'Liste'])
  })

  it('shows a marketplace that follows the panel price read-only, with the card-level Özel Fiyat switch beside it', async () => {
    const toggle = vi.fn()
    await mount({ channels: channels(false, toggle) })
    await act(async () => { document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!.click() })
    await act(async () => { Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.startsWith('Trendyol'))!.click() })
    expect(document.body.querySelector('.rr-mx-box input[aria-label*="Trendyol"]')).toBeNull()
    expect(document.body.querySelector('.rr-mx-follow')).not.toBeNull()
    expect(document.body.textContent).not.toContain('Tüm varyantlar için')
    await click(document.body.querySelector<HTMLInputElement>('input[aria-label="Trendyol özel fiyat"]')!)
    // The switch is a draft of the window: the editor's own state changes only with Varyantlara Uygula.
    expect(toggle).not.toHaveBeenCalled()
    await click(Array.from(document.body.querySelectorAll<HTMLButtonElement>('button[type="submit"]')).find(item => item.textContent === 'Varyantlara Uygula')!)
    expect(toggle).toHaveBeenCalledTimes(1)
  })

  // Owner, 23 Dec 2026: newly on, the price the marketplace held so far is not shown as the own price, so it is never kept unseen.
  describe('Özel Fiyat newly on', () => {
    const following = { channelPrice: (key: string) => key === 's-s' ? null : { list: '200', sale: '200', follows: true, values: { list: 200, sale: 200 } } }
    const box = (size: string, side = 'satış') => document.body.querySelector<HTMLInputElement>(`input[aria-label="Bej ${size} Trendyol ${side} fiyatı"]`)!
    const hand = () => click(Array.from(document.body.querySelectorAll<HTMLButtonElement>('button[type="submit"]')).find(item => item.textContent === 'Varyantlara Uygula')!)
    async function turnOn() {
      const applied = await mount({ channels: channels(false), ...following })
      await pickValue('Trendyol')
      await click(document.body.querySelector<HTMLInputElement>('input[aria-label="Trendyol özel fiyat"]')!)
      return applied
    }

    it('opens the cells empty and marked, and takes the old price when it is typed', async () => {
      const applied = await turnOn()
      expect([box('S').value, box('S', 'liste').value, box('XL').value]).toEqual(['', '', ''])
      expect(box('S').getAttribute('aria-invalid')).toBe('true')
      await type(box('S'), '200')
      expect(box('S').getAttribute('aria-invalid')).toBeNull()
      await hand()
      expect(applied).toHaveBeenCalledWith([{ rowKey: 'b-s', connectionId: 'c-ty', listPrice: 200, salePrice: 200 }])
    })

    // The store price the product file left waiting (owner, 24 Dec 2026) is in its cell; switched off again it goes.
    it('opens a cell with the price the product file left waiting and hands it over', async () => {
      const applied = await mount({ channels: channels(false), channelPrice: key => { const cell = following.channelPrice(key); return cell && { ...cell, own: key === 'b-s' ? { list: '799', sale: '749' } : null } } })
      await pickValue('Trendyol')
      const flip = () => click(document.body.querySelector<HTMLInputElement>('input[aria-label="Trendyol özel fiyat"]')!)
      await flip()
      expect([box('S').value, box('S', 'liste').value, box('XL').value]).toEqual(['749,00', '799,00', ''])
      await flip()
      expect(box('S')).toBeNull()
      await flip()
      await hand()
      expect(applied).toHaveBeenCalledWith([{ rowKey: 'b-s', connectionId: 'c-ty', listPrice: 799, salePrice: 749 }])
    })

    it('does not take a list price alone, typed in a cell or for all', async () => {
      const applied = await turnOn()
      await type(box('S', 'liste'), '480')
      await hand()
      expect(applied).not.toHaveBeenCalled()
      expect(document.body.querySelector('.rr-m-foot .rr-qe-result')?.textContent).toContain('satış fiyatı')
      await type(box('S', 'liste'), '')
      await type(field('Liste Fiyatı (₺)'), '480')
      await hand()
      expect(applied).not.toHaveBeenCalled()
      expect(document.body.querySelector('.rr-m-foot .rr-qe-result')?.textContent).toContain('satış fiyatını da yazın')
    })

    it('also when the switch was turned on in the editor before the window opened; an untouched mixed store stays as it is', async () => {
      await mount({ channels: channels(true), ...following })
      await pickValue('Trendyol')
      expect(box('S').value).toBe('')
      act(() => root.unmount())
      await mount({ channels: channels(true), channelPrice: key => ({ list: '200', sale: '200', follows: key !== 'b-s' }) })
      await pickValue('Trendyol')
      expect(box('S').value).toBe('200,00')
      expect(box('XL')).toBeNull()
    })
  })

  it('hands a typed marketplace price to the editor as a draft and sends nothing itself', async () => {
    const onApplyChannelPrices = await mount({ channels: channels(true) })
    await act(async () => { document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!.click() })
    await act(async () => { Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.startsWith('Trendyol'))!.click() })
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label$="Trendyol satış fiyatı"]')!, '140')
    await click(Array.from(document.body.querySelectorAll<HTMLButtonElement>('button[type="submit"]')).find(item => item.textContent === 'Varyantlara Uygula')!)
    expect(onApplyChannelPrices).toHaveBeenCalledWith([{ rowKey: 'b-s', connectionId: 'c-ty', listPrice: 180, salePrice: 140 }])
    expect(hubApi).not.toHaveBeenCalled()
  })

  it('ends each read-only price tip as a sentence before the stock code', async () => {
    await mount({ channels: channels(false) })
    await act(async () => { document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!.click() })
    await act(async () => { Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.startsWith('Trendyol'))!.click() })
    const tips = Array.from(document.body.querySelectorAll('.rr-pc-row [title*="Trendyol"]')).map(item => item.getAttribute('title'))
    expect(tips).toEqual([
      'Trendyol panel fiyatını izliyor; kendi fiyatını yazmak için Özel Fiyat’ı açın. SKU-b-s',
      'Trendyol panel fiyatını izliyor; kendi fiyatını yazmak için Özel Fiyat’ı açın. SKU-b-xl',
      'Trendyol: bu varyantın bu pazaryerinde teklifi yok. SKU-s-s'
    ])
  })

  // The option is off for a new product, so the list is picked first and the editor then says the product is unsaved.
  it('says in the cell tip of a new product that the marketplace price is written after saving', async () => {
    const view = (isNewProduct: boolean) => <QueryClientProvider client={client}><MemoryRouter><ProductQuickEditModal onClose={() => undefined} draft={{ title: 'Gömlek', modelCode: 'MZ070', rows, onApply: () => undefined, channelPrice: key => offers[key] ?? null, channels: channels(true), isNewProduct }} /></MemoryRouter></QueryClientProvider>
    const client = new QueryClient()
    root = createRoot(container)
    await act(async () => { root.render(view(false)) })
    await pickValue('Trendyol')
    await act(async () => { root.render(view(true)) })
    expect(Array.from(document.body.querySelectorAll('.rr-pc-row .rr-mx-follow')).map(item => item.getAttribute('title'))).toContain('Önce ürünü kaydedin: pazaryeri fiyatı kayıttan sonra yazılır. SKU-b-s')
  })

  it('says of a following variant of a mixed marketplace that its Özel Fiyat is off', async () => {
    await mount({ channels: channels(true), channelPrice: key => offers[key] ? { ...offers[key], follows: key === 'b-s' } : null })
    await pickValue('Trendyol')
    expect(Array.from(document.body.querySelectorAll('.rr-pc-row [title^="Trendyol: bu varyantın Özel"]')).map(item => item.getAttribute('title')))
      .toEqual(['Trendyol: bu varyantın Özel Fiyatı kapalı, panel fiyatıyla satılır. SKU-b-s'])
  })

  it('switches the marketplace off for a new product, saying to save first', async () => {
    await mount({ channels: channels(true), isNewProduct: true })
    await act(async () => { document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!.click() })
    const option = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="option"]')).filter(item => item.textContent?.includes('Önce ürünü kaydedin'))
    expect(option.length).toBeGreaterThan(0)
    expect(option.every(item => item.disabled)).toBe(true)
  })

  it('reads a typed 1.250 as 1250 everywhere: the draft carries 1250, never 1.25', async () => {
    const onApplyChannelPrices = await mount({ channels: channels(true) })
    await act(async () => { document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!.click() })
    await act(async () => { Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.startsWith('Trendyol'))!.click() })
    await type(document.body.querySelector<HTMLInputElement>('input[aria-label$="Trendyol liste fiyatı"]')!, '1.250')
    await click(Array.from(document.body.querySelectorAll<HTMLButtonElement>('button[type="submit"]')).find(item => item.textContent === 'Varyantlara Uygula')!)
    expect(onApplyChannelPrices).toHaveBeenCalledWith([{ rowKey: 'b-s', connectionId: 'c-ty', listPrice: 1250, salePrice: 150 }])
  })

  it('reads the typed forms of a price alike: 1.250,50, 1250,5, spaces and a trailing comma', async () => {
    for (const [typed, expected] of [['1.250,50', 1250.5], ['1250,5', 1250.5], [' 799 ', 799]] as const) {
      const onApplyChannelPrices = await mount({ channels: channels(true) })
      await act(async () => { document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!.click() })
      await act(async () => { Array.from(document.body.querySelectorAll<HTMLElement>('[role="option"]')).find(item => item.textContent?.startsWith('Trendyol'))!.click() })
      await type(document.body.querySelector<HTMLInputElement>('input[aria-label$="Trendyol liste fiyatı"]')!, typed)
      await click(Array.from(document.body.querySelectorAll<HTMLButtonElement>('button[type="submit"]')).find(item => item.textContent === 'Varyantlara Uygula')!)
      expect(onApplyChannelPrices.mock.calls[0]?.[0]?.[0]?.listPrice).toBe(expected)
      act(() => root.unmount()); container.innerHTML = ''
    }
  })

})
