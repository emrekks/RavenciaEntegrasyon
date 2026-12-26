// The server of "Eksikleri Gider"'s variant picture tests: model MZ067-05 with ten colour cards and 33 variants (S, M, L; XL in Siyah,
// Beyaz and Lacivert) in the panel category Bluz, mapped on Hepsiburada with no required field. A colour card is read as the edit page
// reads it (GET /products/{id}): its own pictures, every colour card's variants with their own pictures and the card they are saved on,
// and each card's gallery (familyGalleries). As live RYP004 keeps them, a colour card has two pictures in its gallery and the same two
// on its first size; Kahverengi and Mavi have none at all, so their six variants go out with no picture.
// `ryp004` adds live RYP004 as it is stored (six colour cards of M, L and XL, every card's pictures in its gallery and on one size): no
// variant lacks a picture; `taba` adds a seventh RYP004 colour card, Taba, with no picture. `bare` adds model MZ070 (two colour cards) with
// no picture at all. PUT /files/product-media-reconcile writes a
// variant's own pictures.
import { everyCardReady, productViews } from './publication-readiness-answers'
import { testProduct, testVariant } from './product'
import type { Product } from '../features/catalog/shared'

type ApiModule = typeof import('../shared/api')
type Card = { id: string; code: string; colour: string; sizes: string[]; gallery: string[] }

const slug = (value: string) => value.toLocaleLowerCase('tr-TR').replace(/ı/g, 'i').replace(/ç/g, 'c').replace(/ğ/g, 'g').replace(/ö/g, 'o').replace(/ş/g, 's').replace(/ü/g, 'u')
export const picture = (colour: string, index: number, code = 'MZ067-05') => `https://cdn.ravencia.test/${slug(code)}/${slug(colour)}-${index}.jpg`
const bareColours = ['Kahverengi', 'Mavi']
const mz067 = (): Card[] => ['Siyah', 'Beyaz', 'Lacivert', 'Bej', 'Kahverengi', 'Haki', 'Bordo', 'Gri', 'Ekru', 'Mavi'].map(colour => ({
  id: `mz067-${slug(colour)}`, code: 'MZ067-05', colour, sizes: ['Siyah', 'Beyaz', 'Lacivert'].includes(colour) ? ['S', 'M', 'L', 'XL'] : ['S', 'M', 'L'],
  gallery: bareColours.includes(colour) ? [] : [picture(colour, 1), picture(colour, 2)]
}))
const ryp004 = (taba = false): Card[] => ['Haki', 'Kahverengi', 'Lacivert', 'Mor', 'Siyah', 'Zümrüt', ...(taba ? ['Taba'] : [])].map(colour => ({
  id: `ryp004-${slug(colour)}`, code: 'RYP004', colour, sizes: ['M', 'L', 'XL'], gallery: colour === 'Taba' ? [] : [picture(colour, 1, 'RYP004'), picture(colour, 2, 'RYP004')]
}))
const mz070 = (): Card[] => ['Siyah', 'Beyaz'].map(colour => ({ id: `mz070-${slug(colour)}`, code: 'MZ070', colour, sizes: ['S', 'M', 'L'], gallery: [] }))

type Options = { ryp004?: boolean; taba?: boolean; bare?: boolean }
const fresh = (options: Options = {}) => {
  const cards = [...mz067(), ...(options.ryp004 || options.taba ? ryp004(options.taba) : []), ...(options.bare ? mz070() : [])]
  // variant id → its own saved pictures: a card's gallery on one size (the first; XL for RYP004, as on live).
  const holder = (card: Card) => card.code === 'RYP004' ? 'XL' : card.sizes[0]
  const media = new Map<string, string[]>(cards.flatMap(card => card.sizes.map(size => [`${card.id}-${size}`, size === holder(card) ? card.gallery : []] as const)))
  return { cards, media, refused: new Map<string, string>(), puts: [] as Array<Record<string, unknown>>, calls: [] as string[] }
}
export const family = fresh()
export const resetFamily = (options: Options = {}) => Object.assign(family, fresh(options))
export const cardIds = () => family.cards.map(card => card.id)

