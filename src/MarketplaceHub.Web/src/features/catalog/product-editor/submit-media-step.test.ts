import { beforeEach, describe, expect, it, vi } from 'vitest'

const api = vi.hoisted(() => ({ calls: [] as Array<{ method: string; path: string; body: unknown }>, uploads: 0, failUploadAfter: Infinity }))
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return {
    ...original,
    hubApi: vi.fn(async (path: string, init?: RequestInit) => {
      const body = init?.body instanceof FormData ? Object.fromEntries([...init.body.entries()].map(([key, value]) => [key, typeof value === 'string' ? value : 'file'])) : init?.body ? JSON.parse(String(init.body)) : null
      api.calls.push({ method: init?.method ?? 'GET', path, body })
      if (path === '/files/product-media') {
        if (api.uploads >= api.failUploadAfter) throw new original.ApiRequestError('Dosya yüklenemedi.', 500)
        return { fileAssetId: `f${++api.uploads}` }
      }
      if (path === '/files/product-media-family-reorder') return { changedProductCount: 2 }
      if (path === '/files/product-media-items') return { deletedCount: 1 }
      return {}
    })
  }
})

import { mediaStepParts, newMediaStepProgress, runMediaStep, type MediaStepInput } from './submit-media-step'
import { mediaImageKey } from '../product-media-editor'
import type { Product } from '../shared'
import type { VariantDraft } from './editor-types'

const row = (
  key: string,
  mediaRefs: string[]
): VariantDraft => (
  { key, optionSignature: `Renk:${key}`, options: { Renk: key }, attributeValueIds: {}, sku: `SKU-${key}`, barcode: '', stock: 0, salePrice: 90, listPrice: 100, costPrice: null, mediaRefs }
)
const file = (id: string) => ({ id, file: new File([new Uint8Array(1)], `${id}.jpg`, { type: 'image/jpeg' }) })
const product = { id: 'p1', version: 2, mediaUrls: ['https://cdn/a.jpg'], variants: [{ id: 'v1', productId: 'p1', sku: 'SKU-siyah' }] } as unknown as Product
const input = (extra: Partial<MediaStepInput>): MediaStepInput => ({
  editing: true, product, rows: [row('siyah', [])], title: 'Elbise', mediaUrls: [], mediaFiles: [], mediaStrip: ['url|https://cdn/a.jpg'], draftMediaKeys: new Set(), pendingRemovalMediaKeys: new Set(), pendingFamilyMediaRemovals: [],
  familyMediaOrderDirty: false, chartKey: null, sizeChartUrl: null, initialSizeChartUrl: null, initialVariantMediaRefs: { v1: [] }, showProgress: () => undefined, onFamilyRemovalsWritten: vi.fn(), onFamilyOrderWritten: vi.fn(), ...extra
})

beforeEach(() => { api.calls.length = 0; api.uploads = 0; api.failUploadAfter = Infinity })

describe('runMediaStep', () => {
  it('writes nothing when the pictures did not change', async () => {
    const result = await runMediaStep(input({}), newMediaStepProgress())
    expect(api.calls).toEqual([])
    expect(result).toEqual({ galleryWriteCount: 0, galleryChanges: [], familyChartMarked: false, removedFamilyMediaCount: 0, familyMediaChanged: false })
  })

  it('uploads each new file once, one at a time, then orders the model’s strip', async () => {
    const progress = newMediaStepProgress()
    const messages: string[] = []
    const onFamilyOrderWritten = vi.fn()
    const result = await runMediaStep(input({ mediaFiles: [file('n1'), file('n2')], mediaStrip: ['url|https://cdn/a.jpg', 'file|n1', 'file|n2'], showProgress: message => messages.push(message), onFamilyOrderWritten }), progress)
    // The new files have no colour: they stay in the card's own gallery (uploaded there), no other card is written.
    expect(api.calls.map(call => `${call.method} ${call.path}`)).toEqual(['POST /files/product-media', 'POST /files/product-media', 'PUT /files/product-media-family-reorder'])
    expect(api.calls.slice(0, 2).map(call => call.body)).toEqual([
      { file: 'file', productId: 'p1', mediaRole: 'GALLERY', sortOrder: '1', altText: 'Elbise' },
      { file: 'file', productId: 'p1', mediaRole: 'GALLERY', sortOrder: '2', altText: 'Elbise' }
    ])
    expect([...progress.uploadedMediaFileIds]).toEqual(['n1', 'n2'])
    expect([...progress.storedUrlByFileId.keys()]).toEqual(['n1', 'n2'])
    expect(messages).toHaveLength(2)
    expect(onFamilyOrderWritten).toHaveBeenCalledOnce()
    expect(result.familyMediaChanged).toBe(true)
    expect(api.calls[2].body).toEqual({ productId: 'p1', urlsInOrder: ['https://cdn/a.jpg', '/api/v1/files/product-media/f1/content', '/api/v1/files/product-media/f2/content'] })
  })

  it('a create writes its picture links to the one card first', async () => {
    await runMediaStep(input({ editing: false, mediaUrls: ['https://cdn/a.jpg', 'https://cdn/b.jpg'], initialVariantMediaRefs: {} }), newMediaStepProgress())
    expect(api.calls[
      0
    ]).toEqual({
      method: 'PUT',
      path: '/files/product-media-reconcile',
      body: expect.objectContaining({ productId: 'p1', variantId: null, items: [{ url: 'https://cdn/a.jpg', sortOrder: 0 }, { url: 'https://cdn/b.jpg', sortOrder: 1 }] })
    })
  })

  it('keeps what it uploaded before a failed upload', async () => {
    const progress = newMediaStepProgress()
    api.failUploadAfter = 1
    await expect(runMediaStep(input({ mediaFiles: [file('n1'), file('n2')] }), progress)).rejects.toThrow('Dosya yüklenemedi.')
    expect([...progress.uploadedMediaFileIds]).toEqual(['n1'])
  })

  it('removes the other colours’ pictures Tümünü Temizle took off and says so', async () => {
    const onFamilyRemovalsWritten = vi.fn()
    const result = await runMediaStep(input({ pendingFamilyMediaRemovals: [{ url: 'https://cdn/z.jpg', mediaIds: ['m9'], sourceProductTitles: ['Bordo'] }], onFamilyRemovalsWritten }), newMediaStepProgress())
    expect(api.calls.map(call => `${call.method} ${call.path}`)).toContain('DELETE /files/product-media-items')
    expect(onFamilyRemovalsWritten).toHaveBeenCalledOnce()
    expect(result.removedFamilyMediaCount).toBe(1)
  })
})

