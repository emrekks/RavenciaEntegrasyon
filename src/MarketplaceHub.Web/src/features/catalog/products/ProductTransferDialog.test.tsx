import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { resetAnsweredIdempotencyKeys } from '../../../shared/idempotency'

const apiState = vi.hoisted(() => ({ calls: [] as Array<{ path: string; method: string; headers: Record<string, string>; body: unknown }> }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    apiState.calls.push({ path, method, headers: Object.fromEntries(new Headers(init?.headers).entries()), body: init?.body })
    if (path === '/products/transfer/summary') return { variantCount: 3718, missingCostCount: 3666, missingDesiCount: 3646 }
    const blank = { oldStock: null, newStock: null, stockChange: null, prices: [] }
    const base = {
      fileName: 'urunler.xlsx',
      availableFields: ['TITLE', 'BARCODE', 'MODEL_CODE', 'PANEL_PRICES', 'VAT', 'COST', 'DESI', 'STOCK', 'PRICES'],
      stores: [{ connectionId: 'c1', name: 'Trendyol' }],
      totalRows: 5,
      unchanged: 1,
      skipped: 1,
      unmatched: 1,
      ambiguous: 0,
      errors: 0,
      rowsTruncated: false
    }
    if (path === '/products/transfer/import' && (init?.body as FormData).get('fields') === 'TITLE,BARCODE,MODEL_CODE,COST,DESI') return {
      ...base,
      fields: ['TITLE', 'BARCODE', 'MODEL_CODE', 'COST', 'DESI'],
      updates: 1,
      costUpdates: 0,
      costClears: 0,
      desiUpdates: 0,
      stockUpdates: 0,
      priceUpdates: 0,
      titleUpdates: 1,
      barcodeUpdates: 0,
      modelCodeUpdates: 0,
      modelCodeClears: 0,
      rows: [
        {
          rowNumber: 2,
          sku: 'ABC-01',
          barcode: '869',
          variantId: 'v1',
          productTitle: 'Gömlek',
          variantLabel: 'Beden: M',
          oldCost: null,
          newCost: null,
          costChange: null,
          oldDesi: 1,
          newDesi: null,
          desiChange: null,
          ...blank,
          newTitle: 'Yeni Gömlek',
          titleChange: 'SET',
          oldBarcode: '869',
          newBarcode: '869',
          barcodeChange: null,
          outcome: 'UPDATE',
          message: null
        }
      ],
      changes: [], productChanges: [{ productId: 'p1', version: 3, title: 'Yeni Gömlek', vatRate: null }]
    }
    if (path === '/products/transfer/import' && (init?.body as FormData).get('fields') === 'STOCK,PRICES') return {
      ...base, fields: ['STOCK', 'PRICES'], updates: 1, costUpdates: 0, costClears: 0, desiUpdates: 0, stockUpdates: 1, priceUpdates: 1,
      rows: [
        {
          rowNumber: 2,
          sku: 'ABC-01',
          barcode: '869',
          variantId: 'v1',
          productTitle: 'Gömlek',
          variantLabel: 'Beden: M',
          oldCost: null,
          newCost: null,
          costChange: null,
          oldDesi: 1,
          newDesi: null,
          desiChange: null,
          oldStock: 3,
          newStock: 8,
          stockChange: 'SET',
          prices: [{ connectionId: 'c1', storeName: 'Trendyol', oldSalePrice: 400, newSalePrice: 450, oldListPrice: 500, newListPrice: 500 }],
          outcome: 'UPDATE',
          message: null
        }
      ],
      stockSkips: [{ rowNumber: 7, sku: 'ABC-07', productTitle: 'Etek', variantLabel: 'Beden: S', downloadedStock: 10, fileStock: 12, currentStock: 7 }], stockUncompared: 1,
      changes: [{ variantId: 'v1', version: 2, setCost: false, cost: null, setDesi: false, desi: null, stock: { expectedOnHand: 3, onHand: 8 }, prices: [{ offerId: 'o1', version: 5, salePrice: 450, listPrice: 500 }] }]
    }
    if (path === '/products/transfer/import' && (init?.body as FormData).get('fields') === 'PRICES') return {
      ...base, fields: ['PRICES'], updates: 1, costUpdates: 0, costClears: 0, desiUpdates: 0, stockUpdates: 0, priceUpdates: 1, priceGuardTripped: true, priceGuardChanges: 1, priceGuardLargestShare: 0.5,
      rows: [
        {
          rowNumber: 2,
          sku: 'ABC-01',
          barcode: '869',
          variantId: 'v1',
          productTitle: 'Gömlek',
          variantLabel: 'Beden: M',
          oldCost: null,
          newCost: null,
          costChange: null,
          oldDesi: 1,
          newDesi: null,
          desiChange: null,
          oldStock: null,
          newStock: null,
          stockChange: null,
          prices: [{ connectionId: 'c1', storeName: 'Trendyol', oldSalePrice: 400, newSalePrice: 600, oldListPrice: 500, newListPrice: 600 }],
          outcome: 'UPDATE',
          message: null
        }
      ],
      changes: [{ variantId: 'v1', version: 2, setCost: false, cost: null, setDesi: false, desi: null, prices: [{ offerId: 'o1', version: 5, salePrice: 600, listPrice: 600 }] }]
    }
    if (path === '/products/transfer/import') return {
      ...base, fields: ['COST', 'DESI'], updates: 2, costUpdates: 1, costClears: 1, desiUpdates: 1, stockUpdates: 0, priceUpdates: 0,
      rows: [
        {
          rowNumber: 6,
          sku: 'YOK-1',
          barcode: null,
          variantId: null,
          productTitle: null,
          variantLabel: null,
          oldCost: null,
          newCost: 10,
          costChange: null,
          oldDesi: null,
          newDesi: null,
          desiChange: null,
          ...blank,
          outcome: 'UNMATCHED',
          message: 'Stok kodu katalogda yok.'
        },
        {
          rowNumber: 2,
          sku: 'ABC-01',
          barcode: '869',
          variantId: 'v1',
          productTitle: 'Gömlek',
          variantLabel: 'Beden: M',
          oldCost: null,
          newCost: 123.45,
          costChange: 'SET',
          oldDesi: 1,
          newDesi: 2.5,
          desiChange: 'SET',
          ...blank,
          outcome: 'UPDATE',
          message: null
        },
        {
          rowNumber: 3,
          sku: 'ABC-02',
          barcode: null,
          variantId: 'v2',
          productTitle: 'Gömlek',
          variantLabel: 'Beden: L',
          oldCost: 5,
          newCost: null,
          costChange: 'CLEAR',
          oldDesi: 2,
          newDesi: null,
          desiChange: null,
          ...blank,
          outcome: 'UPDATE',
          message: null
        }
      ],
      changes: [{ variantId: 'v1', version: 2, setCost: true, cost: 123.45, setDesi: true, desi: 2.5 }, { variantId: 'v2', version: 4, setCost: true, cost: null, setDesi: false, desi: null }]
    }
    if (
      path === '/products/transfer/apply' && JSON.parse(init?.body as string).productChanges
    ) return {
      variants: 0,
      costsUpdated: 0,
      costsCleared: 0,
      desiUpdated: 0,
      stocksUpdated: 0,
      pricesUpdated: 0,
      products: 1,
      titlesUpdated: 1,
      vatUpdated: 1
    }
    if (path === '/products/transfer/apply') return JSON.parse(init?.body as string).changes.length === 1
      ? { variants: 1, costsUpdated: 0, costsCleared: 0, desiUpdated: 0, stocksUpdated: 1, pricesUpdated: 1, products: 1, ownPricesKept: 2 }
      : { variants: 2, costsUpdated: 1, costsCleared: 1, desiUpdated: 1, stocksUpdated: 0, pricesUpdated: 0, products: 1 }
    throw new Error(`Test API fixture does not handle ${method} ${path}`)
  }
  return { ...original, hubApi: vi.fn(respond) }
})

