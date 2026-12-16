import { describe, expect, it } from 'vitest'
import { assignedColoursByPicture, coloursWithMixedPictures, inheritAssignments, variantOutgoingRefs, rowsSharingGallery, plannedCardIdOfNewRow } from './family-gallery-save'
import { variantMediaHint } from './variant-media-options'

// Owner, 11.11.2026: "burdan atama yapıyorum onlar yazsın varyantta görsel olarak"; "neye atarsa onda duracak";
// "bordoya atandı, 3 varyant eşlendi, 4. beden eklenirse o da eşlenmiş olsun renkle".
const refKeyOf = (ref: string) => ref.slice(4).toLowerCase()
const url = (name: string) => `url|https://cdn.example.com/${name}.jpg`
const bordo = [url('bordo-1'), url('bordo-2'), url('bordo-3')]
const siyah = [url('siyah-1'), url('siyah-2')]
const chart = url('beden-tablosu')
type Row = { key: string; mediaRefs: string[]; colour: string; size: string }
const row = (key: string, colour: string, size: string, mediaRefs: string[] = []): Row => ({ key, colour, size, mediaRefs })
const colourOf = (item: Row) => item.colour
const sizeOf = (item: Row) => item.size

// Owner, 12.11.2026: a row added later starts with the pictures its colour’s rows all hold and those its size’s rows
// (in other colours) all hold, pre-selected once; nothing is stored for a colour or a size.
describe('a new row starts with its colour’s and its size’s common pictures', () => {
  const strip = [...siyah, ...bordo, url('xl-detay'), chart]
  const add = (before: Row[], added: Row[]) => inheritAssignments(before, [...before, ...added], colourOf, sizeOf, strip).slice(before.length).map(item => item.mediaRefs)

  it('gives a fourth Bordo size the three pictures every Bordo size holds', () => {
    const before = [row('b-l', 'Bordo', 'L', bordo), row('b-xl', 'Bordo', 'XL', bordo), row('b-2xl', 'Bordo', '2XL', bordo)]
    const after = inheritAssignments(before, [...before, row('b-3xl', 'Bordo', '3XL')], colourOf, sizeOf, strip)
    expect(after.map(item => item.mediaRefs)).toEqual([bordo, bordo, bordo, bordo])
    // Every Bordo size then goes with the same list (one Trendyol content, one picture list).
    expect(coloursWithMixedPictures(after.map(item => ({ colour: item.colour, refs: item.mediaRefs })))).toEqual([])
  })

  it('gives an XL in a new colour the picture every XL holds, and nothing of another colour', () => {
    const detail = url('xl-detay')
    const before = [row('b-xl', 'Bordo', 'XL', [...bordo, detail]), row('s-xl', 'Siyah', 'XL', [...siyah, detail]), row('s-l', 'Siyah', 'L', siyah)]
    expect(add(before, [row('k-xl', 'Kahverengi', 'XL')])).toEqual([[detail]])
  })

  it('joins the colour’s and the size’s common pictures in the gallery order, once each', () => {
    const detail = url('xl-detay')
    const before = [row('b-l', 'Bordo', 'L', bordo), row('b-2xl', 'Bordo', '2XL', [...bordo, siyah[0]]), row('s-xl', 'Siyah', 'XL', [detail, ...siyah]), row('h-xl', 'Haki', 'XL', [detail, bordo[0]])]
    // Bordo XL: Bordo’s three (L and 2XL) and the detail every XL holds, in the strip’s order, bordo-1 once.
    expect(add(before, [row('b-xl', 'Bordo', 'XL')])).toEqual([[...bordo, detail]])
  })

  it('takes nothing from a size only one other colour holds (its pictures are that colour’s)', () => {
    const before = [row('b-xl', 'Bordo', 'XL', bordo)]
    expect(add(before, [row('s-xl', 'Siyah', 'XL')])).toEqual([[]])
  })

  it('takes nothing from a colour one of whose rows lacks the picture', () => {
    const before = [row('b-l', 'Bordo', 'L', bordo), row('b-xl', 'Bordo', 'XL')]
    expect(add(before, [row('b-2xl', 'Bordo', '2XL')])).toEqual([[]])
  })

  it('leaves a new colour in a new size empty', () => {
    const before = [row('b-l', 'Bordo', 'L', bordo), row('s-l', 'Siyah', 'L', siyah)]
    expect(add(before, [row('k-3xl', 'Kahverengi', '3XL')])).toEqual([[]])
  })

  it('keeps a row that already has pictures and every saved row as they are', () => {
    const before = [row('b-l', 'Bordo', 'L', bordo)]
    const own = row('b-xl', 'Bordo', 'XL', [url('ozel')])
    expect(inheritAssignments(before, [...before, own], colourOf, sizeOf, strip)[1]).toBe(own)
  })
})

