import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { ProductUpdatePreviewConnection } from '../../../shared/api/generated/api-types'
import { PlatformUpdatePreview } from './PlatformUpdatePreview'
import { previewStores, type PreviewTarget } from './platform-update-preview'
import { settleWhileBusy, until } from '../../../test/render'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

const hubApi = vi.hoisted(() => vi.fn())
vi.mock('../../../shared/api', async importOriginal => ({ ...await importOriginal<typeof import('../../../shared/api')>(), hubApi }))

let root: Root | undefined
let host: HTMLDivElement | undefined
let client: QueryClient

beforeEach(() => {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  hubApi.mockReset()
})

afterEach(() => {
  if (root) act(() => root?.unmount())
  host?.remove()
  root = undefined
  host = undefined
})

const trendyol: ProductUpdatePreviewConnection = {
  connectionId: 'ty',
  platformCode: 'TRENDYOL',
  displayName: 'Trendyol Mağaza',
  models: [{
    label: 'MZ300',
    fields: [
      {
        field: 'TITLE',
        unit: 'COLOR',
        state: 'CHANGES',
        changed: 2,
        same: 0,
        unknown: 1,
        sentSame: 0,
        changes: [{ label: 'Siyah', before: 'Kadın Siyah Eski Bluz', after: 'Kadın Siyah Triko Bluz' }, { label: 'Bordo', before: 'Eski', after: 'Yeni' }]
      },
      { field: 'DESCRIPTION', unit: 'COLOR', state: 'CHANGES', changed: 1, same: 2, unknown: 0, sentSame: 0, changes: [{ label: 'Siyah', before: 'eski metin…', after: 'yeni metin…', beforeLength: 812, afterLength: 640 }] },
      { field: 'DESI', unit: 'VARIANT', state: 'UNKNOWN', changed: 0, same: 2, unknown: 6, sentSame: 0, changes: [] }
    ]
  }],
  unknownFields: ['IMAGES', 'VAT_RATE'],
  problems: [{ productId: 'p3', label: 'MZ300, Gri', code: 'LISTING_PROFILE_REQUIRED', message: 'Yayın kaydı yok.' }],
  knownValuesReadAt: '2026-11-17T09:00:00Z',
  knownValuesSentAt: '2026-11-17T22:30:00Z'
}

const sameStore: ProductUpdatePreviewConnection = {
  connectionId: 'hb',
  platformCode: 'HEPSIBURADA',
  displayName: 'Hepsiburada Mağaza',
  models: [{ label: 'MZ300', fields: [{ field: 'TITLE', unit: 'COLOR', state: 'SAME', changed: 0, same: 3, unknown: 0, sentSame: 0, changes: [] }] }],
  unknownFields: [],
  problems: [],
  knownValuesReadAt: null
}

const everywhere = (productIds: string[]): PreviewTarget[] => [{ connectionId: 'ty', productIds }, { connectionId: 'hb', productIds }]

async function render(targets: PreviewTarget[], fields = ['TITLE', 'DESI'] as const, unsaved = false) {
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  await act(async () => root?.render(<QueryClientProvider client={client}><PlatformUpdatePreview targets={targets} fields={[...fields, 'PRICE']} unsaved={unsaved} /></QueryClientProvider>))
}

// Waits until the summary was asked for and its answer (or failure) is drawn; a test whose answer never comes waits for
// the request only.
async function answered() {
  await until(() => hubApi.mock.calls.length > 0, 'the summary request')
  await settleWhileBusy(client, 0)
}

const text = () => host?.textContent ?? ''

