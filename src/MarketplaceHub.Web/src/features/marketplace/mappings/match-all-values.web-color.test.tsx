import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render, settleWhileBusy, waitFor } from '../../../test/render'

// Owner, 1 Jan 2027: the automatic match gives Web Color from the colour and stays as it is. These pairs were taken before the fix that
// keeps an open Web Color choice from deleting pairs saved meanwhile, and are the same after it.
type ValueMapping = { id: string; localId: string; externalId: string; version: number; snapshotId: string; status: string; scopeExternalId: string; connectionId: string }
const state = vi.hoisted(() => ({ valueMappings: [] as ValueMapping[], writes: [] as string[] }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const tunik = { id: 'tunik', name: 'Tunik', path: 'Tunik', isActive: true, isLeaf: true }
  const renk = { id: 'renk', name: 'Renk', code: 'RENK', isActive: true, roles: [], values: ['Siyah', 'lacivert', 'EKRU', 'Bej', 'Koyu Yeşil', 'Vizon'].map(value => ({ id: value, value, isActive: true })) }
  const categoryMapping = { id: 'cm', connectionId: 'ty', localId: 'tunik', externalId: '605', scopeExternalId: '', status: 'VERIFIED', snapshotId: 'cats', version: 1 }
  const field = (externalId: string, name: string, allowsCustomValue: boolean) => ({ externalId, name, isActive: true, isRequired: true, allowsCustomValue })
  const headingMapping = (externalId: string) => ({ id: `am-${externalId}`, connectionId: 'ty', localId: 'renk', externalId, scopeExternalId: '605', status: 'VERIFIED', snapshotId: 'attrs', version: 1 })
  const respond = async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    if (method === 'PUT' && path.startsWith('/mappings/attribute-values/')) {
      const localId = decodeURIComponent(path.split('/')[3])
      const body = JSON.parse(String(init?.body)) as { externalId: string; snapshotId: string; scopeExternalId: string }
      state.writes.push(`PUT ${localId}=${body.externalId}`)
      const saved = { id: `m-${localId}`, localId, externalId: body.externalId, version: 1, snapshotId: body.snapshotId, status: 'VERIFIED', scopeExternalId: body.scopeExternalId, connectionId: 'ty' }
      state.valueMappings = [...state.valueMappings.filter(item => item.localId !== localId), saved]
      return saved
    }
    if (method !== 'GET') { state.writes.push(`${method} ${path}`); return true }
    if (path.startsWith('/mappings/categories/tunik')) return categoryMapping
    if (path.startsWith('/mappings/categories')) return [categoryMapping]
    if (path.startsWith('/catalog/categories/tunik/attribute-requirements')) return [{ categoryId: 'tunik', attributeId: 'renk', role: 'OPTION', isRequired: true, attribute: renk }]
    if (path.startsWith('/reference-data/categories/605/attributes/348/values')) return { snapshotId: 'web', resourceType: 'ATTRIBUTE_VALUES', items: ['Siyah', 'Lacivert', 'Ekru', 'Bej', 'Yeşil', 'Kahverengi'].map(name => ({ externalId: `w-${name}`, name, isActive: true })) }
    if (path.startsWith('/reference-data/categories/605/attributes')) return { snapshotId: 'attrs', resourceType: 'CATEGORY_ATTRIBUTES', items: [field('47', 'Renk', true), field('348', 'Web Color', false)] }
    if (path.startsWith('/reference-data/categories')) return { snapshotId: 'cats', items: [{ externalId: '605', name: 'Tunik', path: 'Giyim / Tunik', isActive: true, isLeaf: true }] }
    if (path.startsWith('/mappings/attribute-values')) return state.valueMappings.map(item => ({ ...item }))
    if (path.startsWith('/mappings/attributes')) return [headingMapping('47'), headingMapping('348')]
    if (path.startsWith('/mappings/attribute-name-hints')) return {}
    if (path.startsWith('/mappings/conflicts')) return { sameCategory: [], crossCategory: [] }
    if (path.includes('/attribute-defaults')) return []
    return null
  }
  return {
    ...original,
    hubApi: vi.fn(respond),
    hubPoll: vi.fn(respond),
    loadAllPages: vi.fn(async (path: string) => ({ items: path.startsWith('/catalog/categories') ? [tunik] : [renk] }))
  }
})

import { ProductCategoryFieldsDialog } from './MappingPages'

afterEach(cleanup)

it('Tüm Değerleri Eşle gives each colour the Web Color of its name, keeps the pair chosen by hand and removes none', async () => {
  // Vizon was paired by hand with a differently named Web Color.
  state.valueMappings = [{ id: 'm-Vizon', localId: 'Vizon', externalId: 'w-Kahverengi', version: 1, snapshotId: 'web', status: 'VERIFIED', scopeExternalId: '605/348', connectionId: 'ty' }]
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const settle = () => settleWhileBusy(client, 6, 5)
  render(<QueryClientProvider client={client}>
    <ProductCategoryFieldsDialog platformCode="TRENDYOL" connectionId="ty" localCategoryId="tunik" focus={{ items: [], initialExternalAttributeId: '348' }} onClose={() => undefined} />
  </QueryClientProvider>)
  await waitFor(() => document.querySelector('.web-color-panel-value'))
  await settle()

  await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.trim() === 'Tüm Değerleri Eşle')!.click() })
  await settle()

  expect(state.valueMappings.map(item => `${item.localId}=${item.externalId}`).sort()).toEqual(['Bej=w-Bej', 'EKRU=w-Ekru', 'Siyah=w-Siyah', 'Vizon=w-Kahverengi', 'lacivert=w-Lacivert'])
  expect([...state.writes].sort()).toEqual(['PUT Bej=w-Bej', 'PUT EKRU=w-Ekru', 'PUT Siyah=w-Siyah', 'PUT lacivert=w-Lacivert'])
})
