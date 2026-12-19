import { describe, expect, it } from 'vitest'
import { testProduct, testVariant } from '../../test/product'
import { cardsSharedByColours, draftVariantsWithoutPicture, holdsPicture, publishedPictures, savedModelHasPicture, savedVariantsWithoutPicture } from './variant-pictures'

// Live RYP004 as stored (17 Dec 2026): six colour cards of M, L and XL; each card's two pictures are in its gallery and on its XL.
const colours = ['Haki', 'Kahverengi', 'Lacivert', 'Mor', 'Siyah', 'Zümrüt']
const url = (colour: string, index: number) => `/api/v1/files/product-media/ryp004-${colour.toLocaleLowerCase('tr-TR')}-${index}.jpg`
const chart = '/api/v1/files/product-media/ryp004-beden-tablosu.jpg'
type Change = { gallery?: string[]; xl?: string[]; m?: string[]; chartUrl?: string }
function ryp004(change: (colour: string) => Change = () => ({})) {
  const cards = colours.map(colour => ({ colour, id: `ryp004-${colour.toLocaleLowerCase('tr-TR')}`, gallery: [url(colour, 1), url(colour, 2)], ...change(colour) }))
  const variants = cards.flatMap(card => ['M', 'L', 'XL'].map(size => testVariant({
    id: `${card.id}-${size}`, productId: card.id, sku: `RYP004-${size}`, options: { Renk: card.colour, Beden: size },
    mediaUrls: size === 'XL' ? card.xl ?? card.gallery : size === 'M' ? card.m ?? [] : []
  })))
  return testProduct({
    id: cards[0].id, variants, mediaUrls: cards[0].gallery,
    familyGalleries: cards.map(card => ({ productId: card.id, mediaUrls: card.gallery, variantMediaUrls: [...(card.xl ?? card.gallery), ...(card.m ?? [])], sizeChartUrl: card.chartUrl ?? null }))
  })
}
const missing = (product: ReturnType<typeof ryp004>, cardId?: string) => savedVariantsWithoutPicture(product, cardId).map(variant => variant.id)

describe('publishedPictures: the server’s PublicationVariantMedia order', () => {
  const none = new Map<string, Set<string>>()
  it('takes the own pictures, else the gallery less other colours’ pictures, else the whole gallery, else the card’s variants’ pictures', () => {
    expect(publishedPictures({ own: ['a', 'a'], gallery: ['g'], cardVariants: ['v'], colour: 'haki', assignedColours: none })).toEqual(['a'])
    expect(publishedPictures({ own: [], gallery: ['g'], cardVariants: ['v'], colour: 'haki', assignedColours: none })).toEqual(['g'])
    // The gallery's only picture is assigned to Mor's sizes alone: the whole gallery goes all the same.
    expect(publishedPictures({ own: [], gallery: ['g'], cardVariants: ['v'], colour: 'haki', assignedColours: new Map([['g', new Set(['mor'])]]) })).toEqual(['g'])
    expect(publishedPictures({ own: [], gallery: ['g', 'h'], cardVariants: [], colour: 'haki', assignedColours: new Map([['g', new Set(['mor'])]]) })).toEqual(['h'])
    expect(publishedPictures({ own: [], gallery: [], cardVariants: ['v', 'v', 'w'], colour: 'haki', assignedColours: none })).toEqual(['v', 'w'])
  })
  it('counts nothing but the size chart as no picture', () => {
    const charts = new Set([chart])
    expect(holdsPicture([chart], charts)).toBe(false)
    expect(holdsPicture([`url|${chart}`], charts)).toBe(false)
    expect(holdsPicture([], charts)).toBe(false)
    expect(holdsPicture([chart, url('Haki', 1)], charts)).toBe(true)
    // An upload not saved yet is a picture.
    expect(holdsPicture(['file|upload-1'], charts)).toBe(true)
  })
})