describe('what a row goes to the marketplace with (its icon count)', () => {
  const strip = [...siyah, ...bordo, chart]
  const assigned = assignedColoursByPicture([{ colour: 'Bordo', refs: bordo }])

  it('is exactly the assignment for an assigned row, in the strip order, chart last', () => {
    const result = variantOutgoingRefs({ rowRefs: [bordo[2], bordo[0]], rowCardId: 'bordo', rowColour: 'Bordo', strip, owners: null, assignedColours: assigned, chartRef: chart })
    expect(result).toEqual({ refs: [bordo[0], bordo[2], chart], assigned: true })
  })

  it('is the gallery without the other colours’ assigned pictures for an unassigned row', () => {
    const result = variantOutgoingRefs({ rowRefs: [], rowCardId: 'siyah', rowColour: 'Siyah', strip, owners: null, assignedColours: assigned, chartRef: chart })
    expect(result).toEqual({ refs: [...siyah, chart], assigned: false })
  })

  it('names the colours whose sizes go with different lists (Trendyol keeps one list per colour)', () => {
    expect(coloursWithMixedPictures([{ colour: 'Siyah', refs: siyah }, { colour: 'Siyah', refs: [siyah[0]] }, { colour: 'Bordo', refs: bordo }, { colour: 'bordo', refs: bordo }])).toEqual(['Siyah'])
  })
})

// Owner, 16.12.2026: a copy made new (one card, 21 pictures, 7 colours, none assigned) showed "21" on every row; "0 yazması
// lazım". The icon's number only: an unassigned row shows its card's count when the pictures are its colour's alone.
describe('the picture icon of an unassigned row (rowsSharingGallery + variantMediaHint)', () => {
  const colours = ['Siyah', 'Bordo', 'Mavi', 'Yeşil', 'Kırmızı', 'Beyaz', 'Gri']
  const pictures = Array.from({ length: 21 }, (_, index) => url(`mz072-${index + 1}`))
  const oneCard = colours.flatMap(colour => ['S', 'M', 'L'].map(size => ({ key: `${colour}-${size}`, cardId: 'card-1', colour })))
  const shown = (rows: Array<{ key: string; cardId: string; colour: string; refs?: string[] }>, persisted: boolean, strip: string[]) => {
    const shared = rowsSharingGallery(rows, persisted)
    const assigned = assignedColoursByPicture(rows.map(item => ({ colour: item.colour, refs: item.refs ?? [] })))
    return new Map(rows.map(item => {
      const outgoing = variantOutgoingRefs({ rowRefs: item.refs ?? [], rowCardId: item.cardId, rowColour: item.colour, strip, owners: null, assignedColours: assigned, chartRef: null })
      return [item.key, variantMediaHint(outgoing, null, shared.has(item.key) ? { trimmed: false } : undefined).count]
    }))
  }

  it('one card with 7 colours, none assigned: every row shows 0', () => {
    expect([...shown(oneCard, true, pictures).values()].every(count => count === 0)).toBe(true)
  })

  it('some colours assigned: those show their count, the others 0', () => {
    const rows = oneCard.map(item => item.colour === 'Siyah' ? { ...item, refs: pictures.slice(0, 3) } : item)
    const counts = shown(rows, true, pictures)
    expect(counts.get('Siyah-S')).toBe(3)
    expect(counts.get('Bordo-S')).toBe(0)
    expect(counts.get('Gri-L')).toBe(0)
  })

  it('separate cards (MZ051BYC shape): every unassigned row keeps its card’s 4 pictures', () => {
    const card = (name: string) => ['S', 'M'].map(size => ({ key: `${name}-${size}`, cardId: `card-${name}`, colour: name }))
    const rows = [...card('Siyah'), ...card('Bordo')]
    const counts = shown(rows, true, [...siyah, ...bordo])
    expect(rowsSharingGallery(rows, true).size).toBe(0)
    expect(counts.get('Siyah-S')).toBe(5)
  })

  it('a card of one colour and a product with no colour option show the count', () => {
    const one = [{ key: 'a', cardId: 'c', colour: 'Siyah' }, { key: 'b', cardId: 'c', colour: 'Siyah' }]
    expect(rowsSharingGallery(one, true).size).toBe(0)
    expect(rowsSharingGallery(one, false).size).toBe(0)
    const none = [{ key: 'a', cardId: 'c', colour: '' }, { key: 'b', cardId: 'c', colour: '' }]
    expect(rowsSharingGallery(none, true).size).toBe(0)
    expect(rowsSharingGallery(none, false).size).toBe(0)
  })

  it('the create and copy form (no stored cards, every row its own "new:<colour>" card) with two colours shows 0', () => {
    const rows = ['Siyah', 'Bordo'].flatMap(colour => ['S', 'M'].map(size => ({ key: `${colour}-${size}`, cardId: `new:${colour.toLocaleLowerCase('tr-TR')}`, colour })))
    expect(rowsSharingGallery(rows, false).size).toBe(4)
    expect([...shown(rows, false, [...siyah, ...bordo]).values()]).toEqual([0, 0, 0, 0])
    expect(rowsSharingGallery(rows.slice(0, 2), false).size).toBe(0)
  })

  it('a new colour added to a saved one-card product: it shows 0 while the pictures it goes with also go to the saved colour', () => {
    const rows = [{ key: 'a', cardId: 'card-1', colour: 'Siyah' }, { key: 'b', cardId: 'card-1', colour: 'Siyah' }, { key: 'c', cardId: 'new:mavi', colour: 'Mavi' }]
    const gallery = pictures.slice(0, 12).map(refKeyOf)
    expect(rowsSharingGallery(rows, true, new Map([['a', gallery], ['b', gallery], ['c', gallery]]))).toEqual(new Set(['c']))
    // Siyah's rows hold 3 pictures of their own: the other 9 go to Mavi alone, its count stays.
    const own = gallery.slice(0, 3)
    expect(rowsSharingGallery(rows, true, new Map([['a', own], ['b', own], ['c', gallery.slice(3)]])).size).toBe(0)
  })
})