import { ProductTransferDialog, productTransferExportHref } from './ProductTransferDialog'
import { settleWhileBusy } from '../../../test/render'
import { queryKeys } from '../../../shared/api/query-keys'

let container: HTMLDivElement
let root: Root
let client: QueryClient

const settle = () => settleWhileBusy(client, 1, 15)

async function renderDialog(onClose = vi.fn(), role?: string) {
  client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  if (role) client.setQueryData(queryKeys.me(), { role })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><ProductTransferDialog onClose={onClose} /></QueryClientProvider>) })
  await settle()
}

const button = (text: string) => Array.from(document.body.querySelectorAll('button')).find(item => item.textContent?.includes(text))
const exportLink = () => Array.from(document.body.querySelectorAll('a')).find(item => item.textContent?.includes("Excel'e Aktar"))!

async function chooseFile(name: string) {
  const input = document.body.querySelector<HTMLInputElement>('input[type="file"]')!
  Object.defineProperty(input, 'files', { configurable: true, value: [new File(['x'], name)] })
  await act(async () => { input.dispatchEvent(new Event('change', { bubbles: true })) })
  await settle()
}

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  apiState.calls = []
  resetAnsweredIdempotencyKeys()
  container = document.createElement('div')
  document.body.append(container)
})

afterEach(() => {
  act(() => root?.unmount())
  client?.clear()
  container.remove()
})

