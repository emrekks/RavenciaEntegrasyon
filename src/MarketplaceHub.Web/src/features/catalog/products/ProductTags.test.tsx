import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

type Tag = { id: string; name: string; modelCount: number; updatedAt: string }
const apiState = vi.hoisted(() => ({ calls: [] as Array<{ path: string; method: string; body: Record<string, unknown> }>, tags: [] as Tag[] }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return {
    ...original,
    hubApi: vi.fn(async (path: string, init?: RequestInit) => {
      const method = init?.method ?? 'GET'
      const body = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>
      apiState.calls.push({ path, method, body })
      if (path === '/catalog/product-tags' && method === 'GET') return { items: apiState.tags }
      if (path === '/catalog/product-tags' && method === 'POST') {
        const tag = { id: `t-${String(body.name)}`, name: String(body.name), modelCount: 0, updatedAt: '2026-12-15T00:00:00Z' }
        apiState.tags = [...apiState.tags, tag]
        return tag
      }
      if (path === '/catalog/product-tags/assignments') return { modelCount: 2, addedCount: 1, removedCount: 1 }
      if (path.startsWith('/catalog/product-tags/') && method === 'PATCH') {
        const id = path.split('/').pop()
        apiState.tags = apiState.tags.map(tag => tag.id === id ? { ...tag, name: String(body.name) } : tag)
        return apiState.tags.find(tag => tag.id === id)
      }
      if (path.startsWith('/catalog/product-tags/') && method === 'DELETE') {
        const id = path.split('/').pop()
        apiState.tags = apiState.tags.filter(tag => tag.id !== id)
        return { id, removedModelCount: 3 }
      }
      throw new Error(`Test API fixture does not handle ${method} ${path}`)
    })
  }
})

import { TagAssignPopover } from './TagAssignPopover'
import { ProductTagFilterField } from './ProductTagFilterField'
import { ProductTagManageDialog } from './ProductTagManageDialog'
import { settleWhileBusy } from '../../../test/render'

let client: QueryClient
let container: HTMLDivElement
let root: Root

beforeEach(() => {
  apiState.calls = []
  apiState.tags = [
    { id: 't1', name: 'Penye Bluz', modelCount: 3, updatedAt: '2026-12-15T00:00:00Z' },
    { id: 't2', name: 'Yazlık', modelCount: 1, updatedAt: '2026-12-15T00:00:00Z' },
    { id: 't3', name: 'İndirim', modelCount: 0, updatedAt: '2026-12-15T00:00:00Z' }
  ]
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})

afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  document.body.innerHTML = ''
})

const settle = () => settleWhileBusy(client, 1, 10)
async function render(node: React.ReactNode) {
  await act(async () => { root.render(<QueryClientProvider client={client}>{node}</QueryClientProvider>) })
  await settle()
}
const option = (name: string) => [...document.body.querySelectorAll<HTMLLabelElement>('.ptag-opt')].find(item => item.querySelector('.ptag-name')?.textContent === name)!
const box = (name: string) => option(name).querySelector<HTMLInputElement>('input')!
async function typeInto(input: HTMLInputElement, value: string) {
  const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!
  await act(async () => { setter.call(input, value); input.dispatchEvent(new Event('input', { bubbles: true })) })
}
const button = (text: string) => [...document.body.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.trim().startsWith(text))!

