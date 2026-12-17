import { describe, expect, it } from 'vitest'
import { testProduct, testVariant } from '../../test/product'
import { draftVariantsWithoutPicture, savedModelHasPicture, savedVariantsWithoutPicture, variantHasPicture } from './variant-pictures'

// Live RYP004 as stored (17 Dec 2026): six colour cards of M, L and XL; each card's two pictures are in its gallery and on its XL.
const colours = ['Haki', 'Kahverengi', 'Lacivert', 'Mor', 'Siyah', 'Zümrüt']
const url = (colour: string, index: number) => `/api/v1/files/product-media/ryp004-${colour.toLocaleLowerCase('tr-TR')}-${index}.jpg`
const chart = '/api/v1/files/product-media/ryp004-beden-tablosu.jpg'
function ryp004(change: (colour: string) => { gallery?: string[]; xl?: string[] } = () => ({})) {
  const cards = colours.map(colour => ({ colour, id: `ryp004-${colour.toLocaleLowerCase('tr-TR')}`, gallery: change(colour).gallery ?? [url(colour, 1), url(colour, 2)], xl: change(colour).xl }))
  const variants = cards.flatMap(card => ['M', 'L', 'XL'].map(size => testVariant({
    id: `${card.id}-${size}`, productId: card.id, sku: `RYP004-${size}`, options: { Renk: card.colour, Beden: size }, mediaUrls: size === 'XL' ? card.xl ?? card.gallery : []
  })))
  return testProduct({
    id: cards[0].id, variants, mediaUrls: cards[0].gallery,
    familyGalleries: cards.map(card => ({ productId: card.id, mediaUrls: card.gallery, variantMediaUrls: card.xl ?? card.gallery, sizeChartUrl: null }))
  })
}

describe('variantHasPicture: the server’s PublicationVariantMedia', () => {
  it('takes the variant’s own pictures, else any picture its colour card holds, never the size chart alone', () => {
    const charts = new Set([chart])
    expect(variantHasPicture([url('Haki', 1)], [], charts)).toBe(true)
    expect(variantHasPicture([], [url('Haki', 1)], charts)).toBe(true)
    expect(variantHasPicture([], [], charts)).toBe(false)
    expect(variantHasPicture([`url|${chart}`], [chart], new Set(['/api/v1/files/product-media/ryp004-beden-tablosu.jpg']))).toBe(false)
    // An upload not saved yet is a picture.
    expect(variantHasPicture(['file|upload-1'], [], charts)).toBe(true)
  })
})

describe('a saved model', () => {
  it('has every RYP004 variant with a picture: the sizes without their own go with their card’s gallery', () => {
    expect(savedVariantsWithoutPicture(ryp004())).toEqual([])
    expect(savedModelHasPicture(ryp004())).toBe(true)
  })

  it('names the variants of a colour card that holds no picture, or only the size chart', () => {
    const product = ryp004(colour => colour === 'Mor' ? { gallery: [], xl: [] } : colour === 'Siyah' ? { gallery: [chart], xl: [] } : {})
    const charted = { ...product, familyGalleries: product.familyGalleries!.map(card => card.productId === 'ryp004-siyah' ? { ...card, sizeChartUrl: chart } : card) }
    expect(savedVariantsWithoutPicture(charted).map(variant => variant.id)).toEqual(['ryp004-mor-M', 'ryp004-mor-L', 'ryp004-mor-XL', 'ryp004-siyah-M', 'ryp004-siyah-L', 'ryp004-siyah-XL'])
    expect(savedVariantsWithoutPicture(charted, 'ryp004-mor')).toHaveLength(3)
    expect(savedModelHasPicture(charted)).toBe(true)
  })

  it('reads an answer without the galleries from the variants’ own pictures and the opened card', () => {
    const product = { ...ryp004(), familyGalleries: null }
    // Each card's XL holds its pictures, so its M and L go with them.
    expect(savedVariantsWithoutPicture(product)).toEqual([])
    expect(savedModelHasPicture(testProduct({ variants: [testVariant({ mediaUrls: [] })] }))).toBe(false)
  })
})

describe('the editor’s rows before the save', () => {
  const rows = [{ key: 'haki-M', card: 'haki', mediaRefs: [] }, { key: 'haki-XL', card: 'haki', mediaRefs: [`url|${url('Haki', 1)}`] }, { key: 'mor-M', card: 'mor', mediaRefs: [] }]
  it('counts a row without an assignment as pictured when its card holds a picture after the save', () => {
    const owners = new Map([[url('Haki', 1).toLocaleLowerCase('en-US'), new Set(['haki'])], [url('Mor', 1).toLocaleLowerCase('en-US'), new Set(['mor'])]])
    const strip = [`url|${url('Haki', 1)}`, `url|${url('Mor', 1)}`]
    expect(draftVariantsWithoutPicture({ rows, cardOf: row => row.card, strip, owners, chartKey: null })).toEqual([])
    // Mor's picture leaves the strip: its row goes out with none.
    expect(draftVariantsWithoutPicture({ rows, cardOf: row => row.card, strip: strip.slice(0, 1), owners, chartKey: null }).map(row => row.key)).toEqual(['mor-M'])
    // One card holds the whole strip (no owners).
    expect(draftVariantsWithoutPicture({ rows, cardOf: row => row.card, strip: [], owners: null, chartKey: null }).map(row => row.key)).toEqual(['mor-M'])
  })
})