// Owner, 16.12.2026 (MZ066): the variants of a saved one-card product deleted and created again showed a green 12 on
// every new row, 0 after the save. A NEW row (card id new:...) shows 0 when no picture it goes with is its colour's alone.
describe('the picture icon of a new row of an edited product (rowsSharingGallery with the outgoing pictures)', () => {
  const gallery = Array.from({ length: 12 }, (_, index) => refKeyOf(url(`mz066-${index + 1}`)))
  const recreated = (colours: string[]) => colours.flatMap(colour => ['S', 'M', 'L', 'XL'].map(size => ({ key: `${colour}-${size}`, cardId: `new:${colour.toLocaleLowerCase('tr-TR')}`, colour })))
  const everyoneGoesWith = (rows: Array<{ key: string }>, keys: string[]) => new Map(rows.map(item => [item.key, keys]))

  it('all variants created again (4 colours x 4 sizes), nothing assigned: every row shows 0', () => {
    const rows = recreated(['Siyah', 'Bej', 'Mavi', 'Yeşil'])
    expect(rowsSharingGallery(rows, true, everyoneGoesWith(rows, gallery)).size).toBe(16)
  })

  it('the same colours as before while the saved card still exists in the gallery list: still 0', () => {
    const rows = recreated(['Siyah', 'Bej'])
    expect(rowsSharingGallery(rows, true, everyoneGoesWith(rows, gallery)).size).toBe(8)
  })

  it('a single-colour product with its rows created again keeps its count', () => {
    const rows = recreated(['Siyah'])
    expect(rowsSharingGallery(rows, true, everyoneGoesWith(rows, gallery)).size).toBe(0)
  })

  it('a new size of a saved colour (an unassigned row of the same colour) is not a shared row of another colour', () => {
    const rows = [{ key: 'a', cardId: 'card-1', colour: 'Siyah' }, { key: 'b', cardId: 'new:siyah', colour: 'Siyah' }]
    expect(rowsSharingGallery(rows, true, everyoneGoesWith(rows, gallery)).size).toBe(0)
  })

  it('a new colour in a family of separate cards that only gets the new uploads (they go to every colour): 0', () => {
    const upload = refKeyOf(url('yeni-yukleme'))
    const rows = [{ key: 'a', cardId: 'card-siyah', colour: 'Siyah' }, { key: 'b', cardId: 'card-bordo', colour: 'Bordo' }, { key: 'c', cardId: 'new:mavi', colour: 'Mavi' }]
    const outgoing = new Map([['a', [...siyah.map(refKeyOf), upload]], ['b', [...bordo.map(refKeyOf), upload]], ['c', [upload]]])
    expect(rowsSharingGallery(rows, true, outgoing)).toEqual(new Set(['c']))
  })

  it('a colour renamed on a new row is judged by its new name', () => {
    const rows = [...recreated(['Siyah']), { key: 'r', cardId: 'new:lacivert', colour: 'Lacivert' }]
    expect(rowsSharingGallery(rows, true, everyoneGoesWith(rows, gallery)).size).toBe(5)
  })

  it('first creation / copy form: unassigned colours share the whole gallery (0); one colour left with its own pictures keeps its count', () => {
    const rows = recreated(['Siyah', 'Bej'])
    expect(rowsSharingGallery(rows, false, everyoneGoesWith(rows, gallery)).size).toBe(8)
    const outgoing = new Map(rows.map(item => [item.key, item.colour === 'Siyah' ? gallery.slice(0, 3) : gallery.slice(3)]))
    expect(rowsSharingGallery(rows, false, outgoing).size).toBe(0)
  })

  it('a new row with no picture to go with shows 0', () => {
    const rows = recreated(['Siyah', 'Bej'])
    expect(rowsSharingGallery(rows, true, everyoneGoesWith(rows, [])).size).toBe(8)
  })
})

