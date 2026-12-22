import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, useLocation } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// The product's form over a publish window: a saved card without a description, opened there on that field.
const fixture = vi.hoisted(() => ({ description: '', version: 1, writes: [] as string[] }))
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const { noteWriteEnded } = await import('../../../shared/api/writes')
  const product = () => ({
    id: 'p1', version: fixture.version, title: 'Yonca Elbise', description: fixture.description, brandId: 'b1', categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-12-01T10:00:00Z', warrantyMonths: 0, deliveryDays: 2, vatRate: 10,
    variants: [{ id: 'v1', version: 1, sku: 'RYP010-S', barcode: '8690000000017', modelCode: 'RYP010', optionSignature: '-', status: 'ACTIVE', weight: null, width: null, height: null, length: null, desi: 1, onHand: 3, available: 3, inventoryVersion: 1,
      offerId: null, listPrice: 100, salePrice: 90, defaultListPrice: 100, defaultSalePrice: 90, currency: 'TRY', vatRate: 10, vatInclusion: 'INCLUDED', roundingMode: null, safetyStock: 0, mediaUrls: ['https://cdn.example/a.jpg'], options: {}, attributes: [] }],
    primaryImageUrl: 'https://cdn.example/a.jpg', totalStock: 3, startingPrice: 90, currency: 'TRY', modelCode: 'RYP010', activePlatforms: [], mediaUrls: ['https://cdn.example/a.jpg'], attributes: [], familyProductIds: ['p1']
  })
  const respond = async (path: string, init?: RequestInit) => {
    if (path === '/products/publication-readiness') return (await import('../../../test/publication-readiness-answers')).everyCardReady(init)
    if (path === '/catalog/variant-codes/taken') return { items: [] }
    if (init?.method && init.method !== 'GET') { fixture.writes.push(`${init.method} ${path}`); fixture.version += 1; noteWriteEnded(); return product() }
    if (path === '/products/p1') return product()
    return path.endsWith('/attribute-requirements') ? [] : null
  }
  const lists: Record<string, unknown[]> = {
    '/connections': [{ id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada', externalStoreId: '1', status: 'ACTIVE', externalWritesEnabled: true }],
    '/catalog/categories': [{ id: 'c1', name: 'Elbise', isLeaf: true, isActive: true, path: 'Elbise', depth: 0, version: 1 }], '/catalog/brands': [{ id: 'b1', name: 'Ravencia', isActive: true, version: 1 }] }
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(async (path: string) => ({ items: Object.entries(lists).find(([key]) => path.startsWith(key))?.[1] ?? [], nextCursor: null, hasMore: false })) }
})

import { queryKeys } from '../../../shared/api/query-keys'
import { noteWriteEnded } from '../../../shared/api/writes'
import { cleanup, render, settleWhileBusy, type, until } from '../../../test/render'
import { NewProductPage } from './ProductEditorPages'
import ProductEditorWindow from './ProductEditorWindow'

document.execCommand = () => true
let client: QueryClient
const onClose = vi.fn()
beforeEach(() => { onClose.mockReset(); Object.assign(fixture, { description: '', version: 1, writes: [] }); client = new QueryClient({ defaultOptions: { queries: { retry: false } } }); client.setQueryData(queryKeys.me(), { role: 'OWNER' }) })
afterEach(() => cleanup())

let address = ''
function Where() { address = useLocation().pathname; return null }
const open = async (field: string) => {
  render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/products']}><Where /><main><ProductEditorWindow productId="p1" field={field} onClose={onClose} /></main></MemoryRouter></QueryClientProvider>)
  await until(() => document.querySelector('.product-editor-window h2')?.textContent === 'Yonca Elbise' && !document.querySelector('.is-hydrating'), 'the product in the window')
  await settleWhileBusy(client, 3)
}
const editor = () => document.querySelector<HTMLElement>('.product-editor-window')!
const closeButton = () => editor().querySelector<HTMLButtonElement>('.modal-close')!
const selectedStep = () => editor().querySelector('.product-add-steptabs [aria-selected="true"]')!.getAttribute('data-step')

