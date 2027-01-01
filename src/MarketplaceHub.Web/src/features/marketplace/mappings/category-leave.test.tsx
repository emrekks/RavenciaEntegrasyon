import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, click, key, render, waitFor, settleWhileBusy } from '../../../test/render'

// The value choices waiting for Kaydet live in the window: closing it asks first, whichever way it is closed.
const state = vi.hoisted(() => ({ writes: [] as string[] }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const tunik = { id: 'tunik', name: 'Tunik', path: 'Tunik', isActive: true, isLeaf: true }
  const beden = { id: 'beden', name: 'Beden', code: 'attribute-beden', isActive: true, roles: [], values: ['1', '2', '3'].map(code => ({ id: `b-${code}`, value: `B ${code}`, isActive: true })) }
  const categoryMapping = { id: 'cm', connectionId: 'n11', localId: 'tunik', externalId: '900', scopeExternalId: '', status: 'VERIFIED', snapshotId: 'cats', version: 1 }
  const list = { snapshotId: 'b-values', resourceType: 'ATTRIBUTE_VALUES', items: ['1', '2', '3'].map(code => ({ externalId: `b-x${code}`, name: `X ${code}`, isActive: true })) }
  const respond = async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    if (method === 'PUT' && path.startsWith('/mappings/attribute-values/')) {
      state.writes.push(`PUT ${path}`)
      // B 2's pair is refused (another window changed it); B 1's goes through.
      if (path.startsWith('/mappings/attribute-values/b-2')) throw new original.ApiRequestError('Eşleme başka bir oturumda değişti.', 409, 'CONFLICT')
      return { id: 'm-new', connectionId: 'n11', snapshotId: 'b-values', localId: 'b-1', scopeExternalId: '900/11', externalId: 'b-x1', status: 'VERIFIED', version: 1 }
    }
    if (path.startsWith('/mappings/categories/tunik')) return categoryMapping
    if (path.startsWith('/mappings/categories')) return [categoryMapping]
    if (path.startsWith('/catalog/categories/tunik/attribute-requirements')) return []
    if (path.startsWith('/reference-data/categories/900/attributes/11/values')) return list
    if (path.startsWith('/reference-data/categories/900/attributes')) return { snapshotId: 'attrs', resourceType: 'CATEGORY_ATTRIBUTES', items: [{ externalId: '11', name: 'Beden', isActive: true, isRequired: true, allowsCustomValue: false }] }
    if (path.startsWith('/reference-data/categories')) return { snapshotId: 'cats', items: [{ externalId: '900', name: 'Tunik', path: 'Giyim / Tunik', isActive: true, isLeaf: true }] }
    if (path.startsWith('/mappings/attribute-value-progress')) return { '11': [] }
    if (path.startsWith('/mappings/attribute-values')) return state.writes.length ? [{ id: 'm-new', localId: 'b-1', externalId: 'b-x1', version: 1, snapshotId: 'b-values', status: 'VERIFIED', scopeExternalId: '900/11', connectionId: 'n11' }] : []
    if (path.startsWith('/mappings/attributes')) return [{ id: 'a1', connectionId: 'n11', localId: 'beden', externalId: '11', scopeExternalId: '900', status: 'VERIFIED', snapshotId: 'attrs', version: 1 }]
    if (path.startsWith('/mappings/attribute-name-hints')) return {}
    if (path.startsWith('/mappings/conflicts')) return { sameCategory: [], crossCategory: [] }
    if (path.includes('/attribute-defaults')) return []
    return null
  }
  return {
    ...original,
    hubApi: vi.fn(respond),
    loadAllPages: vi.fn(async (path: string) => ({ items: path.startsWith('/connections') ? [{ id: 'n11', platformCode: 'N11', status: 'ACTIVE', displayName: 'N11' }] : path.startsWith('/catalog/categories') ? [tunik] : [beden] }))
  }
})

import { MappingPage, ProductCategoryFieldsDialog } from './MappingPages'

let client: QueryClient

afterEach(() => { cleanup(); client.clear() })

const button = (text: string) => [...document.querySelectorAll<HTMLButtonElement>('button')].find(entry => entry.textContent?.trim() === text)
const workspace = () => document.querySelector('.mapping-advanced-modal')
const question = () => document.querySelector('.rv-draft-confirm')
const cross = () => document.querySelector<HTMLButtonElement>('button[aria-label="Kategori çalışma alanını kapat"]')!
const pressOutside = () => act(() => { document.querySelector('.mapping-advanced-backdrop')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true })) })
const escape = () => key(document.activeElement ?? document.body, 'Escape')

function mount(element: React.ReactNode) {
  // The picker scrolls its active option into view; jsdom has no layout.
  Element.prototype.scrollIntoView = vi.fn()
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}><MemoryRouter><main>{element}</main></MemoryRouter></QueryClientProvider>)
}

async function choose() {
  await waitFor(() => document.querySelector('.cm-vtable .vp-trigger'))
  await settleWhileBusy(client, 6, 5)
  click(document.querySelector<HTMLButtonElement>('.cm-vtable .vp-trigger')!)
  click([...document.querySelectorAll<HTMLButtonElement>('.vp-list [role="option"]')].find(entry => entry.textContent === 'X 1')!)
  await settleWhileBusy(client, 2, 5)
}

// The question's own window closes with a short motion.
const stay = async () => { click(button('Düzenlemeye Dön')!); await waitFor(() => !question()) }

describe('closing the category fields window', () => {
  it('asks before unsaved value choices are lost, and not without them', async () => {
    const onClose = vi.fn()
    const dialog = <ProductCategoryFieldsDialog platformCode="N11" connectionId="n11" localCategoryId="tunik" focus={{ items: [], initialExternalAttributeId: '11' }} onClose={onClose} />
    mount(dialog)
    await waitFor(() => document.querySelector('.cm-vtable'))
    await settleWhileBusy(client, 6, 5)
    click(cross())
    expect(onClose).toHaveBeenCalledTimes(1)
    onClose.mockClear()

    await choose()
    for (const close of [() => click(cross()), pressOutside, escape]) {
      close()
      expect(question()?.textContent).toContain('Kaydedilmemiş Değişiklikler Var')
      expect(onClose).not.toHaveBeenCalled()
      await stay()
    }
    click(cross())
    click(button('Sil ve Kapat')!)
    await waitFor(() => onClose.mock.calls.length === 1)
  })

  it('asks on Eşleştirmeler too, where Escape on the question keeps the window', async () => {
    mount(<MappingPage />)
    click(await waitFor(() => button('Kategori Özellikleri')))
    await choose()
    escape()
    expect(question()).not.toBeNull()
    escape()
    await waitFor(() => !question())
    expect(workspace()).not.toBeNull()
  })
})
