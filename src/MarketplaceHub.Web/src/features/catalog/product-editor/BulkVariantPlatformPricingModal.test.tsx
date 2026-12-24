import { act, type ComponentProps } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { BulkVariantPlatformPricingModal } from './ProductEditorPages'

// Y2 of the 2 Nov 2026 review: the "Pazaryeri Fiyatları" window lost every typed price on the next render, because the
// caller's marketplace list (or the sorted copy of it) was a new array each time and reset the drafts.

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

type Props = ComponentProps<typeof BulkVariantPlatformPricingModal>
const row = { key: 'v1', optionSignature: 'Renk:Kırmızı', options: { Renk: 'Kırmızı' }, attributeValueIds: {}, sku: 'RYP-1', barcode: 'B1', stock: 3, salePrice: 90, listPrice: 100, costPrice: null, mediaRefs: [] } as Props['row']
const rows = [row]
const savedDrafts = {}
// A fresh list on every render, the marketplaces out of the panel's order, as the editor can pass them.
const platforms = () => [
  { platform: 'Shopify', platformCode: 'SHOPIFY', isLinked: true, connectionId: 'sh', listPrice: 100, salePrice: 90 },
  { platform: 'Trendyol', platformCode: 'TRENDYOL', isLinked: true, connectionId: 'ty', listPrice: 100, salePrice: 90 }
]

let container: HTMLElement
let root: Root