describe('the product’s form over a publish window', () => {
  it('opens on the step of the field and has no publish step: publishing goes on underneath', async () => {
    await open('attributes')
    expect(selectedStep()).toBe('2')
    expect([...editor().querySelectorAll('.product-add-steptabs [data-step]')].map(tab => tab.getAttribute('data-step'))).toEqual(['1', '2', '3'])
    expect(editor().querySelector('.publish-platform-card')).toBeNull()
    expect(editor().querySelector('.platform-update-split')).toBeNull()
    expect(address).toBe('/products')
  })

  it('closes at once when nothing changed, and says nothing was saved', async () => {
    await open('description')
    expect(selectedStep()).toBe('1')
    act(() => closeButton().click())
    expect(onClose).toHaveBeenCalledExactlyOnceWith(false)
  })

  it('asks before it drops unsaved changes', async () => {
    await open('title')
    type(editor().querySelector<HTMLInputElement>('.product-title-field input')!, 'Yeni Ad')
    await settleWhileBusy(client, 2)
    act(() => closeButton().click())
    expect(onClose).not.toHaveBeenCalled()
    const dialogs = [...document.querySelectorAll<HTMLElement>('[role="dialog"], [role="alertdialog"]')].filter(dialog => !dialog.classList.contains('product-editor-window'))
    expect(dialogs).toHaveLength(1)
    const buttons = [...dialogs[0].querySelectorAll<HTMLButtonElement>('button')]
    act(() => buttons.find(button => button.textContent === 'Sil ve Kapat')!.click())
    expect(onClose).toHaveBeenCalledExactlyOnceWith(false)
  })

  it('says that something was saved, so the window under it checks the product again', async () => {
    await open('description')
    act(() => noteWriteEnded())
    act(() => closeButton().click())
    expect(onClose).toHaveBeenCalledExactlyOnceWith(true)
  })

  it('saves in its own form over the popup it was opened from: the popup is not submitted, and stays', async () => {
    const editing = import('./ProductEditorWindow')
    render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/products']}><Where /><main><NewProductPage editProductId="p1" publishOnly /></main></MemoryRouter></QueryClientProvider>)
    await editing
    await settleWhileBusy(client, 12)
    const chip = [...document.querySelectorAll<HTMLButtonElement>('button.publish-issue-chip')].find(item => item.textContent === 'Açıklama')
    act(() => (chip ?? document.querySelector<HTMLButtonElement>('.publish-steps-trigger')!).click())
    if (!chip) act(() => [...document.querySelectorAll<HTMLButtonElement>('button.publish-issue-chip')].find(item => item.textContent === 'Açıklama')!.click())
    await until(() => document.querySelector('.product-editor-window h2')?.textContent === 'Yonca Elbise' && !document.querySelector('.is-hydrating'), 'the product in the window')
    await settleWhileBusy(client, 3)
    // Both forms are in the page at once: no id stands twice.
    const ids = [...document.querySelectorAll('[id]')].map(element => element.id)
    expect(ids.filter((id, index) => ids.indexOf(id) !== index)).toEqual([])
    type(editor().querySelector<HTMLInputElement>('.product-title-field input')!, 'Yeni Ad')
    await settleWhileBusy(client, 2)
    fixture.description = 'Uzun elbise.'
    await act(async () => { editor().querySelector<HTMLButtonElement>('button[data-submit-intent="save"], button[data-submit-intent="draft"]')!.click() })
    await settleWhileBusy(client, 5)
    expect(fixture.writes).toEqual(['PATCH /products/p1'])
    expect(address).toBe('/products')
    act(() => closeButton().click())
    expect(document.querySelector('.product-editor-window')).toBeNull()
    expect(document.querySelector('form#product-publish-form')).not.toBeNull()
  })
})