describe('mediaStepParts', () => {
  const none = { galleryWriteCount: 0, galleryChanges: [], familyChartMarked: false, removedFamilyMediaCount: 0, familyMediaChanged: false }
  it('names the size chart first, then the pictures, the removals and the order', () => {
    expect(mediaStepParts({ editing: true, sizeChartChanged: true, sizeChartUrl: 'x', mediaUrlCount: 0, mediaFileCount: 1 }, {
      ...none, galleryWriteCount: 1, galleryChanges: [{ label: 'Siyah', added: 1, removed: 0 }, { label: 'Bordo', added: 0, removed: 2 }], removedFamilyMediaCount: 2
    }))
      .toEqual({ chart: ['beden tablosu'], rest: ['Görseller (Siyah: 1 eklendi; Bordo: 2 kaldırıldı).', '2 görsel modelden kaldırıldı'] })
    expect(mediaStepParts({ editing: true, sizeChartChanged: true, sizeChartUrl: null, mediaUrlCount: 0, mediaFileCount: 0 }, { ...none, familyMediaChanged: true }))
      .toEqual({ chart: ['beden tablosu işareti kaldırıldı'], rest: ['görsel sırası'] })
    expect(mediaStepParts({ editing: false, sizeChartChanged: false, sizeChartUrl: null, mediaUrlCount: 1, mediaFileCount: 0 }, none)).toEqual({ chart: [], rest: ['görseller'] })
  })

  it('says a card of several colours (no colour name) and each separate card in words, with exact numbers', () => {
    const base = { editing: true, sizeChartChanged: false, sizeChartUrl: null, mediaUrlCount: 0, mediaFileCount: 12 }
    expect(mediaStepParts(base, { ...none, galleryWriteCount: 1, galleryChanges: [{ label: null, added: 12, removed: 12 }] }).rest).toEqual(['Görseller: 12 eklendi, 12 kaldırıldı.'])
    expect(mediaStepParts(base, { ...none, galleryWriteCount: 1, galleryChanges: [{ label: null, added: 2, removed: 0 }] }).rest).toEqual(['Görseller: 2 eklendi.'])
    expect(mediaStepParts(base, { ...none, galleryWriteCount: 1, galleryChanges: [{ label: null, added: 0, removed: 1 }] }).rest).toEqual(['Görseller: 1 kaldırıldı.'])
    const galleryChanges = [{ label: 'Bordo', added: 2, removed: 1 }, { label: 'Siyah', added: 0, removed: 1 }]
    expect(mediaStepParts(base, { ...none, galleryWriteCount: 2, galleryChanges }).rest).toEqual(['Görseller (Bordo: 2 eklendi, 1 kaldırıldı; Siyah: 1 kaldırıldı).'])
    // Files were uploaded but nothing of them is counted: the plain word.
    expect(mediaStepParts(base, none).rest).toEqual(['görseller'])
    expect(mediaStepParts({ ...base, mediaFileCount: 0 }, none).rest).toEqual([])
  })
})