describe('TagAssignPopover', () => {
  const cards = [
    { id: 'a1', familyKey: 'model:a', tags: [{ id: 't1', name: 'Penye Bluz' }, { id: 't2', name: 'Yazlık' }] },
    { id: 'b1', familyKey: 'model:b', tags: [{ id: 't1', name: 'Penye Bluz' }] }
  ]

  it('ticks a tag every row carries, marks one some rows carry as mixed and sends only the changes in one request', async () => {
    const close = vi.fn()
    const onDone = vi.fn()
    await render(<TagAssignPopover productIds={['a1', 'b1']} cards={cards} rowCount={2} close={close} onDone={onDone} />)
    expect(box('Penye Bluz').checked).toBe(true)
    expect(box('Yazlık').indeterminate).toBe(true)
    expect(box('Yazlık').getAttribute('aria-checked')).toBe('mixed')
    expect(box('İndirim').checked).toBe(false)
    expect(button('Uygula').disabled).toBe(true)

    await act(async () => { box('Penye Bluz').click() })
    await act(async () => { box('İndirim').click() })
    await act(async () => { box('Yazlık').click() })
    expect(box('Yazlık').checked).toBe(true)
    await act(async () => { box('Yazlık').click() })
    await act(async () => { box('Yazlık').click() })
    expect(box('Yazlık').indeterminate).toBe(true)
    expect(button('Uygula').textContent).toBe('Uygula (2)')

    await act(async () => { button('Uygula').click() })
    await settle()
    const assignments = apiState.calls.filter(call => call.path === '/catalog/product-tags/assignments')
    expect(assignments).toHaveLength(1)
    expect(assignments[0].body).toEqual({ productIds: ['a1', 'b1'], addTagIds: ['t3'], removeTagIds: ['t1'] })
    expect(onDone).toHaveBeenCalledWith({ added: 1, removed: 1, modelCount: 2 })
    expect(close).toHaveBeenCalled()
  })

  it('opens a typed name as a new tag on Enter and ticks it; an existing name in another case is picked, not opened again', async () => {
    await render(<TagAssignPopover productIds={['b1']} cards={[cards[1]]} rowCount={1} close={vi.fn()} />)
    const input = document.body.querySelector<HTMLInputElement>('.ptag-search input')!
    await typeInto(input, 'yazlik')
    expect(document.body.querySelector('.ptag-create')).toBeNull()
    await act(async () => { input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })) })
    expect(box('Yazlık').checked).toBe(true)
    expect(apiState.calls.some(call => call.method === 'POST' && call.path === '/catalog/product-tags')).toBe(false)

    await typeInto(input, '  Kış   Koleksiyonu ')
    expect(button('“Kış Koleksiyonu” Etiketini Oluştur')).toBeTruthy()
    await act(async () => { input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })) })
    await settle()
    const created = apiState.calls.find(call => call.method === 'POST' && call.path === '/catalog/product-tags')
    expect(created?.body).toEqual({ name: 'Kış Koleksiyonu' })
    expect(box('Kış Koleksiyonu').checked).toBe(true)
    expect(button('Uygula').textContent).toBe('Uygula (2)')
  })
})

describe('ProductTagFilterField', () => {
  it('picks tags into the filter value and offers any or all once two are picked', async () => {
    const onChange = vi.fn()
    await render(<ProductTagFilterField value="" onChange={onChange} />)
    expect(document.body.querySelector('.rr-trigger')!.textContent).toContain('Tümü')
    await act(async () => { document.body.querySelector<HTMLButtonElement>('.rr-trigger')!.click() })
    await settle()
    await act(async () => { box('Penye Bluz').click() })
    expect(onChange).toHaveBeenLastCalledWith('t1')

    await render(<ProductTagFilterField value="t1,t2" onChange={onChange} />)
    expect(document.body.querySelector('.rr-trigger')!.textContent).toContain('2 Etiket (Herhangi Biri)')
    await act(async () => { button('Hepsi').click() })
    expect(onChange).toHaveBeenLastCalledWith('all:t1,t2')
  })

  it('drops a tag that no longer exists from the filter', async () => {
    const onChange = vi.fn()
    await render(<ProductTagFilterField value="t1,gone" onChange={onChange} />)
    expect(onChange).toHaveBeenCalledWith('t1')
  })
})

describe('ProductTagManageDialog', () => {
  it('lists the tags with their counts, renames one and deletes one after a confirmation that says how many lose it', async () => {
    await render(<ProductTagManageDialog onClose={vi.fn()} />)
    const rows = () => [...document.body.querySelectorAll('.ptag-mlist > li')].map(item => item.textContent)
    expect(rows()[0]).toContain('İndirim')
    expect(rows().find(text => text?.includes('Penye Bluz'))).toContain('3 ürün kartı')

    const penyeRow = () => [...document.body.querySelectorAll<HTMLLIElement>('.ptag-mlist > li')].find(item => item.textContent?.includes('Penye Bluz'))!
    await act(async () => { [...penyeRow().querySelectorAll('button')].find(item => item.textContent?.includes('Yeniden Adlandır'))!.click() })
    await typeInto(document.body.querySelector<HTMLInputElement>('.ptag-medit input')!, 'Penye Tişört')
    await act(async () => { button('Kaydet').click() })
    await settle()
    expect(apiState.calls.find(call => call.method === 'PATCH')).toMatchObject({ path: '/catalog/product-tags/t1', body: { name: 'Penye Tişört' } })

    const row = [...document.body.querySelectorAll<HTMLLIElement>('.ptag-mlist > li')].find(item => item.textContent?.includes('Penye Tişört'))!
    await act(async () => { [...row.querySelectorAll('button')].find(item => item.textContent?.includes('Sil'))!.click() })
    expect(document.body.textContent).toContain('“Penye Tişört” etiketi 3 ürün kartından kaldırılacak.')
    await act(async () => { button('Etiketi Sil').click() })
    await settle()
    expect(apiState.calls.find(call => call.method === 'DELETE')?.path).toBe('/catalog/product-tags/t1')
    expect(rows().some(text => text?.includes('Penye'))).toBe(false)
  })
})
