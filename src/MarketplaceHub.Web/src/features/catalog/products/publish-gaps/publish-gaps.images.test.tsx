import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { testConnection } from '../../../../test/connection'

vi.mock('../../../../shared/api', async original => (await import('../../../../test/publish-gaps-family')).familyApi(await original<typeof import('../../../../shared/api')>()))

// The product's own form has its tests (ProductEditorWindow.test.tsx); here only which product and field it opens on, and its closing after a save.
vi.mock('../../product-editor/ProductEditorWindow', () => ({
  default: ({ productId, field, onClose }: { productId: string; field: string; onClose: (saved: boolean) => void }) =>
    <div role="dialog" aria-modal="true" className="editor-window" data-place={`${productId}:${field}`}><button type="button" onClick={() => onClose(true)}>Kaydedip Kapat</button></div>
}))

import { queryKeys } from '../../../../shared/api/query-keys'
import { cardIds, family, picture, resetFamily } from '../../../../test/publish-gaps-family'
import { WithToasts, panel, step, toasts } from '../../../../test/publish-gaps-ui'
import { settleWhileBusy } from '../../../../test/render'
import { BulkPublishDialog } from '../BulkPublishDialog'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

// "Görsel Ata" of "Eksikleri Gider" (the store's "Varyant Görselleri" step): MZ067-05's ten colour cards are selected for Hepsiburada; the six variants of Kahverengi and Mavi,
// whose cards hold no picture, would go out with none (publish-gaps-family.ts).
const stores = [testConnection({ id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada Mağaza', status: 'ACTIVE' })]
let main: HTMLElement
let root: Root
let client: QueryClient

beforeEach(() => {
  resetFamily(); toasts.length = 0
  main = document.createElement('main'); document.body.append(main); root = createRoot(main)
})
afterEach(() => { act(() => root.unmount()); main.remove() })

const settle = () => settleWhileBusy(client, 8, 5)
async function open(role = 'OWNER') {
  await Promise.all([import('../BulkPublishPlatformCard'), import('./PublishGapsTab'), import('./VariantImageWindow')])
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role })
  const ids = cardIds()
  await act(async () => {
    root.render(<QueryClientProvider client={client}><WithToasts>
      <BulkPublishDialog productIds={ids} cardCount={ids.length} connections={stores} products={[]} onClose={vi.fn()} onDone={vi.fn()} />
    </WithToasts></QueryClientProvider>)
  })
  await settle()
  act(() => document.querySelector<HTMLButtonElement>('[role="tab"][data-tab="gaps"]')!.click())
}
const press = async (element: HTMLElement) => { await act(async () => { element.click() }); await settle() }
const row = (code: string) => panel().querySelector<HTMLElement>(`.pg-image[aria-label="${code}"]`)
const assign = (code: string) => row(code)?.querySelector<HTMLButtonElement>(`button[aria-label="${code}: varyant görsellerini ata"]`) ?? null
const hint = () => step('Varyant Görselleri').querySelector('.pg-step-save small')!.textContent
const picker = () => document.querySelector<HTMLElement>('.variant-media-picker-modal')
const value = () => picker()!.querySelectorAll<HTMLButtonElement>('.category-attribute-select-trigger')[1]
const tile = (url: string) => [...picker()!.querySelectorAll<HTMLButtonElement>('.variant-media-option')].find(item => item.querySelector('img')?.getAttribute('src')?.includes(url.split('/').pop()!))!
const save = () => picker()!.querySelector<HTMLButtonElement>('footer > button:last-child')!
async function chooseValue(label: string) {
  await press(value())
  await press([...document.querySelectorAll<HTMLButtonElement>('.variant-media-bulk-field [role="option"]')].find(option => option.querySelector('span')!.firstChild!.textContent === label)!)
}
const written = () => family.puts.map(put => [put.variantId, put.productId, (put.items as Array<{ url: string }>).map(item => item.url.split('/').pop())])

describe('Eksikleri Gider › Görsel Ata', () => {
  it('counts only the variants that would go out with no picture, as the product page does (live RYP004)', async () => {
    // RYP004: every colour card's pictures are in its gallery and on one size; the other sizes go with the gallery.
    resetFamily({ ryp004: true })
    await open()
    expect(row('RYP004')).toBeNull()
    // MZ067-05: only Kahverengi and Mavi, whose cards hold no picture, lack one; the other colours' unassigned sizes go with their gallery.
    expect(row('MZ067-05')!.textContent).toContain("33 varyantın 6'sında görsel yok")
  })

  it('assigns pictures to a colour without any, on its own colour card, and checks the model again', async () => {
    await open()
    expect(hint()).toBe('Görsel Ata ile burada atanır.')
    await press(assign('MZ067-05')!)
    expect(picker()!.querySelector('.eyebrow')!.textContent).toBe('MZ067-05')
    // The model's pictures, the colour group, and the first colour with a variant without a picture.
    expect(picker()!.querySelectorAll('.variant-media-option')).toHaveLength(16)
    expect(value().textContent).toContain('Kahverengi')
    expect(picker()!.querySelector('.variant-media-bulk-match-summary')!.textContent).toContain("3 varyant eşleşti, 3'ünde görsel yok")
    expect(save().textContent).toBe('Kaydedilecek Değişiklik Yok')
    expect(save().disabled).toBe(true)
    await press(tile(picture('Bej', 1)))
    await press(tile(picture('Bej', 2)))
    expect(save().textContent).toBe('3 Varyantı Kaydet')
    family.calls = []
    await press(save())
    // Only Kahverengi's three sizes, each on the Kahverengi card; no colour that has pictures is written.
    expect(written().sort()).toEqual(['L', 'M', 'S'].map(size => [`mz067-kahverengi-${size}`, 'mz067-kahverengi', ['bej-1.jpg', 'bej-2.jpg']]))
    expect(picker()).toBeNull()
    expect(toasts).toEqual(['MZ067-05: 3 varyanta görsel atandı.'])
    expect(row('MZ067-05')!.textContent).toContain("33 varyantın 3'ünde görsel yok")
    // Every selected colour card of the model is read and checked again.
    expect(family.calls.filter(call => /^GET \/products\/[\w-]+$/.test(call)).sort()).toEqual([...new Set(cardIds().map(id => `GET /products/${id}`))].sort())
  })

  it('changes a colour that has pictures only when its pictures are picked again', async () => {
    await open()
    await press(assign('MZ067-05')!)
    await chooseValue('Beyaz')
    expect([tile(picture('Beyaz', 1)), tile(picture('Beyaz', 2))].map(item => item.getAttribute('aria-pressed'))).toEqual(['true', 'true'])
    expect(save().textContent).toBe('Kaydedilecek Değişiklik Yok')
    await press(tile(picture('Beyaz', 2)))
    expect(save().textContent).toBe('4 Varyantı Kaydet')
    await press(save())
    expect(written().map(([variant, , urls]) => [variant, urls]).sort()).toEqual(['L', 'M', 'S', 'XL'].map(size => [`mz067-beyaz-${size}`, ['beyaz-1.jpg']]))
  })

  it('keeps a variant the server refused in the row with its reason', async () => {
    family.refused.set('mz067-kahverengi-L', 'Kayıtlı görsellerden biri bulunamadı veya artık kullanılamıyor.')
    await open()
    await press(assign('MZ067-05')!)
    await press(tile(picture('Bej', 1)))
    await press(save())
    expect(toasts).toEqual(['MZ067-05: 2 varyanta görsel atandı, 1 varyanta yazılamadı; nedeni satırında.'])
    expect(row('MZ067-05')!.querySelector('[role="alert"]')!.textContent).toBe('Kahverengi - L: Kayıtlı görsellerden biri bulunamadı veya artık kullanılamıyor.')
    // Kahverengi's card holds pictures now, so its L goes with them (the server's rule): Mavi's three are left.
    expect(row('MZ067-05')!.textContent).toContain("33 varyantın 3'ünde görsel yok")
  })

  it("leaves a role that may not write the catalog the product's form only", async () => {
    await open('ACCOUNTING')
    expect(assign('MZ067-05')).toBeNull()
    expect(hint()).toBe('Ürünün formu bu pencerenin üstünde açılır; kaydedip kapatınca yeniden kontrol edilir.')
    await press(row('MZ067-05')!.querySelector<HTMLButtonElement>('button.pg-button')!)
    expect(document.querySelector<HTMLElement>('.editor-window')!.dataset.place).toBe('mz067-siyah:variantImages')
  })

  it('opens the form of a model with no picture at all to upload them first', async () => {
    resetFamily({ bare: true })
    await open()
    expect(row('MZ070')!.textContent).toContain('Ürün görseli yok; önce ürünün formunda görsel yükleyin')
    expect(assign('MZ070')).toBeNull()
    expect(assign('MZ067-05')).not.toBeNull()
    expect(hint()).toBe('Görsel Ata ile burada atanır; görseli olmayan ürünün formu bu pencerenin üstünde açılır.')
    await press(row('MZ070')!.querySelector<HTMLButtonElement>('button.pg-button')!)
    expect(document.querySelector<HTMLElement>('.editor-window')!.dataset.place).toBe('mz070-siyah:images')
  })
})
