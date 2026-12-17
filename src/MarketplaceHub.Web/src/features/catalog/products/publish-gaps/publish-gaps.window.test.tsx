import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { testConnection } from '../../../../test/connection'

// Four colour cards of three models in two panel categories, on Trendyol and Hepsiburada. Trendyol has both categories and lacks the
// value XL; Hepsiburada has none. A saved Hepsiburada category brings its fields, and with them the value gap of XL there.
const api = vi.hoisted(() => {
  const attribute = (id: string, name: string, values: string[]) => ({ id, version: 1, code: `option-${id}`, name, dataType: 'LIST', roles: ['OPTION'], values: values.map(value => ({ id: `${id}-${value}`, value })) })
  const requirement = (item: ReturnType<typeof attribute>, displayOrder: number, isWebColor = false) => ({ attributeId: item.id, isRequired: true, allowsCustomValue: false, displayOrder, role: 'OPTION', isWebColor, attribute: item })
  const variant = (id: string, code: string, size: string) => ({
    id: `${id}-${size}`, sku: `${code}-${size}`, barcode: `${id}${size}`, modelCode: code, optionSignature: '', options: { Renk: 'Siyah', Beden: size }, desi: 0.5, listPrice: 120, salePrice: 100, mediaUrls: ['https://cdn.example/a.jpg'], attributes: []
  })
  const product = (id: string, code: string, categoryId: string) => ({
    id, title: `${code} ${id}`, description: 'Açıklama', brandId: 'b', categoryId, warrantyMonths: 0, modelCode: code, familyKey: code,
    variants: [variant(id, code, 'M'), variant(id, code, 'XL')], mediaUrls: ['https://cdn.example/a.jpg'], primaryImageUrl: null, attributes: []
  })
  return {
    requirements: [requirement(attribute('renk', 'Renk', ['Siyah']), 1, true), requirement(attribute('beden', 'Beden', ['M', 'XL']), 2)],
    products: { a1: product('a1', 'MZ01', 'bluz'), a2: product('a2', 'MZ01', 'bluz'), b1: product('b1', 'MZ02', 'bluz'), c1: product('c1', 'MZ03', 'gomlek') } as Record<string, unknown>,
    mapped: new Map<string, string>(),
    values: new Set<string>(),
    refuse: null as null | string,
    calls: [] as string[]
  }
})

vi.mock('../../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    const url = new URL(path, 'http://x')
    const method = init?.method ?? 'GET'
    const store = url.searchParams.get('connectionId') ?? ''
    api.calls.push(`${method} ${path}`)
    const id = url.pathname.split('/').pop()!
    if (/^\/products\/\w+$/.test(url.pathname)) return api.products[id]
    if (url.pathname.endsWith('/attribute-requirements')) return api.requirements
    if (url.pathname.includes('/publication-status/')) return { actualStatus: 'UNKNOWN', lastJobStatus: null }
    if (url.pathname.startsWith('/mappings/categories/')) {
      if (method === 'PUT') {
        const body = JSON.parse(String(init!.body)) as { connectionId: string; externalId: string }
        if (api.refuse === id) throw new original.ApiRequestError('Kategori kapalı.', 422, 'ACTIVE_LEAF_CATEGORY_REQUIRED')
        api.mapped.set(`${body.connectionId}:${id}`, body.externalId)
        return { version: 1 }
      }
      const externalId = api.mapped.get(`${store}:${id}`)
      return externalId ? { externalId, snapshotId: 'cats', status: 'VERIFIED', version: 1 } : null
    }
    if (url.pathname === '/reference-data/categories') return { snapshotId: 'cats', items: [
      { externalId: '10', name: 'Kadın Bluz', path: 'Giyim > Kadın Bluz', isActive: true, isLeaf: true }, { externalId: '20', name: 'Gömlek', path: 'Giyim > Gömlek', isActive: true, isLeaf: true }
    ] }
    if (/^\/reference-data\/categories\/\w+\/attributes$/.test(url.pathname)) return { snapshotId: 'attrs', items: [{ externalId: 'size', name: 'Beden', isActive: true, isRequired: true, allowsCustomValue: false }] }
    if (url.pathname === '/mappings/attributes') return [{ localId: 'beden', externalId: 'size', snapshotId: 'attrs', status: 'VERIFIED' }]
    const sizes = { snapshotId: 'sizes', items: [{ externalId: 's-m', name: 'M', isActive: true }, { externalId: 's-xl', name: 'XL', isActive: true }] }
    if (url.pathname.startsWith('/reference-data/') && url.pathname.endsWith('/attribute-values')) return { size: sizes }
    if (url.pathname.endsWith('/values')) return sizes
    const mappedSize = (localId: string, externalId: string) => ({ localId, externalId, snapshotId: 'sizes', status: 'VERIFIED' })
    if (url.pathname === '/mappings/attribute-values/batch') return { size: [mappedSize('beden-M', 's-m'), ...(api.values.has(store) ? [mappedSize('beden-XL', 's-xl')] : [])] }
    if (url.pathname.startsWith('/mappings/attribute-values/') && method === 'PUT') { api.values.add((JSON.parse(String(init!.body)) as { connectionId: string }).connectionId); return { version: 1 } }
    return []
  }
  const pages = async () => ({ items: [{ id: 'bluz', name: 'Bluz' }, { id: 'gomlek', name: 'Gömlek' }], nextCursor: null, hasMore: false })
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(pages) }
})

