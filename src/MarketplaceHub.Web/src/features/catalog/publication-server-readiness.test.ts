import { QueryClient } from '@tanstack/react-query'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const hubApi = vi.hoisted(() => vi.fn())
vi.mock('../../shared/api', async original => ({ ...(await original<typeof import('../../shared/api')>()), hubApi }))

import { serverReadinessBatcher, storeAnswer, withServerGaps, type PublicationGap, type PublicationReadinessItem } from './publication-server-readiness'
import type { PublishGapIssue } from './product-editor/publish-gap-issues'

const gap = (changes: Partial<PublicationGap>): PublicationGap => ({ code: 'X', severity: 'BLOCK', scope: 'PRODUCT', field: 'title', title: 'Ürün Adı', message: 'Pazarama ürün adı 1-100 karakter olmalıdır.', fix: 'PRODUCT_FIELD', brandId: null, categoryId: null, externalAttributeId: null, ...changes })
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

  it('joins several refusals of one subject and leaves warnings out', () => {
    const merged = withServerGaps([], [gap({ message: 'Bir.' }), gap({ message: 'İki.' }), gap({ severity: 'WARN', message: 'Üç.' })])
    expect(merged.map(entry => entry.detail)).toEqual(['Bir. İki.'])
  })
})

describe('one store over the colour cards of a model', () => {
  it('blocks only when no card can go; cards already there or on their way do not count', () => {
    expect(storeAnswer([item('a', 'BLOCKED', [gap({})]), item('b', 'BLOCKED', [gap({})]), item('c', 'ALREADY_THERE'), item('d', 'IN_PROGRESS')])).toMatchObject({ gaps: [{ code: 'X' }], partial: [], blockedCards: 2 })
    expect(storeAnswer([item('a', 'BLOCKED', [gap({})]), item('b', 'READY')])).toMatchObject({ gaps: [], partial: [{ code: 'X' }], blockedCards: 1 })
    expect(storeAnswer([item('a', 'ALREADY_THERE')])).toMatchObject({ gaps: [], partial: [] })
  })
})

describe('the bulk window asks many records in few requests', () => {
  beforeEach(() => { hubApi.mockReset() })
  it('sends the records asked for together in one request and gives each its own answer', async () => {
    hubApi.mockImplementation(async (_path: string, init: { body: string }) => ({ items: (JSON.parse(init.body) as { productIds: string[] }).productIds.map(id => item(id, id === 'b' ? 'BLOCKED' : 'READY')) }))
    const ask = serverReadinessBatcher(new QueryClient(), ['c1'])
    const [a, b] = await Promise.all([ask('a'), ask('b')])
    expect(hubApi).toHaveBeenCalledTimes(1)
    expect([a[0].state, b[0].state]).toEqual(['READY', 'BLOCKED'])
  })
})