// The card a new row of an edited product will be saved to (the server's ProductFamilyVariantPlacement.Place), so the
// icon judges it by the card it really lands on (live MZ066: 16 variants deleted and created again went into the SAME
// one-card product, not into new cards).
describe('the card a new row lands on (plannedCardIdOfNewRow)', () => {
  const saved = (productId: string, colour: string, deleting = false) => ({ productId, colour, deleting })
  const plan = (colour: string, savedRows: ReturnType<typeof saved>[], family = ['card-1'], opened = 'card-1') => plannedCardIdOfNewRow({ openedProductId: opened, familyProductIds: family, savedRows, colour })

  it('all variants deleted and created again in a one-card product: every colour lands on the opened card', () => {
    const old = ['Siyah', 'Bej'].flatMap(colour => ['S', 'M'].map(() => saved('card-1', colour, true)))
    expect(['Siyah', 'Bej', 'Mavi', 'Yeşil'].map(colour => plan(colour, old))).toEqual(['card-1', 'card-1', 'card-1', 'card-1'])
  })

  it('a new size of an existing colour lands on the card holding that colour', () => {
    const rows = [saved('card-siyah', 'Siyah'), saved('card-bordo', 'Bordo')]
    expect(plan('Bordo', rows, ['card-siyah', 'card-bordo'], 'card-siyah')).toBe('card-bordo')
    expect(plan('BORDO', rows, ['card-siyah', 'card-bordo'], 'card-siyah')).toBe('card-bordo')
  })

  it('a colour no card holds: the opened card in a one-card family, its own new card in a family of colour cards', () => {
    expect(plan('Mavi', [saved('card-1', 'Siyah')])).toBe('card-1')
    expect(plan('Mavi', [saved('card-siyah', 'Siyah'), saved('card-bordo', 'Bordo')], ['card-siyah', 'card-bordo'], 'card-siyah')).toBe('new:mavi')
  })

  it('a colour whose rows are all being deleted still lands on its card (a card whose rows are all replaced keeps its new ones)', () => {
    const rows = [saved('card-siyah', 'Siyah', true), saved('card-bordo', 'Bordo')]
    expect(plan('Siyah', rows, ['card-siyah', 'card-bordo'], 'card-bordo')).toBe('card-siyah')
  })

  it('a row with no colour, or a family with no colour on any row, lands on the opened card', () => {
    expect(plan('', [saved('card-siyah', 'Siyah'), saved('card-bordo', 'Bordo')], ['card-siyah', 'card-bordo'], 'card-siyah')).toBe('card-siyah')
    expect(plan('Mavi', [saved('card-1', ''), saved('card-2', '')], ['card-1', 'card-2'], 'card-1')).toBe('card-1')
  })

  it('several cards hold the colour: a card of that colour alone, then the opened card', () => {
    const rows = [saved('card-a', 'Siyah'), saved('card-a', 'Bej'), saved('card-b', 'Siyah')]
    expect(plan('Siyah', rows, ['card-a', 'card-b'], 'card-a')).toBe('card-b')
  })

  it('the owner’s flow: variants created again on a card that holds its pictures show 0 with all pictures, a new size shows the colour’s number', () => {
    const gallery = Array.from({ length: 12 }, (_, index) => refKeyOf(url(`mz066-${index + 1}`)))
    const old = [saved('card-1', 'Siyah', true), saved('card-1', 'Bej', true)]
    const rows = ['Siyah', 'Bej', 'Mavi', 'Yeşil'].flatMap(colour => ['S', 'M'].map(size => ({ key: `${colour}-${size}`, colour, cardId: plan(colour, old) })))
    expect(new Set(rows.map(item => item.cardId))).toEqual(new Set(['card-1']))
    const outgoing = new Map(rows.map(item => [item.key, gallery]))
    expect(rowsSharingGallery(rows, true, outgoing).size).toBe(8)
    // one colour only: its count stays
    const one = rows.filter(item => item.colour === 'Siyah')
    expect(rowsSharingGallery(one, true, new Map(one.map(item => [item.key, gallery]))).size).toBe(0)
  })
})