describe('a saved model', () => {
  it('has every RYP004 variant with a picture: the sizes without their own go with their card’s gallery', () => {
    expect(missing(ryp004())).toEqual([])
    expect(savedModelHasPicture(ryp004())).toBe(true)
  })

  it('names the variants of a colour card that holds no picture', () => {
    const product = ryp004(colour => colour === 'Mor' ? { gallery: [], xl: [] } : {})
    expect(missing(product)).toEqual(['ryp004-mor-M', 'ryp004-mor-L', 'ryp004-mor-XL'])
    expect(missing(product, 'ryp004-haki')).toEqual([])
    expect(savedModelHasPicture(product)).toBe(true)
  })

  it('sends a gallery holding only the size chart as it is, never the pictures on another size: those sizes have no picture', () => {
    const product = ryp004(colour => colour === 'Siyah' ? { gallery: [chart], xl: [url('Siyah', 1), url('Siyah', 2)], chartUrl: chart } : {})
    // Siyah's XL keeps its two pictures (its own); M and L go with the gallery, which is the chart alone.
    expect(missing(product)).toEqual(['ryp004-siyah-M', 'ryp004-siyah-L'])
  })

  it('sends a variant whose own pictures are only the size chart with the chart alone', () => {
    const product = ryp004(colour => colour === 'Lacivert' ? { m: [chart], chartUrl: chart } : {})
    expect(missing(product)).toEqual(['ryp004-lacivert-M'])
  })

  it('goes on to the card’s variants’ pictures when the card has no gallery', () => {
    const product = ryp004(colour => colour === 'Haki' ? { gallery: [], xl: [url('Haki', 1)] } : {})
    expect(missing(product)).toEqual([])
    expect(savedModelHasPicture(testProduct({ variants: [testVariant({ mediaUrls: [] })] }))).toBe(false)
  })
})

describe('the editor’s rows before the save', () => {
  it('names the rows whose outgoing list (variantOutgoingRefs) is empty or the size chart alone', () => {
    const rows = [{ key: 'haki-M' }, { key: 'haki-XL' }, { key: 'mor-M' }, { key: 'zumrut-M' }]
    const outgoing = new Map([['haki-M', { refs: [`url|${url('Haki', 1)}`, `url|${chart}`] }], ['haki-XL', { refs: [`url|${url('Haki', 1)}`] }], ['mor-M', { refs: [`url|${chart}`] }], ['zumrut-M', { refs: [] }]])
    expect(draftVariantsWithoutPicture(rows, outgoing, chart.toLocaleLowerCase('en-US')).map(row => row.key)).toEqual(['mor-M', 'zumrut-M'])
  })
})

// Live MZ048 (19 Dec 2026): eight colours on one card, the card's gallery every colour's pictures. Owner: "Gönderim yapılmadan ürün
// görsellerini eşlemesini istesin".
describe('a card several colours share', () => {
  const gallery = [url('Haki', 1), url('Mor', 1)]
  const shared = (assigned: Record<string, string[]> = {}) => testProduct({
    id: 'mz048', mediaUrls: gallery,
    familyGalleries: [{ productId: 'mz048', mediaUrls: gallery, variantMediaUrls: Object.values(assigned).flat(), sizeChartUrl: null }],
    variants: ['Haki', 'Mor'].flatMap(colour => ['M', 'L'].map(size => testVariant({ id: `${colour}-${size}`, productId: 'mz048', options: { Renk: colour, Beden: size }, mediaUrls: assigned[`${colour}-${size}`] ?? [] })))
  })

  it('finds the cards holding two colours or more', () => {
    expect([...cardsSharedByColours([{ cardId: 'a', colour: 'Haki' }, { cardId: 'a', colour: ' haki ' }, { cardId: 'b', colour: 'Haki' }, { cardId: 'b', colour: 'Mor' }, { cardId: 'c', colour: '' }])]).toEqual(['b'])
  })

  it('names every variant without pictures of its own: the gallery is not its colour’s', () => {
    expect(missing(shared())).toEqual(['Haki-M', 'Haki-L', 'Mor-M', 'Mor-L'])
    expect(missing(shared({ 'Haki-M': [gallery[0]], 'Haki-L': [gallery[0]] }))).toEqual(['Mor-M', 'Mor-L'])
    expect(missing(shared({ 'Haki-M': [gallery[0]], 'Haki-L': [gallery[0]], 'Mor-M': [gallery[1]], 'Mor-L': [gallery[1]] }))).toEqual([])
    expect(savedModelHasPicture(shared())).toBe(true)
  })

  it('judges the editor’s rows the same way: an unassigned row of a shared gallery has none', () => {
    const rows = [{ key: 'haki-M' }, { key: 'haki-L' }, { key: 'mor-M' }]
    const outgoing = new Map([['haki-M', { refs: [`url|${gallery[0]}`], assigned: true }], ['haki-L', { refs: [`url|${gallery[0]}`, `url|${gallery[1]}`], assigned: false }], ['mor-M', { refs: [`url|${gallery[1]}`], assigned: false }]])
    expect(draftVariantsWithoutPicture(rows, outgoing, null, new Set(['haki-M', 'haki-L'])).map(row => row.key)).toEqual(['haki-L'])
    expect(draftVariantsWithoutPicture(rows, outgoing, null).map(row => row.key)).toEqual([])
  })
})
