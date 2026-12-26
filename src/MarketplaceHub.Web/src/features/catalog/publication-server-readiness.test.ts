import { beforeEach, describe, expect, it, vi } from 'vitest'

const hubApi = vi.hoisted(() => vi.fn())
vi.mock('../../shared/api', async original => ({ ...(await original<typeof import('../../shared/api')>()), hubApi }))

import { noteWriteEnded } from '../../shared/api/writes'
import { readPublicationReadiness, serverReadinessBatcher, storeAnswer, withServerGaps, type PublicationGap, type PublicationReadinessItem } from './publication-server-readiness'
import type { PublishGapIssue } from './product-editor/publish-gap-issues'

const gap = (changes: Partial<PublicationGap>): PublicationGap => ({ code: 'X', severity: 'BLOCK', scope: 'PRODUCT', field: 'title', title: 'Ürün Adı', message: 'Pazarama ürün adı 1-100 karakter olmalıdır.', fix: 'PRODUCT_FIELD', brandId: null, categoryId: null, externalAttributeId: null, attributeName: null, localValueId: null, valueName: null, variantSku: null, variantId: null, ...changes })
const issue = (changes: Partial<PublishGapIssue>): PublishGapIssue => ({ attribute: 'Açıklama', detail: 'Açıklama boş.', mappings: [], ...changes })
const item = (productId: string, state: string, gaps: PublicationGap[] = []): PublicationReadinessItem => ({ productId, connectionId: 'c1', state, gaps })