describe('what runMediaStep counts as added and removed (the toast says it in words)', () => {
  const url = (name: string) => `https://cdn/${name}.jpg`
  const key = (name: string) => mediaImageKey(url(name))
  const colourVariant = (id: string, productId: string) => ({ id, productId, sku: `SKU-${id}` })
  const oneCard = (olds: string[]) => ({
    id: 'p1', version: 2, mediaUrls: olds.map(url),
    variants: ['bordo', 'kahve', 'lacivert', 'siyah'].map(name => colourVariant(name, 'p1')),
    familyGalleries: [{ productId: 'p1', mediaUrls: olds.map(url), variantMediaUrls: [], sizeChartUrl: null }]
  }) as unknown as Product
  const rows4 = ['bordo', 'kahve', 'lacivert', 'siyah'].map(name => row(name, []))
  const strip = (...names: string[]) => names.map(name => (name.startsWith('file|') ? name : `url|${url(name)}`))

  it('counts the files uploaded in the save as added, next to the pictures taken off (replace all, one card of four colours)', async () => {
    const olds = ['o1', 'o2', 'o3']
    const mediaFiles = [file('n1'), file('n2'), file('n3')]
    const result = await runMediaStep(input({ product: oneCard(olds), rows: rows4, mediaFiles, mediaStrip: ['file|n1', 'file|n2', 'file|n3'], pendingRemovalMediaKeys: new Set(olds.map(key)) }), newMediaStepProgress())
    expect(result.galleryChanges).toEqual([{ label: null, added: 3, removed: 3 }])
  })

  it('counts an add only and a remove only, and nothing for a reorder', async () => {
    const olds = ['o1', 'o2', 'o3']
    const added = await runMediaStep(input({ product: oneCard(olds), rows: rows4, mediaFiles: [file('n1'), file('n2')], mediaStrip: [...strip(...olds), 'file|n1', 'file|n2'] }), newMediaStepProgress())
    expect(added.galleryChanges).toEqual([{ label: null, added: 2, removed: 0 }])
    const removed = await runMediaStep(input({ product: oneCard(olds), rows: rows4, mediaStrip: strip('o1', 'o2'), pendingRemovalMediaKeys: new Set([key('o3')]) }), newMediaStepProgress())
    expect(removed.galleryChanges).toEqual([{ label: null, added: 0, removed: 1 }])
    const reordered = await runMediaStep(input({ product: oneCard(olds), rows: rows4, mediaStrip: strip('o3', 'o1', 'o2'), familyMediaOrderDirty: true }), newMediaStepProgress())
    expect(reordered.galleryChanges).toEqual([])
  })

  it('counts a size chart alone as no picture added or removed', async () => {
    const olds = ['o1', 'o2']
    const result = await runMediaStep(input({ product: oneCard(olds), rows: rows4, mediaStrip: strip(...olds), sizeChartUrl: url('o1'), initialSizeChartUrl: null }), newMediaStepProgress())
    expect(result.galleryChanges).toEqual([])
  })

  it('names separate colour cards by their colour, each with its own numbers', async () => {
    const two = {
      id: 'p1', version: 2, mediaUrls: [url('b1'), url('b2')],
      variants: [colourVariant('bordo', 'p1'), colourVariant('siyah', 'p2')],
      familyGalleries: [{ productId: 'p1', mediaUrls: [url('b1'), url('b2')], variantMediaUrls: [], sizeChartUrl: null }, { productId: 'p2', mediaUrls: [url('s1'), url('s2')], variantMediaUrls: [], sizeChartUrl: null }]
    } as unknown as Product
    const result = await runMediaStep(input({
      product: two, rows: [row('bordo', ['file|n1', `url|${url('b1')}`]), row('siyah', [`url|${url('s1')}`])], mediaFiles: [file('n1')],
      mediaStrip: ['file|n1', ...strip('b1', 'b2', 's1', 's2')], pendingRemovalMediaKeys: new Set([key('s2')])
    }), newMediaStepProgress())
    expect(result.galleryChanges).toEqual([{ label: 'bordo', added: 1, removed: 0 }, { label: 'siyah', added: 0, removed: 1 }])
  })

  it('names a card of several colours by all of them, beside another card', async () => {
    const family = {
      id: 'p1', version: 2, mediaUrls: [url('b1'), url('b2')],
      variants: [colourVariant('bordo', 'p1'), colourVariant('kahve', 'p1'), colourVariant('siyah', 'p2')],
      familyGalleries: [{ productId: 'p1', mediaUrls: [url('b1'), url('b2')], variantMediaUrls: [], sizeChartUrl: null }, { productId: 'p2', mediaUrls: [url('s1'), url('s2')], variantMediaUrls: [], sizeChartUrl: null }]
    } as unknown as Product
    const result = await runMediaStep(input({ product: family, rows: [row('bordo', []), row('kahve', []), row('siyah', [])], mediaStrip: strip('b1', 's1'), pendingRemovalMediaKeys: new Set([key('b2'), key('s2')]) }), newMediaStepProgress())
    expect(result.galleryChanges).toEqual([{ label: 'bordo + kahve', added: 0, removed: 1 }, { label: 'siyah', added: 0, removed: 1 }])
  })
})