// A colour card as GET /products/{id} answers it: the whole model's variants, the family's pictures, galleries and options.
export function cardView(id: string): Product {
  const opened = family.cards.find(card => card.id === id)!
  const cards = family.cards.filter(card => card.code === opened.code)
  const own = (card: Card, size: string) => family.media.get(`${card.id}-${size}`) ?? []
  const variants = cards.flatMap(card => card.sizes.map((size, index) => testVariant({
    id: `${card.id}-${size}`, productId: card.id, sku: `${card.code}-${slug(card.colour).toUpperCase()}-${size}`, barcode: `86900${cards.indexOf(card)}${index}`, modelCode: card.code,
    optionSignature: `Renk:${card.colour}_Beden:${size}`, options: { Renk: card.colour, Beden: size }, salePrice: 899.9, listPrice: 1199.9, onHand: 12, available: 12, desi: 1,
    mediaUrls: own(card, size)
  })))
  return testProduct({
    id, title: `${opened.code} Kadın Triko Bluz ${opened.colour}`, description: 'Yumuşak dokulu triko bluz.', brandId: 'ravencia', categoryId: 'bluz', modelCode: opened.code, familyKey: opened.code,
    vatRate: 10, deliveryDays: 2, warrantyMonths: 0, variants, mediaUrls: opened.gallery, primaryImageUrl: opened.gallery[0] ?? null,
    familyMediaUrls: cards.flatMap(card => card.gallery), familyProductIds: cards.map(card => card.id),
    familyGalleries: cards.map(card => ({ productId: card.id, mediaUrls: card.gallery, variantMediaUrls: [...new Set(card.sizes.flatMap(size => own(card, size)))], sizeChartUrl: null })),
    options: [{ id: `${opened.code}-renk`, label: 'Renk', values: cards.map(card => ({ id: `renk-${slug(card.colour)}`, label: card.colour })) },
      { id: `${opened.code}-beden`, label: 'Beden', values: ['S', 'M', 'L', 'XL'].map(size => ({ id: `beden-${size}`, label: size })) }]
  })
}

function respond(original: ApiModule, path: string, init?: RequestInit): unknown {
  const url = new URL(path, 'http://x')
  const method = init?.method ?? 'GET'
  if (url.pathname === '/products/publication-readiness') return everyCardReady(init)
  if (url.pathname === '/products/views') return productViews(init, productId => respond(original, `/products/${productId}`))
  family.calls.push(`${method} ${url.pathname}`)
  if (url.pathname === '/files/product-media-reconcile' && method === 'PUT') {
    const body = JSON.parse(String(init!.body)) as { productId: string; variantId: string; items: Array<{ url: string; sortOrder: number }> }
    family.puts.push(body)
    if (!body.variantId.startsWith(`${body.productId}-`)) throw new original.ApiRequestError('Ürün varyantı bulunamadı.', 404, 'RESOURCE_NOT_FOUND')
    const refused = family.refused.get(body.variantId)
    if (refused) throw new original.ApiRequestError(refused, 404, 'PRODUCT_MEDIA_NOT_FOUND')
    family.media.set(body.variantId, body.items.map(item => item.url))
    return { productId: body.productId, variantId: body.variantId, mediaCount: body.items.length }
  }
  if (/^\/products\/[\w-]+$/.test(url.pathname)) return cardView(url.pathname.split('/').pop()!)
  if (url.pathname.endsWith('/attribute-requirements')) return []
  if (url.pathname.includes('/publication-status/')) return { actualStatus: 'UNKNOWN', lastJobStatus: null }
  if (url.pathname.startsWith('/mappings/categories/')) return { externalId: '10', snapshotId: 'cats', status: 'VERIFIED', version: 1 }
  if (url.pathname === '/reference-data/categories') return { snapshotId: 'cats', items: [{ externalId: '10', name: 'Kadın Bluz', path: 'Giyim > Kadın Bluz', isActive: true, isLeaf: true }] }
  if (/^\/reference-data\/categories\/\w+\/attributes$/.test(url.pathname)) return { snapshotId: 'attrs', items: [] }
  return []
}

/** The api module with the family behind it: `vi.mock('…/shared/api', async original => (await import('…/test/publish-gaps-family')).familyApi(await original()))`. */
export function familyApi(original: ApiModule) {
  const answer = (path: string, init?: RequestInit) => Promise.resolve().then(() => respond(original, path, init))
  return { ...original, hubApi: answer, hubPoll: answer, loadAllPages: () => Promise.resolve({ items: [{ id: 'bluz', name: 'Bluz' }], nextCursor: null, hasMore: false }) }
}