describe('ProductTransferDialog', () => {
  it('builds the export link for every variant or only those missing a cost or a desi', () => {
    expect(productTransferExportHref('all')).toBe('/api/v1/products/transfer/export.xlsx')
    expect(productTransferExportHref('cost')).toBe('/api/v1/products/transfer/export.xlsx?missing=cost')
    expect(productTransferExportHref('desi')).toBe('/api/v1/products/transfer/export.xlsx?missing=desi')
  })

  it('counts the variants lacking a cost or a desi in the export choice, with no separate note', async () => {
    await renderDialog()

    expect(document.body.querySelector('.pci-hint')).toBeNull()
    expect(exportLink().getAttribute('href')).toBe('/api/v1/products/transfer/export.xlsx')
    // The choice is the panel menu (shared/PanelSelect): its rows carry the counts.
    await act(async () => { document.body.querySelector<HTMLButtonElement>('.pci-select .pm-trigger')!.click() })
    const rows = [...document.body.querySelectorAll<HTMLButtonElement>('.pm-pop [role="option"]')]
    expect(rows.map(row => row.textContent)).toContain('Maliyeti Eksik Olanlar (3.666)')
    expect(rows.map(row => row.textContent)).toContain('Desisi Eksik Olanlar (3.646)')
    await act(async () => { rows.find(row => row.textContent?.startsWith('Desisi'))!.click() })
    expect(exportLink().getAttribute('href')).toBe('/api/v1/products/transfer/export.xlsx?missing=desi')
  })

  // SEC-009: the workbook carries cost prices; READONLY sees the button disabled with the reason, and no download link.
  it('keeps the export from READONLY with the reason, and gives it to the working roles', async () => {
    await renderDialog(vi.fn(), 'READONLY')
    expect(Array.from(document.body.querySelectorAll('a')).some(item => item.textContent?.includes("Excel'e Aktar"))).toBe(false)
    const disabled = button("Excel'e Aktar")!
    expect(disabled.disabled).toBe(true)
    expect(disabled.title).toContain('Salt okunur rol dışa aktaramaz')
    expect(document.body.querySelector('.pci-note[role="note"]')?.textContent).toContain('maliyet fiyatları')
    act(() => root.unmount())

    await renderDialog(vi.fn(), 'ACCOUNTING')
    expect(exportLink().getAttribute('href')).toBe('/api/v1/products/transfer/export.xlsx')
    expect(Array.from(document.body.querySelectorAll('.pci-note[role="note"]')).some(note => note.textContent?.includes('maliyet fiyatları'))).toBe(false)
  })

  it('puts Vazgeç on the right of the footer and groups the fields with a select-all each', async () => {
    const onClose = vi.fn()
    await renderDialog(onClose)

    const foot = document.body.querySelector('footer.rr-m-foot')!
    // The spacer note comes first, so the button sits on the right as in the other windows.
    expect(Array.from(foot.children).map(child => child.className)).toEqual(['rr-note', 'rr-btn'])
    expect(foot.lastElementChild!.textContent).toBe('Vazgeç')
    await act(async () => { (foot.lastElementChild as HTMLButtonElement).click() })
    expect(onClose).toHaveBeenCalled()

    const groups = Array.from(document.body.querySelectorAll('.pci-group')).map(group => group.getAttribute('aria-label'))
    expect(groups).toEqual(['Ürün Bilgileri', 'Fiyat ve Vergi', 'Stok ve Lojistik', 'Maliyet', 'Mağaza Fiyatları'])
    const all = (label: string) => document.body.querySelector<HTMLInputElement>(`input[aria-label="${label}: tümünü seç"]`)!
    expect(all('Stok ve Lojistik').indeterminate).toBe(true)
    await act(async () => { all('Stok ve Lojistik').click() })
    expect(all('Stok ve Lojistik').checked).toBe(true)
    await act(async () => { all('Stok ve Lojistik').click() })
    expect(all('Stok ve Lojistik').checked).toBe(false)
    expect(document.body.textContent).toContain('Stok Kodu ile, yoksa Barkod ile eşleştirilir')
  })

  it('previews and saves a product title chosen through its group', async () => {
    await renderDialog()
    await chooseFile('urunler.xlsx')
    await act(async () => { document.body.querySelector<HTMLInputElement>('input[aria-label="Ürün Bilgileri: tümünü seç"]')!.click() })
    await settle()

    expect((apiState.calls.filter(call => call.path === '/products/transfer/import').at(-1)!.body as FormData).get('fields')).toBe('TITLE,BARCODE,MODEL_CODE,COST,DESI')
    expect(document.body.querySelector('.pci-tbl thead')!.textContent).toContain('Ürün Adı')
    expect(document.body.querySelector('.pci-tbl tbody tr')!.textContent).toContain('Yeni Gömlek')
    expect(document.body.textContent).toContain('yalnız stok kodu ile eşleştirilir')

    await act(async () => { button('Değişiklikleri Kaydet (1)')!.click() })
    await settle()
    const applied = apiState.calls.find(call => call.path === '/products/transfer/apply')!
    expect(JSON.parse(applied.body as string)).toEqual({ changes: [], productChanges: [{ productId: 'p1', version: 3, title: 'Yeni Gömlek', vatRate: null }] })
    expect(document.body.textContent).toContain('1 ürün adı güncellendi')
    // A VAT rate saved here reaches no listing by itself; the result says so.
    expect(document.body.textContent).toContain('İlanlara yeni oran, Ürün Bilgilerini Güncelle ile KDV Oranı’nı gönderdiğinizde gider.')
  })

  it('refuses a file that is neither .xlsx nor .csv without uploading it', async () => {
    await renderDialog()
    await chooseFile('urunler.pdf')

    expect(document.body.querySelector('[role="alert"]')?.textContent).toContain('.xlsx ya da .csv')
    expect(apiState.calls.some(call => call.path === '/products/transfer/import')).toBe(false)
  })

  it('previews the upload, then saves exactly the previewed changes with an idempotency key', async () => {
    await renderDialog()
    await chooseFile('urunler.xlsx')

    const upload = apiState.calls.find(call => call.path === '/products/transfer/import')!
    expect(upload.method).toBe('POST')
    expect(upload.body).toBeInstanceOf(FormData)
    const rows = Array.from(document.body.querySelectorAll('.pci-tbl tbody tr'))
    expect(rows).toHaveLength(3)
    expect(rows[0].textContent).toContain('Eşleşmedi')
    expect(rows[1].textContent).toContain('Güncellenecek')
    expect(rows[1].textContent).toContain('2,5')
    expect(rows[2].textContent).toContain('Silinecek')
    expect(document.body.textContent).toContain('1 varyantın maliyeti silinecek')
    expect(document.body.textContent).toContain('kaydedilmez')

    const save = button('Değişiklikleri Kaydet (2)')!
    expect(save.disabled).toBe(false)
    await act(async () => { save.click() })
    await settle()

    const applied = apiState.calls.find(call => call.path === '/products/transfer/apply')!
    expect(applied.headers['idempotency-key']).toMatch(/^product-transfer:/)
    expect(JSON.parse(applied.body as string)).toEqual({ changes: [{ variantId: 'v1', version: 2, setCost: true, cost: 123.45, setDesi: true, desi: 2.5 }, { variantId: 'v2', version: 4, setCost: true, cost: null, setDesi: false, desi: null }] })
    expect(document.body.textContent).toContain('Değişiklikler kaydedildi')
    expect(document.body.textContent).toContain('2 varyant kaydedildi (1 ürün): 1 maliyet güncellendi, 1 maliyet silindi, 1 desi güncellendi.')
  })

  it('previews the same file again when the picked fields change, and saves only stock and store prices', async () => {
    await renderDialog()
    await chooseFile('urunler.xlsx')
    expect((apiState.calls.find(call => call.path === '/products/transfer/import')!.body as FormData).get('fields')).toBe('COST,DESI')

    const check = (label: string) => Array.from(document.body.querySelectorAll<HTMLLabelElement>('.pci-check')).find(item => item.textContent === label)!.querySelector('input')!
    for (const label of ['Maliyet', 'Desi', 'Stok', 'Mağaza Fiyatları']) {
      await act(async () => { check(label).click() })
      await settle()
    }

    const uploads = apiState.calls.filter(call => call.path === '/products/transfer/import')
    expect((uploads.at(-1)!.body as FormData).get('fields')).toBe('STOCK,PRICES')
    expect(document.body.textContent).toContain('stok gönderimi açık mağazalara yeni stok gönderilir')
    const row = document.body.querySelector('.pci-tbl tbody tr')!
    expect(row.textContent).toContain('Trendyol')
    expect(row.textContent).toMatch(/₺450,00/)
    expect(document.body.querySelector('.pci-tbl thead')!.textContent).not.toContain('Maliyet')
    // L43-5: the rows whose stock moved after the download are listed, and those that could not be compared are said.
    const skipped = 'Satır 7, Etek, Beden: S, ABC-07: indirirken 10, dosyada 12, şimdi 7'
    expect(document.body.textContent).toContain('1 satır atlandı:')
    expect(document.body.textContent).toContain('Bu satırlardaki fiyat, ad gibi öteki değişiklikler de kaydedilmeyecek.')
    expect(document.body.textContent).toContain(skipped)
    expect(document.body.textContent).toContain('1 satırın stoğu karşılaştırılamadı.')

    await act(async () => { button('Değişiklikleri Kaydet (1)')!.click() })
    await settle()
    const applied = apiState.calls.find(call => call.path === '/products/transfer/apply')!
    expect(JSON.parse(applied.body as string).changes[0]).toMatchObject({ setCost: false, setDesi: false, stock: { expectedOnHand: 3, onHand: 8 } })
    expect(document.body.textContent).toContain('1 stok güncellendi, 1 mağaza fiyatı güncellendi, 2 fiyat Özel Fiyat olarak kaydedildi. Özel Fiyat kapalı olduğu için panel fiyatı gidiyor.')
    expect(document.body.textContent).toContain(skipped)
    expect(document.body.textContent).toContain('Bu satırlardaki fiyat, ad gibi öteki değişiklikler de kaydedilmedi.')
  })

  // SEC-003: stock, store and panel prices and brands are the owner's and administrators' to import.
  it('locks the marketplace-facing fields for the operations role, with the reason', async () => {
    await renderDialog(vi.fn(), 'OPERATIONS')
    const check = (label: string) => Array.from(document.body.querySelectorAll<HTMLLabelElement>('.pci-check')).find(item => item.textContent === label)!.querySelector('input')!
    for (const label of ['Stok', 'Mağaza Fiyatları', 'Panel Fiyatı', 'Marka']) expect(check(label).disabled).toBe(true)
    for (const label of ['Maliyet', 'Desi', 'Ürün Adı', 'KDV Oranı']) expect(check(label).disabled).toBe(false)
    expect(document.body.textContent).toContain('yalnız hesap sahibi ve yöneticiler aktarabilir')
    // A group's select-all leaves the locked fields out.
    await act(async () => { document.body.querySelector<HTMLInputElement>('input[aria-label="Fiyat ve Vergi: tümünü seç"]')!.click() })
    expect(check('Panel Fiyatı').checked).toBe(false)
    expect(check('KDV Oranı').checked).toBe(true)
  })

  it('saves a preview past the price guard only after its box is ticked, and says so to the server', async () => {
    await renderDialog(vi.fn(), 'OWNER')
    await chooseFile('urunler.xlsx')
    const check = (label: string) => Array.from(document.body.querySelectorAll<HTMLLabelElement>('.pci-check')).find(item => item.textContent === label)!.querySelector('input')!
    for (const label of ['Maliyet', 'Desi', 'Mağaza Fiyatları']) {
      await act(async () => { check(label).click() })
      await settle()
    }
    expect(document.body.textContent).toContain('Fiyat değişikliği beklenenden fazla.')
    expect(document.body.textContent).toContain('en büyük değişim %50')
    expect(button('Değişiklikleri Kaydet (1)')!.disabled).toBe(true)
    await act(async () => { check('Büyük Fiyat Değişikliğini Onaylıyorum').click() })
    expect(button('Değişiklikleri Kaydet (1)')!.disabled).toBe(false)
    await act(async () => { button('Değişiklikleri Kaydet (1)')!.click() })
    await settle()
    const applied = apiState.calls.find(call => call.path === '/products/transfer/apply')!
    expect(JSON.parse(applied.body as string)).toMatchObject({ confirmLargePriceChange: true, changes: [{ prices: [{ salePrice: 600 }] }] })
  })
})