describe('what only the send refuses', () => {
  it('stands beside the gaps the window found, with the same words', () => {
    const merged = withServerGaps([issue({ field: 'description' })], [gap({})])
    expect(merged.map(entry => [entry.attribute, entry.detail])).toEqual([['Açıklama', 'Açıklama boş.'], ['Ürün Adı', 'Pazarama ürün adı 1-100 karakter olmalıdır.']])
    expect(merged[1].server?.fix).toBe('PRODUCT_FIELD')
  })

  it('is not said twice: a category, a field and a named attribute the window already lists', () => {
    const own = [
      issue({ attribute: 'Kategori eşlemesi' }), issue({ attribute: 'Desi', field: 'desi' }), issue({ attribute: 'Varyant Görselleri', field: 'variantImages' }),
      issue({ attribute: 'Materyal', field: 'attribute:m', mappings: [{ attribute: 'Kumaş', detail: '' }] })
    ]
    expect(withServerGaps(own, [
      gap({ field: 'categoryMapping', fix: 'CATEGORY_MAPPING' }), gap({ field: 'desi' }), gap({ field: 'images' }), gap({ field: 'attributes', message: "Zorunlu Pazarama özelliği 'Kumaş' eşlenmemiş." })
    ])).toEqual(own)
    // Another attribute is another gap.
    expect(withServerGaps(own, [gap({ field: 'attributes', title: 'Özellik Eşlemesi', message: "Zorunlu Pazarama özelliği 'Yaka' eşlenmemiş." })]).at(-1)?.attribute).toBe('Özellik Eşlemesi')
  })

  // Live, 22 Dec 2026 (0074EGM on Pazarama): "3 eksik var" with Kol Tipi, Marka Eşlemesi and Değer Eşlemesi; the last was Kol Tipi again.
  it('keys a missing value by the store field and the panel value: said once, under the field’s name', () => {
    const value = gap({ code: 'ATTRIBUTE_VALUE_MAPPING_REQUIRED', field: 'attributeValues', title: 'Değer Eşlemesi', fix: 'VALUE_MAPPING', message: "'Standart Kol' değeri eşlenmemiş.", externalAttributeId: '5', attributeName: 'Kol Tipi', localValueId: 'v1', valueName: 'Standart Kol' })
    const own = issue({ attribute: 'Kol Tipi', mappings: [{ attribute: 'Kol Tipi', detail: '', externalAttributeId: '5', fix: { externalAttributeId: '5', attributeName: 'Kol Tipi', localValueId: 'v1', valueLabel: 'Standart Kol' } }] })
    const brand = gap({ code: 'BRAND_MAPPING_REQUIRED', field: 'brandMapping', title: 'Marka Eşlemesi', fix: 'BRAND_MAPPING' })
    expect(withServerGaps([own], [value, brand]).map(entry => entry.attribute)).toEqual(['Kol Tipi', 'Marka Eşlemesi'])
    // Another value of the same field: the same chip says both. Another field: a chip of its own.
    const long = { ...value, localValueId: 'v2', valueName: 'Uzun Kol', message: "'Uzun Kol' değeri eşlenmemiş." }
    expect(withServerGaps([], [value, long]).map(entry => [entry.attribute, entry.detail])).toEqual([['Kol Tipi', "'Standart Kol' değeri eşlenmemiş. 'Uzun Kol' değeri eşlenmemiş."]])
    expect(withServerGaps([own], [{ ...value, externalAttributeId: '6', attributeName: 'Kalıp' }]).map(entry => entry.attribute)).toEqual(['Kol Tipi', 'Kalıp'])
  })

  // A size the panel's list does not hold is fixed in the variants, the field's other values in its mappings: two chips, each with its own fix.
  it('keeps an option value outside the panel list apart from the mapping of the same field', () => {
    const outside = gap({ code: 'OPTION_VALUE_MAPPING_REQUIRED', scope: 'VARIANT', field: 'variants', title: 'Varyant Seçenekleri', message: "'Beden: 4XL' seçeneği panelin etkin değerleri arasında yok.", externalAttributeId: '9', attributeName: 'Beden', valueName: '4XL' })
    const own = issue({ attribute: 'Beden', mappings: [{ attribute: 'Beden', detail: '', externalAttributeId: '9', fix: { externalAttributeId: '9', attributeName: 'Beden', localValueId: 'v1', valueLabel: 'M' } }] })
    const merged = withServerGaps([own, issue({ attribute: 'Varyantlar', field: 'variants' })], [outside, { ...outside, valueName: '5XL', message: "'Beden: 5XL' seçeneği panelin etkin değerleri arasında yok." }])
    expect(merged).toHaveLength(3)
    expect([merged[2].attribute, merged[2].server?.field, merged[2].server?.fix]).toEqual(['Beden', 'variants', 'PRODUCT_FIELD'])
    expect(merged[2].detail).toContain('4XL')
    expect(merged[2].detail).toContain('5XL')
    const unmapped = gap({ code: 'ATTRIBUTE_VALUE_MAPPING_REQUIRED', field: 'attributeValues', fix: 'VALUE_MAPPING', externalAttributeId: '9', attributeName: 'Beden', localValueId: 'v2', valueName: 'L' })
    expect(withServerGaps([], [outside, unmapped]).map(entry => entry.server?.fix)).toEqual(['PRODUCT_FIELD', 'VALUE_MAPPING'])
  })

  it('joins several refusals of one subject and leaves warnings out', () => {
    const merged = withServerGaps([], [gap({ message: 'Bir.' }), gap({ message: 'İki.' }), gap({ severity: 'WARN', message: 'Üç.' })])
    expect(merged.map(entry => entry.detail)).toEqual(['Bir. İki.'])
  })
})

describe('one store over the colour cards of a model', () => {
  it('blocks only when no card can go; cards already there or on their way do not count', () => {
    expect(storeAnswer([item('a', 'BLOCKED', [gap({})]), item('b', 'BLOCKED', [gap({})]), item('c', 'ALREADY_THERE'), item('d', 'IN_PROGRESS')], ['a', 'b', 'c', 'd'])).toMatchObject({ gaps: [{ code: 'X' }], partial: [], blockedCards: 2 })
    expect(storeAnswer([item('a', 'BLOCKED', [gap({})]), item('b', 'READY')], ['a', 'b'])).toMatchObject({ gaps: [], partial: [{ code: 'X' }], blockedCards: 1 })
    expect(storeAnswer([item('a', 'ALREADY_THERE')], ['a'])).toMatchObject({ gaps: [], partial: [], unread: false })
  })

  it('says when a card has no answer, or one this build does not know: unknown is never ready', () => {
    expect(storeAnswer([item('a', 'READY')], ['a', 'b']).unread).toBe(true)
    expect(storeAnswer([item('a', 'SOMETHING_NEW')], ['a']).unread).toBe(true)
    expect(storeAnswer([], [null]).unread).toBe(true)
    expect(storeAnswer([{ ...item('a', 'READY'), productId: null }], [null]).unread).toBe(false)
  })
})

