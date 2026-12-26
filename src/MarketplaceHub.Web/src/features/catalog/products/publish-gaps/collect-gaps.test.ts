import { describe, expect, it } from 'vitest'
import { collectPublishGaps, filterPublishGaps, productGapsHolding, productsFilter } from './collect-gaps'
import type { PublicationGap } from '../../publication-server-readiness'
import { publicationBlockingIssues } from '../../product-editor/publication-readiness'
import { emptyMaterial, entry, missingValue, readinessOf, unmapped } from '../../../../test/publish-gaps'

const stores = [{ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol' }, { id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada' }, { id: 'n11', platformCode: 'N11', displayName: 'N11' }]
// A gap only the send names (POST /products/publication-readiness), as the server answers it: the store's field and the panel value by id and name.
const sent = (changes: Partial<PublicationGap>): PublicationGap => ({ code: 'ATTRIBUTE_VALUE_MAPPING_REQUIRED', severity: 'BLOCK', scope: 'MAPPING', field: 'attributeValues', title: 'Değer Eşlemesi', fix: 'VALUE_MAPPING',
  message: "'Standart Kol' değeri güncel Pazarama değer listesinde eşlenmemiş.", brandId: null, categoryId: null, externalAttributeId: 'kol', attributeName: 'Kol Tipi', localValueId: 'standart', valueName: 'Standart Kol', variantSku: null, variantId: null, ...changes })
const gomlek = { categoryId: 'gomlek', categoryName: 'Gömlek', categoryScope: '20', categoryScopeName: 'Gömlek' }
const cellStates = (row: ReturnType<typeof collectPublishGaps>['categories'][number]) => Object.fromEntries([...row.cells].map(([id, cell]) => [id, cell.state]))

// Live, 22 Dec 2026 (Pazarama and N11): a missing value stood beside its own row as a required field "Değer Eşlemesi" that "is not mapped".
describe('a gap only the send names', () => {
  const kol = { attribute: 'Kol Tipi', detail: '“Standart Kol” için değer eşlemesi yok.', state: 'values' as const, externalAttributeId: 'kol', localValueId: 'standart', fix: { externalAttributeId: 'kol', attributeName: 'Kol Tipi', localValueId: 'standart', valueLabel: 'Standart Kol' } }

  it('is one value row with the window’s own finding of it, never a field that is not mapped', () => {
    const gaps = collectPublishGaps(readinessOf({ n11: [entry('a1', 'A', { mappingIssues: [kol] }), entry('b1', 'B', { serverGaps: [sent({})] })] }), stores)
    expect(gaps.fields).toEqual([])
    expect(gaps.total).toBe(1)
    expect(gaps.values.map(gap => [gap.name, gap.fieldName, gap.externalAttributeId, gap.localValueId, gap.valueLabel, gap.models.map(model => model.key)])).toEqual([['Kol Tipi', 'Kol Tipi', 'kol', 'standart', 'Standart Kol', ['A', 'B']]])
  })

  it('keeps two values of one field, and the same value of two fields, apart', () => {
    const gaps = collectPublishGaps(readinessOf({ n11: [entry('a1', 'A', { serverGaps: [sent({}), sent({ localValueId: 'uzun', valueName: 'Uzun Kol' }), sent({ externalAttributeId: 'manset', attributeName: 'Manşet' })] })] }), stores)
    expect(gaps.values.map(gap => [gap.name, gap.valueLabel]).sort()).toEqual([['Kol Tipi', 'Standart Kol'], ['Kol Tipi', 'Uzun Kol'], ['Manşet', 'Standart Kol']])
  })

  it('names the field that is not mapped and opens it; without its name it claims none', () => {
    const field = { code: 'REQUIRED_ATTRIBUTE_MISSING', field: 'attributes', title: 'Özellik Eşlemesi', fix: 'ATTRIBUTE_MAPPING', message: 'x', localValueId: null, valueName: null }
    const gaps = collectPublishGaps(readinessOf({ n11: [entry('a1', 'A', { serverGaps: [sent({ ...field, externalAttributeId: 'yaka', attributeName: 'Yaka' }), sent({ ...field, externalAttributeId: null, attributeName: null })] })] }), stores)
    expect(gaps.fields.map(gap => [gap.fieldName, gap.externalAttributeId, gap.unnamed])).toEqual([['Yaka', 'yaka', undefined], ['Özellik Eşlemesi', undefined, true]])
  })

  it('leads to the product when only its form can give the field a value the store lists', () => {
    const gaps = collectPublishGaps(readinessOf({ n11: [entry('a1', 'A', { serverGaps: [sent({ fix: 'PRODUCT_FIELD', localValueId: null, valueName: null }), sent({ fix: 'PRODUCT_FIELD', externalAttributeId: 'yaka', attributeName: 'Yaka', localValueId: null })] })] }), stores)
    expect(gaps.products.map(gap => [gap.label, gap.opens])).toEqual([['Kol Tipi', 'attributeValues'], ['Yaka', 'attributeValues']])
    // Refused by the send, so not said to be the panel's own required field.
    expect(gaps.products.map(gap => [gap.panel, gap.asking, gap.models[0].sent])).toEqual(Array.from({ length: 2 }, () => [false, [], sent({}).message]))
  })
})