beforeEach(() => {
  container = document.createElement('main')
  document.body.append(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

function render(onSave = vi.fn(), title = 'Elbise', onClose = vi.fn()) {
  act(() => {
    root.render(<BulkVariantPlatformPricingModal row={
      row
    }
      rows={
      rows
    }
      platforms={
      platforms()
    }
      savedDrafts={
      savedDrafts
    }
      productName={
      title
    }
      modelCode="RYP"
      filterGroups={
      []
    }
      matchesFilterValue={
      () => true
    }
      saving={
      false
    }
      onClose={onClose}
      onSave={
      onSave
    } />)
  })
}

function type(input: HTMLInputElement, value: string) {
  const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!
  act(() => {
    setter.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}

const saveButton = () => [...document.querySelectorAll<HTMLButtonElement>('footer button')].find(button => button.textContent === 'Kaydet')!

describe('BulkVariantPlatformPricingModal', () => {
  // L40-6: typed prices went with Esc, the × and Vazgeç without a word.
  it('asks before Vazgeç, × or Esc throws typed prices away, and closes at once when none is typed', async () => {
    const onClose = vi.fn()
    render(vi.fn(), 'Elbise', onClose)
    const footButton = (root: ParentNode, label: string) => [...root.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === label)!
    const question = () => document.querySelector('.rv-confirm-dialog')
    await act(async () => footButton(document.querySelector('.variant-platform-pricing-modal footer')!, 'Vazgeç').click())
    expect(onClose).toHaveBeenCalledTimes(1)
    type(document.querySelector<HTMLInputElement>('input[aria-label="Renk: Kırmızı Trendyol satış fiyatı"]')!, '85')
    const ways = [
      () => footButton(document.querySelector('.variant-platform-pricing-modal footer')!, 'Vazgeç').click(),
      () => document.querySelector<HTMLButtonElement>('.variant-platform-pricing-modal .modal-close')!.click(),
      () => { document.querySelector('.variant-platform-pricing-modal')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) }
    ]
    for (const way of ways) {
      await act(async () => way())
      expect(question()!.textContent).toContain('Yazdığınız Fiyatlar Silinsin mi?')
      await act(async () => footButton(question()!, 'Vazgeç').click())
      expect(question()).toBeNull()
    }
    expect(onClose).toHaveBeenCalledTimes(1)
    await act(async () => ways[1]())
    await act(async () => footButton(question()!, 'Sil ve Kapat').click())
    expect(onClose).toHaveBeenCalledTimes(2)
  })

  it('keeps a typed price across renders and enables Kaydet', () => {
    const onSave = vi.fn()
    render(onSave)
    const input = document.querySelector<HTMLInputElement>('input[aria-label="Renk: Kırmızı Trendyol satış fiyatı"]')!
    expect(input.value).toBe('90')
    expect(saveButton().disabled).toBe(true)
    type(input, '85')
    // The caller renders again with an equal but new marketplace list.
    render(onSave, 'Elbise Yeni')
    render(onSave, 'Elbise Yeni 2')
    expect(document.querySelector<HTMLInputElement>('input[aria-label="Renk: Kırmızı Trendyol satış fiyatı"]')!.value).toBe('85')
    expect(saveButton().disabled).toBe(false)
    act(() => saveButton().click())
    expect(onSave).toHaveBeenCalledWith({ 'v1:TRENDYOL:ty': { listPrice: 100, salePrice: 85 } })
  })

  it('clears only the saved cell when the rows come back after one price of many was written', () => {
    const onSave = vi.fn()
    const twoPlatforms = platforms()
    const draw = (currentRows: Props['rows']) => act(() => {
      root.render(<BulkVariantPlatformPricingModal row={
        currentRows[0]
      }
        rows={
        currentRows
      }
        platforms={
        twoPlatforms
      }
        savedDrafts={
        savedDrafts
      }
        productName="Elbise"
        modelCode="RYP"
        filterGroups={
        []
      }
        matchesFilterValue={
        () => true
      }
        saving={
        false
      }
        onClose={
        vi.fn()
      }
        onSave={
        onSave
      } />)
    })
    const withStatuses = (shopifySale: number) => [{ ...row, platformStatuses: [{ ...twoPlatforms[0], salePrice: shopifySale }, { ...twoPlatforms[1] }] }] as Props['rows']
    draw(withStatuses(90))
    const trendyol = () => document.querySelector<HTMLInputElement>('input[aria-label="Renk: Kırmızı Trendyol satış fiyatı"]')!
    const shopify = () => document.querySelector<HTMLInputElement>('input[aria-label="Renk: Kırmızı Shopify satış fiyatı"]')!
    type(shopify(), '80')
    type(trendyol(), '85')
    // Shopify's offer was written (its row now holds 80); Trendyol's failed and its row still holds 90.
    draw(withStatuses(80))
    expect(shopify().value).toBe('80')
    expect(trendyol().value).toBe('85')
    act(() => saveButton().click())
    expect(onSave).toHaveBeenCalledWith({ 'v1:TRENDYOL:ty': { listPrice: 100, salePrice: 85 } })
  })

  // Review of 24 Nov 2026: after a refused write the rows are read again; the side not typed takes the price stored now,
  // never the value the window opened with (that undid another user's price).
  it('after the rows are read again sends a typed list price with the sale price stored now', () => {
    const onSave = vi.fn()
    const twoPlatforms = platforms()
    const draw = (currentRows: Props['rows']) => act(() => {
      root.render(<BulkVariantPlatformPricingModal row={
        currentRows[0]
      }
        rows={
        currentRows
      }
        platforms={
        twoPlatforms
      }
        savedDrafts={
        savedDrafts
      }
        productName="Elbise"
        modelCode="RYP"
        filterGroups={
        []
      }
        matchesFilterValue={
        () => true
      }
        saving={
        false
      }
        onClose={
        vi.fn()
      }
        onSave={
        onSave
      } />)
    })
    const withTrendyolSale = (sale: number) => [{ ...row, platformStatuses: [{ ...twoPlatforms[0] }, { ...twoPlatforms[1], salePrice: sale }] }] as Props['rows']
    draw(withTrendyolSale(90))
    type(document.querySelector<HTMLInputElement>('input[aria-label="Renk: Kırmızı Trendyol liste fiyatı"]')!, '120')
    // Another user saved 95 as Trendyol's sale price; the rows come back with it.
    draw(withTrendyolSale(95))
    expect(document.querySelector<HTMLInputElement>('input[aria-label="Renk: Kırmızı Trendyol satış fiyatı"]')!.value).toBe('95')
    act(() => saveButton().click())
    expect(onSave).toHaveBeenCalledWith({ 'v1:TRENDYOL:ty': { listPrice: 120, salePrice: 95 } })
  })

  it('shows the marketplaces in the panel order', () => {
    render()
    const heads = [...document.querySelectorAll('.variant-platform-pricing-matrix-head strong')].map(item => item.textContent)
    expect(heads[0]).toBe('Trendyol')
    expect(heads.at(-1)).toBe('Shopify')
  })

  it('writes the column heads as they are, never in capitals', () => {
    render()
    const heads = [...document.querySelectorAll<HTMLElement>('.variant-platform-pricing-matrix-head')]
    expect(heads.at(-1)?.textContent).toBe('ShopifySatış Fiyatı')
    expect(heads.every(head => head.style.textTransform === 'none')).toBe(true)
  })

  it('reads a variant by its values only and narrows the columns by Platform and Fiyat Türü', () => {
    render()
    expect(document.querySelector('.variant-platform-pricing-matrix-row-label strong')!.textContent).toBe('Kırmızı')
    const filters = [...document.querySelectorAll('.variant-platform-pricing-filter-grid .variant-filter-field small')].map(item => item.textContent)
    expect(filters).toEqual(['Platform', 'Fiyat Türü'])
    const open = (index: number) => act(() => document.querySelectorAll<HTMLButtonElement>('.variant-platform-pricing-filter-grid button.variant-filter-select-trigger')[index].click())
    const choose = (label: string) => act(() => [...document.querySelectorAll<HTMLElement>('.variant-filter-dropdown-menu [role="option"]')].find(item => item.textContent?.trim() === label)!.click())
    open(0); choose('Trendyol')
    open(1); choose('Satış Fiyatı')
    const heads = [...document.querySelectorAll('.variant-platform-pricing-matrix-head')].map(item => item.textContent)
    expect(heads).toEqual(['TrendyolSatış Fiyatı'])
    expect(document.querySelector('input[aria-label="Renk: Kırmızı Shopify satış fiyatı"]')).toBeNull()
    expect(document.querySelector('input[aria-label="Renk: Kırmızı Trendyol liste fiyatı"]')).toBeNull()
    expect(document.querySelector('input[aria-label="Renk: Kırmızı Trendyol satış fiyatı"]')).not.toBeNull()
  })

  // ORTA-4 (review 23 Nov): on an edited card the window wrote at once, without the editor's confirmation, and read the
  // untouched side "631,104" by the typed rule (NaN), refusing with "Liste fiyatı satış fiyatından küçük olamaz".
  describe('writing at once on an edited card', () => {
    const stored = () => [{ platform: 'Trendyol', platformCode: 'TRENDYOL', isLinked: true, connectionId: 'ty', offerId: 'o1', offerVersion: 3, listPrice: 631.104, salePrice: 631.104 }] as Props['platforms']
    const draw = (onSave: Props['onSave']) => act(() => {
      const storedRows = [{ ...row, platformStatuses: stored() }] as Props['rows']
      root.render(<BulkVariantPlatformPricingModal row={
        storedRows[0]
      }
        rows={
        storedRows
      }
        platforms={
        stored()
      }
        savedDrafts={
        {}
      }
        productName="Elbise"
        modelCode="RYP"
        filterGroups={
        []
      }
        matchesFilterValue={
        () => true
      }
        saving={
        false
      }
        onClose={
        vi.fn()
      }
        onSave={
        onSave
      }
        confirmWrites />)
    })
    const cell = (field: 'liste' | 'satış') => document.querySelector<HTMLInputElement>(`input[aria-label="Renk: Kırmızı Trendyol ${field} fiyatı"]`)!
    const confirmButton = () => [...document.querySelectorAll<HTMLButtonElement>('.price-jump-confirm-modal button')].find(button => button.textContent === 'Onayla ve Kaydet')

    it('keeps an untouched 631.104 side as the stored number and asks first', () => {
      const onSave = vi.fn()
      draw(onSave)
      expect(cell('liste').value).toBe('631,104')
      type(cell('satış'), '600')
      act(() => saveButton().click())
      expect(onSave).not.toHaveBeenCalled()
      expect(document.querySelector('.price-jump-confirm-modal')?.textContent).toContain('1 pazaryeri fiyatı hemen pazaryerine yazılacak.')
      act(() => confirmButton()!.click())
      expect(onSave).toHaveBeenCalledWith({ 'v1:TRENDYOL:ty': { listPrice: 631.104, salePrice: 600 } })
    })

    it('names a price falling below half in the confirmation', () => {
      const onSave = vi.fn()
      draw(onSave)
      type(cell('satış'), '63,10')
      act(() => saveButton().click())
      expect(document.querySelector('.price-jump-confirm-modal')?.textContent).toContain('1 Varyantın Fiyatı Yarıdan Fazla Düşüyor: 631,10 → 63,10')
    })

    it('refuses an unreadable price with its real reason and marks the cell, writing nothing', () => {
      const onSave = vi.fn()
      draw(onSave)
      type(cell('satış'), '1.25')
      act(() => saveButton().click())
      expect(onSave).not.toHaveBeenCalled()
      expect(document.querySelector('.price-jump-confirm-modal')).toBeNull()
      expect(cell('satış').getAttribute('aria-invalid')).toBe('true')
      expect(document.querySelector('footer [role="alert"]')?.textContent).toContain('1.250,50 biçiminde yazın')
      expect(document.querySelector('footer [role="alert"]')?.textContent).not.toContain('küçük olamaz')
    })
  })
})