describe('the bulk window asks many records in few requests', () => {
  beforeEach(() => { hubApi.mockReset() })
  it('sends the records asked for together in one request and gives each its own answer', async () => {
    hubApi.mockImplementation(async (_path: string, init: { body: string }) => ({ items: (JSON.parse(init.body) as { productIds: string[] }).productIds.map(id => item(id, id === 'b' ? 'BLOCKED' : 'READY')) }))
    const ask = serverReadinessBatcher(['c1'])
    const [a, b] = await Promise.all([ask('a'), ask('b')])
    expect(hubApi).toHaveBeenCalledTimes(1)
    expect([a[0].state, b[0].state]).toEqual(['READY', 'BLOCKED'])
  })

  // Answers in the order the requests were made, when the test lets each one go.
  function heldAnswers() {
    const held: Array<(state: string) => void> = []
    hubApi.mockImplementation((_path: string, init: { body: string }) => new Promise(resolve => {
      const { productIds } = JSON.parse(init.body) as { productIds: string[] }
      held.push(state => resolve({ items: productIds.map(id => item(id, state)) }))
    }))
    return held
  }

  it('a recheck asks again and never takes the answer an earlier run still waits for', async () => {
    const held = heldAnswers()
    const before = serverReadinessBatcher(['c1'])('a')
    await vi.waitFor(() => expect(held).toHaveLength(1))
    const after = serverReadinessBatcher(['c1'])('a')
    await vi.waitFor(() => expect(held).toHaveLength(2))
    held[1]('READY')
    expect((await after)[0].state).toBe('READY')
    held[0]('BLOCKED')
    expect((await before)[0].state).toBe('BLOCKED')
  })

  it('asks a record again when a save ended before its answer came, and keeps the later answer', async () => {
    const held = heldAnswers()
    const ask = serverReadinessBatcher(['c1'])
    const answer = ask('a')
    await vi.waitFor(() => expect(held).toHaveLength(1))
    noteWriteEnded()
    held[0]('BLOCKED')
    await vi.waitFor(() => expect(held).toHaveLength(2))
    held[1]('READY')
    expect((await answer)[0].state).toBe('READY')
    // Each store of the record reads the same answer.
    expect((await ask('a'))[0].state).toBe('READY')
    expect(held).toHaveLength(2)
    // A save after that answer makes it old.
    noteWriteEnded()
    const again = ask('a')
    await vi.waitFor(() => expect(held).toHaveLength(3))
    held[2]('READY')
    expect((await again)[0].state).toBe('READY')
  })

  // The server refuses a request over 50 cards or 20 stores (PublicationReadinessPolicy).
  it('asks a model of more than 50 colour cards, or more than 20 stores, in parts', async () => {
    hubApi.mockImplementation(async (_path: string, init: { body: string }) => {
      const { productIds, connectionIds } = JSON.parse(init.body) as { productIds: string[]; connectionIds: string[] }
      return { items: connectionIds.flatMap(connectionId => productIds.map(productId => ({ productId, connectionId, state: 'READY', gaps: [] }))) }
    })
    const productIds = Array.from({ length: 120 }, (_, index) => `p${index}`)
    const connectionIds = Array.from({ length: 21 }, (_, index) => `c${index}`)
    const items = await readPublicationReadiness({ productIds, connectionIds })
    expect(items).toHaveLength(120 * 21)
    const sizes = hubApi.mock.calls.map(([, init]) => JSON.parse(init.body)).map(body => [body.productIds.length, body.connectionIds.length])
    expect(sizes).toEqual([[50, 20], [50, 20], [20, 20], [50, 1], [50, 1], [20, 1]])
  })
})