describe('collectPublishGaps', () => {
  it('counts decisions: one category over many products and colours is one row per store', () => {
    const records = [['a1', 'A'], ['a2', 'A'], ['b1', 'B']] as const
    const gaps = collectPublishGaps(readinessOf({
      ty: records.map(([id, model]) => entry(id, model)),
      hb: records.map(([id, model]) => entry(id, model, unmapped)),
      n11: [...records.map(([id, model]) => entry(id, model, unmapped)), entry('c1', 'C', { ...gomlek, ...unmapped })]
    }), stores)
    expect(gaps.total).toBe(3)
    expect([...gaps.byStore]).toEqual([['hb', 1], ['n11', 2]])
    expect(gaps.categories.map(row => [row.name, row.models, cellStates(row)])).toEqual([
      ['Bluz', 2, { ty: 'mapped', hb: 'gap', n11: 'gap' }],
      ['Gömlek', 1, { ty: 'unknown', hb: 'unknown', n11: 'gap' }]
    ])
    const cell = gaps.categories[0].cells.get('hb')!
    expect(cell.state === 'gap' && cell.gap.models).toEqual([{ key: 'A', code: 'A', productIds: ['a1', 'a2'] }, { key: 'B', code: 'B', productIds: ['b1'] }])
  })

  it('keeps a mapped category as a decision to change, with what it is mapped to, also when no store lacks it', () => {
    const wrong = { categoryScope: '1000066', categoryScopeName: 'Gömlek & Bluz', categoryScopePath: 'Bebek Giyim / Kız Bebek / Gömlek & Bluz' }
    const gaps = collectPublishGaps(readinessOf({
      ty: [entry('a1', 'A'), entry('b1', 'B')],
      n11: [entry('a1', 'A', { ...wrong, mappingIssues: [missingValue('xl', 'XL')] }), entry('b1', 'B', wrong)]
    }), stores)
    expect(gaps.total).toBe(1)
    expect(gaps.categories.map(row => [row.name, row.models, cellStates(row)])).toEqual([['Bluz', 2, { ty: 'mapped', hb: 'unknown', n11: 'mapped' }]])
    const cell = gaps.categories[0].cells.get('n11')!
    expect(cell.state === 'mapped' && cell.gap && [cell.gap.key, cell.gap.current, cell.gap.models.map(model => model.key)])
      .toEqual(['category:n11:bluz', { externalId: '1000066', name: 'Gömlek & Bluz', path: 'Bebek Giyim / Kız Bebek / Gömlek & Bluz' }, ['A', 'B']])
    // A store's own list shows its mapped categories too, so the wrong one is changed beside the values it brought.
    expect(filterPublishGaps(gaps, 'n11').categories.map(row => [...row.cells.keys()])).toEqual([['n11']])
  })

  it('keeps a mapping that no longer counts apart from a missing one, with the category it was saved to', () => {
    const gaps = collectPublishGaps(readinessOf({ hb: [entry('a1', 'A', { ...unmapped, categoryMapping: 'stale', savedCategoryId: '411' })] }), stores)
    const cell = gaps.categories[0].cells.get('hb')!
    expect(cell.state === 'gap' && [cell.gap.stale, cell.gap.savedCategoryId]).toEqual([true, '411'])
  })

  it('lists a value once per store, marketplace category and field, the sizes in size order', () => {
    const gaps = collectPublishGaps(readinessOf({
      ty: [
        entry('a1', 'A', { ...gomlek, mappingIssues: [missingValue('3xl', '3XL'), missingValue('xl', 'XL')] }),
        entry('a2', 'A', { ...gomlek, mappingIssues: [missingValue('xl', 'XL'), missingValue('2xl', '2XL')] }),
        entry('b1', 'B', { mappingIssues: [missingValue('xl', 'XL', 'beden', 'stale')] })
      ],
      hb: [entry('a1', 'A', { ...gomlek, mappingIssues: [missingValue('xl', 'XL')] })]
    }), stores)
    expect(gaps.values.map(gap => [gap.connectionId, gap.categoryNames.join(), gap.valueLabel, gap.stale, gap.models.flatMap(model => model.productIds)])).toEqual([
      ['ty', 'Gömlek', 'XL', false, ['a1', 'a2']], ['ty', 'Gömlek', '2XL', false, ['a2']], ['ty', 'Gömlek', '3XL', false, ['a1']],
      ['ty', 'Kadın Bluz', 'XL', true, ['b1']],
      ['hb', 'Gömlek', 'XL', false, ['a1']]
    ])
    expect(gaps.total).toBe(5)
  })

  it('asks nothing for a record already on the store, and says so in the category cell', () => {
    const gaps = collectPublishGaps(readinessOf({ ty: [entry('a1', 'A', { skipped: true })], hb: [entry('a1', 'A', unmapped)] }), stores)
    expect(gaps.total).toBe(1)
    expect(cellStates(gaps.categories[0])).toEqual({ ty: 'live', hb: 'gap', n11: 'unknown' })
  })

  it('names what is empty on the products once across the stores, whoever found it', () => {
    // The panel's own required field, and the same attribute asked for by Hepsiburada's mapped Kumaş Tipi.
    const asked = { attribute: 'Kumaş Tipi', detail: 'Zorunlu Hepsiburada özelliği için değer yok.', state: 'no-value' as const, externalAttributeId: '7', productAttribute: { id: 'a-mat', name: 'Materyal' } }
    const gaps = collectPublishGaps(readinessOf({
      ty: [entry('a1', 'A', { productGaps: [emptyMaterial] })],
      hb: [entry('a1', 'A', { productGaps: [emptyMaterial], mappingIssues: [asked] }), entry('b1', 'B', { mappingIssues: [asked] })]
    }), stores)
    expect(gaps.products).toHaveLength(1)
    expect(gaps.products[0]).toMatchObject({ label: 'Materyal', attributeId: 'a-mat', problem: 'empty', connectionIds: ['ty', 'hb'] })
    expect(gaps.products[0].models.map(model => [model.code, model.productIds])).toEqual([['A', ['a1']], ['B', ['b1']]])
    expect([gaps.total, gaps.productTotal, gaps.byStore.size]).toEqual([1, 1, 0])
  })

  it('says who needs a field, and which models the missing field window can fill', () => {
    const asked = { attribute: 'Kumaş Tipi', detail: 'Değer yok.', state: 'no-value' as const, externalAttributeId: '7', productAttribute: { id: 'a-mat', name: 'Materyal' } }
    const desi = { field: 'desi', label: 'Desi', problem: 'empty' as const, detail: 'Desi boş.' }
    const fillable = new Map([['a-mat', 'list' as const], ['a-not', 'typed' as const]])
    const gaps = collectPublishGaps(readinessOf({
      ty: [entry('a1', 'A', { fillable, productGaps: [emptyMaterial, desi] }), entry('b1', 'B', { ...gomlek, productGaps: [{ ...emptyMaterial, problem: 'variants' }] })],
      hb: [entry('a1', 'A', { fillable, productGaps: [emptyMaterial, desi], mappingIssues: [asked] })]
    }), stores)
    const [material, size] = gaps.products
    expect([material.panel, material.asking]).toEqual([true, [{ connectionId: 'hb', fieldName: 'Kumaş Tipi' }]])
    expect(material.models.map(model => [model.code, model.categoryId, model.here])).toEqual([['A', 'bluz', true], ['B', 'gomlek', false]])
    expect([size.panel, size.asking, size.models[0].here]).toEqual([true, [], true])
    // A typed value the store refuses: the window helps only where there are values to choose.
    const custom = (id: string, name: string) => ({ attribute: name, detail: 'Serbest değer alınmaz.', state: 'custom' as const, externalAttributeId: '7', productAttribute: { id, name } })
    const typed = collectPublishGaps(readinessOf({ hb: [entry('a1', 'A', { fillable, mappingIssues: [custom('a-mat', 'Materyal'), custom('a-not', 'Not')] })] }), stores)
    expect(typed.products.map(gap => [gap.label, gap.panel, gap.models[0].here])).toEqual([['Materyal', false, true], ['Not', false, false]])
  })

  it('names its gaps with the words of the publish card’s chips', () => {
    const productGaps = [emptyMaterial, { field: 'desi', label: 'Desi', problem: 'empty' as const, detail: 'Desi boş.' }]
    const mappingIssues = [
      { attribute: 'Kumaş Tipi', detail: 'Değer yok.', state: 'no-value' as const, externalAttributeId: '7', productAttribute: { id: 'a-mat', name: 'Materyal' } },
      // The panel's Kalıp, which the store calls Kalıp Tipi.
      { ...missingValue('dar', 'Dar', '8'), attribute: 'Kalıp', fix: { externalAttributeId: '8', attributeName: 'Kalıp Tipi', localValueId: 'dar', valueLabel: 'Dar' } },
      { attribute: 'Yaka', detail: 'Eşleme yok.', state: 'unmapped' as const, externalAttributeId: '9' },
      // Mapped to an attribute the product's category does not have.
      { attribute: 'Desen', detail: 'Değer yok.', state: 'no-value' as const, externalAttributeId: '10' }
    ]
    const card = publicationBlockingIssues([{ title: 'Kategori ve Seçenekler', detail: '', gaps: productGaps }], [], mappingIssues, null, 'Hepsiburada')
    const gaps = collectPublishGaps(readinessOf({ hb: [entry('a1', 'A', { productGaps, mappingIssues })] }), stores)
    const listed = [...gaps.products.map(gap => gap.label), ...gaps.values.map(gap => gap.name), ...gaps.fields.map(gap => gap.fieldName)]
    expect(listed.sort()).toEqual(card.map(issue => issue.attribute).sort())
    expect(gaps.total).toBe(card.length)
    expect(gaps.fields.map(gap => [gap.fieldName, Boolean(gap.absent)])).toEqual([['Yaka', false], ['Desen', true]])
  })

  it('counts a model’s variants without a picture once, as every colour card reads the whole model', () => {
    // GET /products/{id} answers every colour card's variants: each of MZ067-05's records counts its 33 variants and their 20 without
    // a picture. A record read at another moment (a3) does not add up; the larger count stands until they are read again.
    const image = { field: 'variantImages', label: 'Varyant Görselleri', problem: 'variants' as const, detail: 'Varyant görseli yok.' }
    const colours = [
      entry('a1', 'MZ067-05', { productGaps: [image], variantCount: 33, variantsWithoutMedia: 20 }), entry('a2', 'MZ067-05', { productGaps: [image], variantCount: 33, variantsWithoutMedia: 20 }),
      entry('a3', 'MZ067-05', { productGaps: [image], variantCount: 33, variantsWithoutMedia: 15 })
    ]
    const gaps = collectPublishGaps(readinessOf({ ty: colours, hb: colours }), stores)
    expect(gaps.images).toEqual([{ kind: 'images', key: 'images:MZ067-05', model: { key: 'MZ067-05', code: 'MZ067-05', productIds: ['a1', 'a2', 'a3'] }, variantCount: 33, missingCount: 20, connectionIds: ['ty', 'hb'] }])
  })

  it('calls a model picture-less only when none of its records has a picture', () => {
    const bare = [{ field: 'images', label: 'Ürün Görseli', problem: 'empty' as const, detail: 'Ürün görseli yok.' }, { field: 'variantImages', label: 'Varyant Görselleri', problem: 'variants' as const, detail: 'Varyant görseli yok.' }]
    const pictured = [bare[1]]
    const imagesOf = (records: Parameters<typeof entry>[]) => collectPublishGaps(readinessOf({ ty: records.map(args => entry(...args)) }), stores).images
    expect(imagesOf([['a1', 'MZ070', { productGaps: bare, variantCount: 6, variantsWithoutMedia: 6 }], ['a2', 'MZ070', { productGaps: bare, variantCount: 6, variantsWithoutMedia: 6 }]])[0].noPicture).toBe(true)
    // One colour card has pictures: the model has something to assign from, whichever card was read first.
    for (const order of [[bare, pictured], [pictured, bare]])
      expect(imagesOf(order.map((productGaps, index) => [`a${index}`, 'MZ071', { productGaps, variantCount: 6, variantsWithoutMedia: 3 }] as Parameters<typeof entry>))[0].noPicture).toBeUndefined()
    // The record's read says whether the model holds a picture on any colour card; that answer wins over its own card's.
    expect(imagesOf([['a1', 'MZ072', { productGaps: bare, variantCount: 6, variantsWithoutMedia: 3, modelHasPicture: true }]])[0].noPicture).toBeUndefined()
    expect(imagesOf([['a1', 'MZ073', { productGaps: pictured, variantCount: 6, variantsWithoutMedia: 6, modelHasPicture: false }]])[0].noPicture).toBe(true)
  })

  it('opens a field with no mapping as its own decision; Web Color waits until the category is mapped', () => {
    const webColor = { field: 'webColor', label: 'Web Color', problem: 'setup' as const, detail: 'Web Color eşleştirilmemiş.' }
    const field = { attribute: 'Kumaş Tipi', detail: 'Eşleme yok.', state: 'unmapped' as const, externalAttributeId: '7' }
    const gaps = collectPublishGaps(readinessOf({
      ty: [entry('a1', 'A', { productGaps: [webColor], mappingIssues: [field] }), entry('b1', 'B', { mappingIssues: [field] }), entry('c1', 'C', { ...gomlek, ...unmapped, productGaps: [webColor] })]
    }), stores)
    expect(gaps.fields.map(gap => [gap.fieldName, gap.externalAttributeId, gap.categoryId, gap.models.length, gap.issues.length])).toEqual([['Web Color', undefined, 'bluz', 1, 0], ['Kumaş Tipi', '7', 'bluz', 2, 1]])
    expect(gaps.products).toEqual([])
  })

  // L44-2: the first model leaves Materyal empty, the second holds a text the store refuses: each says its own.
  it('keeps each model’s own problem in a field’s row, whichever came first', () => {
    const custom = { ...emptyMaterial, problem: 'variants' as const, detail: 'Materyal metni listeden seçilmeli.' }
    const row = (first: object, second: object) => collectPublishGaps(readinessOf({ ty: [entry('a1', 'A', { productGaps: [first as typeof emptyMaterial] }), entry('b1', 'B', { productGaps: [second as typeof emptyMaterial] })] }), stores).products[0].models.map(model => [model.code, model.problem])
    expect(row(emptyMaterial, custom)).toEqual([['A', 'empty'], ['B', 'variants']])
    expect(row(custom, emptyMaterial)).toEqual([['A', 'variants'], ['B', 'empty']])
  })

  it('gives a failed check, an unread product and a closed connection rows of their own', () => {
    const gaps = collectPublishGaps(readinessOf({
      ty: [entry('a1', 'A', { checkError: 'Trendyol özellik bilgisi alınamadı.' }), entry('b1', 'B', { ...gomlek, checkError: 'Trendyol özellik bilgisi alınamadı.' }), entry('x', 'X', { unread: 'Ürün okunamadı.' })],
      hb: [entry('a1', 'A', { connectionGaps: [{ attribute: 'İzin', detail: 'Yok' }] }), entry('b1', 'B', { connectionGaps: [{ attribute: 'İzin', detail: 'Yok' }] }), entry('x', 'X', { unread: 'Ürün okunamadı.' })]
    }), stores)
    expect(gaps.checks.map(check => [check.connectionId, check.productIds, check.categories.map(category => category.name)])).toEqual([['ty', ['a1', 'b1'], ['Bluz', 'Gömlek']], [null, ['x'], []]])
    expect(gaps.connections).toEqual([{ kind: 'connection', key: 'connection:hb:İzin', connectionId: 'hb', title: 'İzin', detail: 'Yok' }])
    expect([gaps.total, gaps.productTotal]).toEqual([3, 1])
  })

  it('counts a category whose fields are still on their way as waiting, and only holds back the values of lists not here yet', () => {
    const gaps = collectPublishGaps(readinessOf({
      n11: [entry('a1', 'A', { fetchingList: true, missingValueLists: ['renk'], mappingIssues: [missingValue('xl', 'XL'), missingValue('haki', 'Haki', 'renk')] })]
    }), stores)
    expect(gaps.waiting).toEqual([{ key: 'category:n11:bluz', connectionId: 'n11', categoryId: 'bluz', categoryName: 'Bluz' }])
    expect(gaps.values.map(gap => gap.valueLabel)).toEqual(['XL'])
    expect(gaps.total).toBe(1)
  })
})

describe('filterPublishGaps', () => {
  const gaps = collectPublishGaps(readinessOf({
    ty: [entry('a1', 'A', { productGaps: [emptyMaterial], mappingIssues: [missingValue('xl', 'XL')] })],
    hb: [entry('a1', 'A', { ...unmapped, productGaps: [emptyMaterial] })],
    n11: [entry('a1', 'A', unmapped)]
  }), stores)

  it('lists one store’s own decisions, or what is missing on the products', () => {
    expect(gaps.total).toBe(4)
    const hb = filterPublishGaps(gaps, 'hb')
    expect([hb.total, hb.categories.map(row => [...row.cells.keys()]), hb.values.length, hb.products.length]).toEqual([1, [['hb']], 0, 0])
    const products = filterPublishGaps(gaps, productsFilter)
    expect([products.total, products.products.length, products.categories.length]).toEqual([1, 1, 0])
    expect(filterPublishGaps(gaps, '')).toBe(gaps)
  })

  it('says which product gaps hold a store back', () => {
    expect(productGapsHolding(gaps, 'hb').products).toHaveLength(1)
    expect(productGapsHolding(gaps, 'n11').products).toHaveLength(0)
  })
})