describe('platform update preview', () => {
  it('counts the colours and sizes per field and keeps unknown apart from unchanged', () => {
    const [store, same] = previewStores([trendyol, sameStore])
    expect(store.rows.map(row => [row.label, row.text])).toEqual([
      ['Ürün Adı', '2 Renk Değişecek, 1 Renk Bilinmiyor'],
      ['Açıklama', '1 Renk Değişecek'],
      ['Desi', 'Pazaryerindeki Değer Bilinmiyor, 8 Beden']
    ])
    expect(store.rows[1].changes[0].lengths).toBe('812 karakter → 640 karakter')
    expect(store.unknownFields).toBe('Görseller, KDV Oranı')
    expect(store.allSame).toBe(false)
    expect(same.allSame).toBe(true)
    // Where the compared values come from, in Istanbul dates; a store that knew none says nothing.
    expect(store.known).toBe('Pazaryerinde Okunan, 17.11.2026, Son Gönderilen, 18.11.2026')
    expect(same.known).toBe('')
  })

  // Review finding E1b: a value equal only to what the panel last sent is never told as "the same as the marketplace".
  it('keeps a value equal to the last send apart from one read on the marketplace', () => {
    const sent: ProductUpdatePreviewConnection = { ...sameStore, models: [{ label: 'MZ300', fields: [
      { field: 'TITLE', unit: 'COLOR', state: 'SENT_SAME', changed: 0, same: 1, unknown: 0, sentSame: 2, changes: [] },
      { field: 'DESI', unit: 'VARIANT', state: 'CHANGES', changed: 1, same: 0, unknown: 0, sentSame: 3, changes: [] }
    ] }], knownValuesSentAt: '2026-11-17T22:30:00Z' }
    const [store] = previewStores([sent])
    expect(store.rows.map(row => [row.state, row.text])).toEqual([
      ['SENT_SAME', 'Son Gönderilenle Aynı, 18.11.2026, Pazaryerinde Uygulandığı Bilinmiyor'],
      ['CHANGES', '1 Beden Değişecek, 3 Beden Son Gönderilenle Aynı']
    ])
    expect(store.allSame).toBe(false)
  })

  it('asks the server with the product fields only and shows the changes, unknown fields and problems', async () => {
    hubApi.mockResolvedValue({ maxProducts: 50, connections: [trendyol, sameStore] })
    // Review finding (a): each store is asked for the cards Gönder reaches there (Gri is not on Hepsiburada); a store the
    // send reaches with no card is left out.
    await render([{ connectionId: 'ty', productIds: ['p1', 'p2', 'p3'] }, { connectionId: 'hb', productIds: ['p1', 'p2'] }, { connectionId: 'n11', productIds: [] }])
    await answered()
    const [path, init] = hubApi.mock.calls[0]
    expect(path).toBe('/products/update-preview')
    expect(JSON.parse(init.body)).toEqual({ targets: [{ connectionId: 'ty', productIds: ['p1', 'p2', 'p3'] }, { connectionId: 'hb', productIds: ['p1', 'p2'] }], fields: ['TITLE', 'DESI'], bulk: false })
    expect(text()).toContain('Trendyol MağazaPazaryerinde Okunan, 17.11.2026, Son Gönderilen, 18.11.2026')
    expect(text()).not.toContain('Kaydedilmemiş değişiklikler')
    expect(text()).toContain('Ürün Adı2 Renk Değişecek, 1 Renk Bilinmiyor')
    expect(text()).toContain('Kadın Siyah Eski Bluz')
    expect(text()).toContain('Görseller, KDV OranıPazaryerindeki Değer Bilinmiyor')
    expect(text()).toContain('Hepsiburada MağazaPazaryerindeki Değerlerle Aynı')
    expect(text()).toContain('1 kart için özet hazırlanamadı')
  })

  // A value Trendyol cannot take on an optional field: the first send goes without it, an update that sends the attribute list
  // stops for that card (Trendyol replaces the whole list). Red, apart from the summaries that could not be prepared.
  it('shows in red a card the update refuses for a value Trendyol cannot take', async () => {
    const refused = { productId: 'p1', label: 'MZ048, Siyah', code: 'ATTRIBUTE_VALUE_MAPPING_REQUIRED', message: '\'Ürün Detayı: Yıkamalı\' için doğrulanmış Trendyol değer eşlemesi yok.' }
    hubApi.mockResolvedValue({ maxProducts: 50, connections: [{ ...trendyol, problems: [refused] }] })
    await render([{ connectionId: 'ty', productIds: ['p1'] }])
    await answered()
    const alert = host!.querySelector('.platform-update-preview-note.is-error[role="alert"]')!
    expect(alert.textContent).toBe('MZ048, Siyah \'Ürün Detayı: Yıkamalı\' için doğrulanmış Trendyol değer eşlemesi yok. Bu kart güncellenmez.')
    expect(text()).not.toContain('özet hazırlanamadı')
  })

  // An optional value the update goes without (never sent there, so nothing is deleted): yellow beside the card, never a stop.
  it('shows in yellow the values an update goes without', async () => {
    const leftOut = { productId: 'p1', label: 'MZ048 Siyah', code: 'ATTRIBUTE_VALUE_LEFT_OUT', message: "Trendyol'a gönderilmeyecek (eşlenmemiş): Ürün Detayı: Yıkamalı, Koleksiyon: Düğün/Nikah" }
    hubApi.mockResolvedValue({ maxProducts: 50, connections: [{ ...trendyol, problems: [leftOut] }] })
    await render([{ connectionId: 'ty', productIds: ['p1'] }])
    await answered()
    expect(host!.querySelector('.platform-update-preview-note.is-left-out')!.textContent).toBe("MZ048 Siyah Trendyol'a gönderilmeyecek (eşlenmemiş): Ürün Detayı: Yıkamalı, Koleksiyon: Düğün/Nikah")
    expect(host!.querySelector('.platform-update-preview-note.is-error')).toBeNull()
    expect(text()).not.toContain('özet hazırlanamadı')
  })

  // An empty required attribute (owner, 23 Dec 2026): red when the card's change needs it, yellow when only the attribute list stays behind.
  it('shows what an empty required attribute holds back', async () => {
    const problem = (code: string, message: string) => ({ productId: 'p1', label: 'MZ048 Siyah', code, message })
    hubApi.mockResolvedValue({ maxProducts: 50, connections: [{ ...trendyol, problems: [problem('REQUIRED_ATTRIBUTE_MISSING', 'Menşei zorunlu ve boş.'), problem('REQUIRED_ATTRIBUTES_HELD', 'Kategori Özellikleri gönderilmedi.')] }] })
    await render([{ connectionId: 'ty', productIds: ['p1'] }])
    await answered()
    expect(host!.querySelector('.platform-update-preview-note.is-error')!.textContent).toBe('MZ048 Siyah Menşei zorunlu ve boş. Bu kart güncellenmez.')
    expect(host!.querySelector('.platform-update-preview-note.is-left-out')!.textContent).toBe('MZ048 Siyah Kategori Özellikleri gönderilmedi.')
    expect(text()).not.toContain('özet hazırlanamadı')
  })

  it('says when the summary failed, without holding anything back', async () => {
    hubApi.mockRejectedValue(new Error('Sunucuya ulaşılamadı.'))
    await render(everywhere(['p1']))
    await answered()
    expect(host?.querySelector('[role="alert"]')?.textContent).toContain('Değişiklik özeti alınamadı: Sunucuya ulaşılamadı.')
  })

  it('shows a loading line while it is prepared', async () => {
    hubApi.mockReturnValue(new Promise(() => {}))
    await render(everywhere(['p1']))
    // The request is out and never answers: the line shows while it hangs.
    await until(() => hubApi.mock.calls.length > 0, 'the summary request')
    expect(text()).toContain('Değişiklik özeti hazırlanıyor…')
  })

  it('does not ask above the cap and says so', async () => {
    // The cap counts distinct cards across the stores.
    await render(everywhere(Array.from({ length: 51 }, (_, index) => `p${index}`)))
    // The cap is decided while rendering: once its note is drawn nothing more is asked.
    await until(() => text().includes('en çok 50 ürün'), 'the cap note')
    await settleWhileBusy(client, 0)
    expect(hubApi).not.toHaveBeenCalled()
    expect(text()).toContain('Değişiklik özeti en çok 50 ürün için gösterilir; Gönder bundan etkilenmez.')
  })

  it('shows nothing when only the price or the stock goes', async () => {
    host = document.createElement('div')
    document.body.append(host)
    root = createRoot(host)
    await act(async () => root?.render(<QueryClientProvider client={client}><PlatformUpdatePreview targets={everywhere(['p1'])} fields={['PRICE', 'STOCK']} /></QueryClientProvider>))
    expect(hubApi).not.toHaveBeenCalled()
    expect(text()).toBe('')
  })

  // Review finding (b): with edits not saved yet the summary (of the saved card) says so above everything else.
  it('says that edits not saved yet are not in the summary', async () => {
    hubApi.mockResolvedValue({ maxProducts: 50, connections: [sameStore] })
    await render(everywhere(['p1']), ['TITLE', 'DESI'], true)
    await answered()
    const note = host?.querySelector('.platform-update-preview-note.is-unsaved')
    expect(note?.textContent).toBe('Kaydedilmemiş değişiklikler bu özette yok; Gönder önce kaydeder, sonra gönderir.')
    expect(host?.querySelector('.platform-update-preview > header')?.nextElementSibling).toBe(note)
  })
})
