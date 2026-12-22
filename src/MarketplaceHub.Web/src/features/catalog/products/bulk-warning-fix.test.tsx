import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { testConnection } from '../../../test/connection'

vi.mock('../../../shared/api', async original => (await import('../../../test/publish-gaps-world')).worldApi(await original<typeof import('../../../shared/api')>()))
// The category fields window itself has its own tests; here only which category and field it opens on, and its closing.
vi.mock('../../marketplace/mappings/MappingPages', () => ({
  ProductCategoryFieldsDialog: ({ connectionId, localCategoryId, focus, onClose }: { connectionId: string; localCategoryId: string; focus: { initialExternalAttributeId?: string; missing: { title: string } }; onClose: () => void }) =>
    <div role="dialog" aria-modal="true" className="fields-window" data-place={`${connectionId}:${localCategoryId}:${focus.initialExternalAttributeId}`}>{focus.missing.title}<button type="button" onClick={onClose}>Kapat</button></div>
}))

import { queryKeys } from '../../../shared/api/query-keys'
import { resetWorld, world } from '../../../test/publish-gaps-world'
import { settleWhileBusy, until } from '../../../test/render'
import { BulkPublishDialog } from './BulkPublishDialog'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

const stores = [testConnection({ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağaza', status: 'ACTIVE' }), testConnection({ id: 'n1', platformCode: 'N11', displayName: 'N11 Mağaza', status: 'ACTIVE' })]
let main: HTMLElement
let root: Root
let client: QueryClient

beforeEach(() => {
  resetWorld({ sleeve: true, mapped: new Map([['ty:bluz', '10'], ['ty:gomlek', '20'], ['n1:bluz', '10'], ['n1:gomlek', '20']]), values: new Set(['ty', 'n1']) })
  main = document.createElement('main'); document.body.append(main); root = createRoot(main)
})
afterEach(() => { act(() => root.unmount()); main.remove() })

const settle = () => settleWhileBusy(client, 8, 5)
async function open(productIds: string[]) {
  await import('./BulkPublishPlatformCard')
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role: 'OWNER' })
  await act(async () => { root.render(<QueryClientProvider client={client}><BulkPublishDialog productIds={productIds} cardCount={productIds.length} connections={stores} products={[]} onClose={vi.fn()} onDone={vi.fn()} /></QueryClientProvider>) })
  await settle()
}
const card = (name: string) => [...document.querySelectorAll<HTMLElement>('.publish-platform-card')].find(item => item.textContent?.includes(name))!
const head = (name: string) => card(name).querySelector<HTMLButtonElement>('.publish-platform-card-head')!
const badge = (name: string) => card(name).querySelector<HTMLButtonElement>('.publish-issue-trigger.status-warning')
const chip = (name: string) => card(name).querySelector<HTMLElement>('.publish-issue-optional .publish-issue-chip')!
const fieldsWindow = () => document.querySelector<HTMLElement>('.fields-window')
const list = () => document.querySelector<HTMLElement>('.bulk-warning-fix')
const button = (scope: ParentNode, text: string) => [...scope.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent === text)!
async function pressChip(name: string) { act(() => badge(name)!.click()); act(() => chip(name).click()); await settle() }

// Owner, 22 Dec 2026: "Toplu işlemde eksiği fixlemek için tıklayınca beni başka sekmeye yönlendiriyor, tekildeki gibi popup çıkıp eşleştirtmesi lazım".
describe('a yellow warning of the bulk window', () => {
  it('opens the category fields window over the bulk window, on that store, category and field; nothing navigates', async () => {
    await open(['a1', 'b1'])
    act(() => head('Trendyol').click())
    const address = window.location.href
    expect(badge('N11')!.textContent).toContain('1 uyarı')
    act(() => badge('N11')!.click())
    expect(chip('N11').tagName).toBe('BUTTON')
    expect(chip('N11').getAttribute('href')).toBeNull()
    act(() => chip('N11').click())
    await until(fieldsWindow, 'the category fields window')
    expect(fieldsWindow()!.dataset.place).toBe('n1:bluz:sleeve')
    expect(fieldsWindow()!.textContent).toContain('Kol Tipi')

    // Mapped there: the store is read again, the warning is gone, and what was chosen stays.
    world.sleeveMapped.add('10')
    const before = world.calls.length
    act(() => button(fieldsWindow()!, 'Kapat').click())
    await settle()
    expect(world.calls.slice(before).some(call => call.includes('/mappings/attributes?connectionId=n1'))).toBe(true)
    expect(fieldsWindow()).toBeNull()
    expect(badge('N11')).toBeNull()
    expect(head('Trendyol').getAttribute('aria-pressed')).toBe('true')
    expect(document.querySelector('[role="tab"][data-tab="stores"]')!.getAttribute('aria-selected')).toBe('true')
    expect(window.location.href).toBe(address)
  })

  it('goes through several categories one after the other from one list', async () => {
    await open(['a1', 'b1', 'c1'])
    await pressChip('N11')
    expect(list()!.textContent).toContain('seçili ürünlerin 2 kategorisinde eksik')
    expect([...list()!.querySelectorAll('li')].map(row => [row.querySelector('strong')!.textContent, row.querySelector('small')!.textContent])).toEqual([['Bluz', 'MZ01, MZ02'], ['Gömlek', 'MZ03']])
    act(() => button(list()!, 'Sıradakini Eşle').click())
    await until(fieldsWindow, 'the first category')
    expect(fieldsWindow()!.dataset.place).toBe('n1:bluz:sleeve')
    world.sleeveMapped.add('10')
    act(() => button(fieldsWindow()!, 'Kapat').click())
    await settle()
    // Back on the list: the first is done, the next one is the other category.
    expect([...list()!.querySelectorAll('li')].map(row => row.querySelector('em')?.textContent ?? row.querySelector('button')!.textContent)).toEqual(['Eşlendi', 'Alanı Eşle'])
    act(() => button(list()!, 'Sıradakini Eşle').click())
    await until(fieldsWindow, 'the second category')
    expect(fieldsWindow()!.dataset.place).toBe('n1:gomlek:sleeve')
    world.sleeveMapped.add('20')
    act(() => button(fieldsWindow()!, 'Kapat').click())
    await settle()
    expect(button(list()!, 'Hepsi Eşlendi').disabled).toBe(true)
    act(() => button(list()!, 'Kapat').click())
    expect(list()).toBeNull()
    expect(badge('N11')).toBeNull()
  })
})