import { queryKeys } from '../../../../shared/api/query-keys'
import { settleWhileBusy } from '../../../../test/render'
import { BulkPublishDialog } from '../BulkPublishDialog'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

const stores = [testConnection({ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağaza', status: 'ACTIVE' }), testConnection({ id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada Mağaza', status: 'ACTIVE' })]
const onClose = vi.fn()
let main: HTMLElement
let root: Root
let client: QueryClient

beforeEach(() => {
  api.mapped = new Map([['ty:bluz', '10'], ['ty:gomlek', '20']]); api.values = new Set(); api.refuse = null; api.calls = []; onClose.mockReset()
  main = document.createElement('main'); document.body.append(main); root = createRoot(main)
})
afterEach(() => { act(() => root.unmount()); main.remove() })

const settle = () => settleWhileBusy(client, 8, 5)
async function open(role = 'OWNER') {
  await Promise.all([import('../BulkPublishPlatformCard'), import('./PublishGapsTab')])
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role })
  await act(async () => {
    root.render(<QueryClientProvider client={client}>
      <BulkPublishDialog productIds={['a1', 'a2', 'b1', 'c1']} cardCount={3} connections={stores} products={[]} onClose={onClose} onDone={vi.fn()} />
    </QueryClientProvider>)
  })
  await settle()
  act(() => tab('gaps').click())
}
const tab = (name: string) => document.querySelector<HTMLButtonElement>(`[role="tab"][data-tab="${name}"]`)!
const panel = () => document.querySelector('.publish-gaps')!
const foot = () => document.querySelector('.bulk-publish-foot')!
const buttonIn = (root: ParentNode, text: string) => [...root.querySelectorAll('button')].find(item => item.textContent === text)!
const picker = (label: string) => document.querySelector<HTMLButtonElement>(`.vp-trigger[aria-label="${label}"]`)
async function pick(label: string, option: string) {
  act(() => picker(label)!.click())
  await settle()
  act(() => [...document.querySelectorAll<HTMLButtonElement>('.vp-list [role="option"]')].find(item => item.textContent === option)!.click())
}
async function save() { await act(async () => { buttonIn(foot(), 'Kaydet ve Yeniden Kontrol Et').click() }); await settle() }
const rowNames = () => [...panel().querySelectorAll('.pg-name strong')].map(item => item.textContent)
const bluzHb = 'Bluz için Hepsiburada kategorisi'
const gomlekHb = 'Gömlek için Hepsiburada kategorisi'

