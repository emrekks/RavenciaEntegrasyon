import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { act } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render, settleWhileBusy, type, waitFor } from '../../../test/render'

const state = vi.hoisted(() => ({ calls: [] as Array<{ method: string; path: string; ifMatch: string | null }>, brandMapping: null as unknown }))
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const renk = { id: 'a-renk', code: 'option-renk', name: 'Renk', dataType: 'SINGLE_SELECT', roles: ['OPTION'], isActive: true, version: 1, values: [{ id: 'v-siyah', value: 'Siyah', isActive: true, sortOrder: 0 }] }
  return {
    ...original,
    hubApi: vi.fn(async (path: string, init?: RequestInit) => {
      state.calls.push({ method: init?.method ?? 'GET', path, ifMatch: new Headers(init?.headers).get('If-Match') })
      if (path.startsWith('/reference-data/brands/unmapped')) return []
      if (path.startsWith('/reference-data/brands/shrink')) return null
      if (path.startsWith('/reference-data/shrinks')) return []
      if (path.startsWith('/reference-data/')) return { snapshotId: 's2', fetchedAt: '2026-12-20T00:00:00Z', itemCount: 1, items: [{ externalId: '55', name: 'RAVENCIA', path: 'Bluz', isActive: true, isLeaf: true }] }
      if (path.startsWith('/mappings/brands?')) return [state.brandMapping]
      if (path.startsWith('/mappings/brands/')) return state.brandMapping
      if (path.startsWith('/mappings/categories')) return path.includes('?connectionId') && !path.startsWith('/mappings/categories/') ? [] : null
      if (path.startsWith('/catalog/attributes/')) return renk
      return null
    }),
    loadAllPages: vi.fn(async (path: string) => {
      if (path.startsWith('/connections')) return { items: [{ id: 'ptt', platformCode: 'PTTAVM', status: 'ACTIVE', displayName: 'PttAVM' }, { id: 'ty', platformCode: 'TRENDYOL', status: 'ACTIVE', displayName: 'Trendyol' }] }
      if (path.startsWith('/catalog/categories')) return { items: [{ id: 'k1', name: 'Bluz', path: 'Bluz', depth: 0, parentId: null, isLeaf: true, isActive: true, version: 1 }] }
      if (path.startsWith('/catalog/brands')) return { items: [{ id: 'b1', name: 'Ravencia', isActive: true, version: 3 }, { id: 'b2', name: 'Moda', isActive: true, version: 1 }] }
      return { items: [renk] }
    })
  }
})

import { MappingPage } from './MappingPages'

let client: QueryClient
beforeEach(() => {
  localStorage.clear()
  state.calls = []
  state.brandMapping = { id: 'm1', connectionId: 'ty', snapshotId: 's1', localId: 'b1', scopeExternalId: '', externalId: '55', status: 'VERIFIED', version: 6 }
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
})
afterEach(cleanup)

const settle = () => settleWhileBusy(client, 4, 5)
const open = async (view = '') => {
  render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[`/mappings/categories${view}`]}><MappingPage /></MemoryRouter></QueryClientProvider>)
  await settle()
}
const load = async (backup: unknown) => {
  const field = document.querySelector<HTMLInputElement>('input[type=file]')!
  Object.defineProperty(field, 'files', { configurable: true, value: [new File([JSON.stringify(backup)], 'yedek.json')] })
  act(() => { field.dispatchEvent(new Event('change', { bubbles: true })) })
  click(await waitFor(() => byText(document.body, 'button', 'Seçilenleri Güncelle')))
  await settle()
}
const writes = () => state.calls.filter(call => call.method !== 'GET').map(call => [call.method, call.path, call.ifMatch])
const dialog = () => document.querySelector('.rv-confirm-dialog')
const answer = async (label: string) => { click(byText(dialog()!, 'button', label)); await settle() }
const mapping = (extra: object) => ({ connectionId: 'ty', localId: 'k1', scopeExternalId: '', externalId: '55', status: 'VERIFIED', version: 1, ...extra })

describe('Eşleştirmeler: İçe Aktar', () => {
  it('writes nothing of a Trendyol backup loaded on the PttAVM tab and says why', async () => {
    await open()
    click(byText(document.querySelector('.mapping-category-platform-tabs')!, '[role=tab]', 'PttAVM'))
    await settle()
    await load({ format: 'RAVENCIA_MAPPING_BUNDLE', version: 1, categories: [], attributes: [], categoryMappings: [mapping({})] })
    expect(writes()).toEqual([])
    expect(document.body.textContent).toContain('Bu yedekteki eşleşmeler Trendyol için; PttAVM sekmesine yüklenemez.')
  })

  it('writes a brand mapping the panel already holds at its version', async () => {
    await open('?view=brands')
    await load({ format: 'RAVENCIA_BRAND_MAPPING_BUNDLE', version: 1, brands: [{ id: 'b1', name: 'Ravencia' }], mappings: [mapping({ localId: 'b1' })] })
    expect(writes()).toEqual([['PUT', '/mappings/brands/b1', '"v6"']])
    expect(document.body.textContent).toContain('0 marka oluşturuldu, 1 marka eşleştirmesi kaydedildi.')
  })
})

describe('Eşleştirmeler: the × of a panel record asks first', () => {
  const asks = async (remove: () => void, question: string, write: unknown[]) => {
    remove()
    expect(writes()).toEqual([])
    expect(dialog()?.textContent).toContain(question)
    await answer('Vazgeç')
    expect(writes()).toEqual([])
    remove()
    await answer('Kaldır')
    expect(writes()).toEqual([write])
  }
  const expand = () => { for (const toggle of document.querySelectorAll<HTMLElement>('.library-collapse-toggle[aria-expanded=false]')) click(toggle) }

  it('category', async () => {
    await open()
    expand()
    await asks(() => click(document.querySelector<HTMLElement>('.category-library-remove')!), 'Kategori Kaldırılsın mı?', ['PATCH', '/catalog/categories/k1', '"v1"'])
  })

  it('attribute value', async () => {
    await open()
    expand()
    click(byText(document.body, '.panel-attribute-record-main', 'Renk'))
    await asks(() => click(document.querySelector<HTMLElement>('[aria-label="Siyah değerini sil"]')!), '“Siyah” panel değerlerinden kaldırılacak.', ['DELETE', '/catalog/attributes/a-renk/values/v-siyah', null])
  })

  it('brand', async () => {
    await open('?view=brands')
    expand()
    await asks(() => click(document.querySelector<HTMLElement>('[aria-label="Ravencia markasını kaldır"]')!), 'Marka Kaldırılsın mı?', ['PATCH', '/catalog/brands/b1', '"v3"'])
  })
})

it('Marka Eşleme keeps both sides when a panel brand is searched and the search is left', async () => {
  await open('?view=brands')
  const sides = () => [...document.querySelectorAll('.brand-mapping-pair-grid .panel-category-picker-trigger')].map(item => item.textContent)
  const pick = async (text: string) => {
    click(document.querySelector<HTMLElement>('.searchable-select-trigger')!)
    type(document.querySelector<HTMLInputElement>('.searchable-select-search input')!, text)
  }
  await pick('Rav')
  act(() => { document.querySelector('.searchable-select-options [role=option]')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true })) })
  await settle()
  expect(sides()).toEqual(['Ravencia', 'RAVENCIA'])
  await pick('Mod')
  act(() => { document.body.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true })); document.body.dispatchEvent(new MouseEvent('mousedown', { bubbles: true })) })
  await settle()
  expect(sides()).toEqual(['Ravencia', 'RAVENCIA'])
})