describe('Eksikleri Gider', () => {
  it('counts decisions, not products, and reads a store’s category list only when its picker opens', async () => {
    await open()
    // Two categories on Hepsiburada; XL on Trendyol once in each of its two categories.
    expect(tab('gaps').textContent).toBe('Eksikleri Gider4')
    expect([...panel().querySelectorAll('.pg-chip')].map(item => item.textContent)).toEqual(['Tümü4', 'Trendyol2', 'Hepsiburada2'])
    expect(foot().textContent).toContain('0 / 4 kayıt yayına hazır')
    expect(api.calls.some(call => call === 'GET /reference-data/categories?connectionId=hb')).toBe(false)
    act(() => picker(bluzHb)!.click())
    await settle()
    expect(api.calls.filter(call => call === 'GET /reference-data/categories?connectionId=hb')).toHaveLength(1)
    // No suggestion by name for a category, and nothing is chosen.
    expect(document.querySelector('.vp-group')).toBeNull()
    expect(picker(bluzHb)!.textContent).toBe('Kategori Seçin')
  })

  it('offers the likely values first without choosing one', async () => {
    await open()
    act(() => picker('XL için Trendyol Beden değeri')!.click())
    await settle()
    expect(document.querySelector('.vp-group')!.textContent).toBe('Benzer Değerler')
    expect(document.querySelector('.vp-list [role="option"]')!.textContent).toBe('XL')
    expect(picker('XL için Trendyol Beden değeri')!.textContent).toBe('Trendyol Değeri Seçin')
  })

  it('saves what was chosen, checks only that store and category again and brings its new value gaps', async () => {
    await open()
    await pick(bluzHb, 'Giyim > Kadın Bluz')
    expect(picker(bluzHb)!.textContent).toBe('Kadın Bluz')
    expect(foot().textContent).toContain('1 seçim kaydedilmedi · 0 / 4 kayıt yayına hazır')
    api.calls = []
    await save()
    expect(foot().textContent).toContain('1 seçim kaydedildi.')
    expect(picker(bluzHb)).toBeNull()
    // The category left the list and Hepsiburada's own XL came with its fields.
    expect(rowNames()).toEqual(['Gömlek', 'Beden', 'Beden', 'Beden'])
    expect(picker('XL için Hepsiburada Beden değeri')).not.toBeNull()
    // No product is read again and Trendyol is not asked anything.
    expect(api.calls.filter(call => /\/products\/|connectionId=ty/.test(call))).toEqual([])
    expect(api.calls.filter(call => call.startsWith('PUT'))).toEqual(['PUT /mappings/categories/bluz'])
    expect(api.calls.length).toBeLessThan(14)
  })

  it('shows a refusal on its own row, keeps that choice and saves the others', async () => {
    api.refuse = 'bluz'
    await open()
    await pick(bluzHb, 'Giyim > Kadın Bluz')
    await pick(gomlekHb, 'Giyim > Gömlek')
    await save()
    const row = [...panel().querySelectorAll('.pg-cat .pg-row')].find(item => item.textContent!.includes('Bluz'))!
    expect(row.querySelector('[role="alert"]')!.textContent).toBe('Hepsiburada: Kategori kapalı.')
    expect(picker(bluzHb)!.textContent).toBe('Kadın Bluz')
    expect(picker(gomlekHb)).toBeNull()
    expect(foot().textContent).toContain('1 seçim kaydedilmedi')
    expect(foot().textContent).toContain('1 seçim kaydedildi, 1 seçim kaydedilemedi; nedeni satırında.')
  })

  it('reaches "Hepsi hazır" and leads back to stores that can be picked', async () => {
    api.mapped = new Map([['ty:bluz', '10'], ['ty:gomlek', '20'], ['hb:bluz', '10'], ['hb:gomlek', '20']]); api.values = new Set(['hb'])
    await open()
    const xl = [...document.querySelectorAll<HTMLButtonElement>('.vp-trigger')]
    expect(xl).toHaveLength(2)
    await pick('XL için Trendyol Beden değeri', 'XL')
    await save()
    // One save serves both categories: the server fills the other from the template.
    expect(panel().textContent).toContain('Hepsi hazır')
    act(() => buttonIn(foot(), 'Platformlara Dön').click())
    const heads = [...document.querySelectorAll<HTMLButtonElement>('.publish-platform-card-head')]
    expect(heads.map(head => head.disabled)).toEqual([false, false])
  })

  it('keeps the choices while the tabs change and asks before the window closes', async () => {
    await open()
    await pick(bluzHb, 'Giyim > Kadın Bluz')
    act(() => tab('stores').click())
    act(() => tab('gaps').click())
    expect(picker(bluzHb)!.textContent).toBe('Kadın Bluz')
    act(() => document.querySelector<HTMLButtonElement>('.bulk-publish-window .modal-close')!.click())
    expect(onClose).not.toHaveBeenCalled()
    expect(document.body.textContent).toContain('Kapatırsanız 1 değişiklik silinir.')
    act(() => buttonIn(document.body, 'Düzenlemeye Dön').click())
    act(() => buttonIn(foot(), 'Vazgeç').click())
    expect(picker(bluzHb)!.textContent).toBe('Kategori Seçin')
    act(() => document.querySelector<HTMLButtonElement>('.bulk-publish-window .modal-close')!.click())
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('opens on the store whose red pill was pressed', async () => {
    await open()
    act(() => tab('stores').click())
    act(() => [...document.querySelectorAll<HTMLButtonElement>('.publish-gap-pill')].find(item => item.getAttribute('aria-label')!.includes('Trendyol'))!.click())
    expect(panel().querySelector('.pg-chip[aria-pressed="true"]')!.textContent).toBe('Trendyol2')
    expect(panel().querySelector('.pg-cat')).toBeNull()
  })

  it('shows the gaps without pickers to a role that may not save mappings', async () => {
    await open('ACCOUNTING')
    expect(panel().querySelector('.vp-trigger')).toBeNull()
    expect(panel().textContent).toContain('Eşlenmemiş')
    expect(foot().textContent).toContain('Eşlemeleri yalnız sahip, yönetici ve operasyon rolleri kaydedebilir.')
  })
})
