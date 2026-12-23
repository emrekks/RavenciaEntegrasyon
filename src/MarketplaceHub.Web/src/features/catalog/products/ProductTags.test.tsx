import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

type Tag = { id: string; name: string; modelCount: number; updatedAt: string }
type AssignReply = (body: Record<string, unknown>, call: number) => { modelCount: number; addedCount: number; removedCount: number }
const apiState = vi.hoisted(() => ({ calls: [] as Array<{ path: string; method: string; body: Record<string, unknown> }>, tags: [] as Tag[], assign: null as AssignReply | null, untagged: 7, taken: null as Tag | null, listFails: false }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return {
    ...original,
    hubApi: vi.fn(async (path: string, init?: RequestInit) => {
      const method = init?.method ?? 'GET'
      const body = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>
      apiState.calls.push({ path, method, body })
      if (path === '/catalog/product-tags' && method === 'GET' && apiState.listFails) throw new original.ApiRequestError('Etiketler okunamadı.', 500, 'INTERNAL_ERROR')
      if (path === '/catalog/product-tags' && method === 'GET') return { items: apiState.tags, untaggedModelCount: apiState.untagged }
      if (path === '/catalog/product-tags' && method === 'POST') {
        const tag = { id: `t-${String(body.name)}`, name: String(body.name), modelCount: 0, updatedAt: '2026-12-15T00:00:00Z' }
        apiState.tags = [...apiState.tags, tag]
        return tag
      }
      if (path === '/catalog/product-tags/assignments') {
        return apiState.assign ? apiState.assign(body, apiState.calls.filter(call => call.path === path).length) : { modelCount: 2, addedCount: 1, removedCount: 1 }
      }
      if (path.endsWith('/merge') && method === 'POST') {
        const id = path.split('/')[3]
        apiState.tags = apiState.tags.filter(tag => tag.id !== id)
        return { tag: apiState.tags.find(tag => tag.id === body.intoTagId), mergedTagId: id, addedModelCount: 1 }
      }
      if (path.startsWith('/catalog/product-tags/') && method === 'PATCH') {
        // Another window gave the name to a tag meanwhile: the server refuses the rename, the list read again has the tag.
        if (apiState.taken) { apiState.tags = [...apiState.tags, apiState.taken]; apiState.taken = null; throw new original.ApiRequestError(`“${String(body.name)}” adında bir etiket zaten var.`, 409, 'PRODUCT_TAG_EXISTS') }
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
import { ToastStackContext } from '../../../shared/components/toast-stack-context'
import { ProductSelectionMega } from './ProductSelectionBar'
import type { BulkContext } from './bulk-actions'
import { TagAssignPartialError, assignProductTags } from './product-tag-edits'
import { ProductTagFilterField } from './ProductTagFilterField'
import { ProductTagManageDialog } from './ProductTagManageDialog'
import { closeTagManager } from './product-tags'
import { settleWhileBusy } from '../../../test/render'

let client: QueryClient
let container: HTMLDivElement
let root: Root

beforeEach(() => {
  apiState.calls = []
  apiState.assign = null
  apiState.untagged = 7
  apiState.taken = null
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
  closeTagManager()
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

  it('says in the toast how many models were changed and which tags', async () => {
    const show = vi.fn()
    apiState.assign = () => ({ modelCount: 1200, addedCount: 1200, removedCount: 1200 })
    await render(<ToastStackContext.Provider value={{ show, dismiss: vi.fn(), dismissKey: vi.fn(), dismissWhere: vi.fn() }}><TagAssignPopover productIds={['a1', 'b1']} cards={cards} rowCount={2} close={vi.fn()} /></ToastStackContext.Provider>)
    await act(async () => { box('Penye Bluz').click() })
    await act(async () => { box('İndirim').click() })
    await act(async () => { button('Uygula').click() })
    await settle()
    expect(show).toHaveBeenCalledWith(expect.objectContaining({ title: 'Etiketler Güncellendi', message: '1.200 model. Eklendi: İndirim, Kaldırıldı: Penye Bluz' }))
  })

  it('opens a typed name as a new tag on Enter and ticks it; an existing name in another case is picked, not opened again', async () => {
    await render(<TagAssignPopover productIds={['b1']} cards={[cards[1]]} rowCount={1} close={vi.fn()} />)
    const input = document.body.querySelector<HTMLInputElement>('.ptag-search input')!
    // Owner, 16 Dec 2026: "yazlik" (dotted i, no accent) is another name than "Yazlık". The search still lists Yazlık, and the
    // typed name is offered as a new tag.
    await typeInto(input, 'yazlik')
    expect(box('Yazlık')).toBeTruthy()
    expect(button('“yazlik” Etiketini Oluştur')).toBeTruthy()
    await typeInto(input, ' YAZLIK ')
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

  // Write-flow review (20 Dec 2026): Enter pressed twice before `busy` is drawn opens the tag once.
  it('opens a typed name once when Enter is pressed twice at once', async () => {
    await render(<TagAssignPopover productIds={['b1']} cards={[cards[1]]} rowCount={1} close={vi.fn()} />)
    const input = document.body.querySelector<HTMLInputElement>('.ptag-search input')!
    await typeInto(input, 'Kış Koleksiyonu')
    await act(async () => {
      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))
      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))
    })
    await settle()
    expect(apiState.calls.filter(call => call.method === 'POST' && call.path === '/catalog/product-tags')).toHaveLength(1)
    expect(box('Kış Koleksiyonu').checked).toBe(true)
  })

  // Owner, 16 Dec 2026 ("bu kısmı revize et", the empty window): the hint says how the first tag is made, without naming a key.
  const search = () => document.body.querySelector<HTMLInputElement>('.ptag-search input')!
  const posts = () => apiState.calls.filter(call => call.method === 'POST' && call.path === '/catalog/product-tags').map(call => call.body)
  const enter = () => act(async () => { search().dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })) })

  it('says in an empty window how the first tag is made; a typed name is one clear row that adds it', async () => {
    apiState.tags = []
    await render(<TagAssignPopover productIds={['b1']} cards={[]} rowCount={1} close={vi.fn()} />)
    expect(document.body.querySelector('.ptag-hint')?.textContent).toBe('Henüz etiket yok. İlk etiketi eklemek için adını yazın.')
    expect(document.body.textContent).not.toContain('Enter')
    expect(document.body.querySelector('.ptag-create')).toBeNull()
    expect(button('Uygula').disabled).toBe(true)

    await typeInto(search(), 'Penye Bluz')
    expect(document.body.querySelector('.ptag-hint')).toBeNull()
    expect(document.body.querySelector('.ptag-create')?.textContent).toBe('“Penye Bluz” Etiketini Oluştur')
    await act(async () => { button('“Penye Bluz” Etiketini Oluştur').click() })
    await settle()
    expect(posts()).toEqual([{ name: 'Penye Bluz' }])
    expect(box('Penye Bluz').checked).toBe(true)
    expect(search().value).toBe('')
    // Ready for the next name: the field keeps the caret (it was switched off while the tag was saved, which dropped it).
    expect(document.activeElement).toBe(search())
    expect(button('Uygula').textContent).toBe('Uygula (1)')
  })

  it('offers the add row above the list when no tag has the typed text', async () => {
    await render(<TagAssignPopover productIds={['b1']} cards={[]} rowCount={1} close={vi.fn()} />)
    await typeInto(search(), 'Kadife')
    expect(document.body.querySelectorAll('.ptag-opt')).toHaveLength(0)
    expect(document.body.querySelector('.ptag-hint, .ptag-note')).toBeNull()
    const row = document.body.querySelector('.ptag-create')!
    expect(row.compareDocumentPosition(document.body.querySelector('.ptag-list')!) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    await enter()
    await settle()
    expect(posts()).toEqual([{ name: 'Kadife' }])
    expect(box('Kadife').checked).toBe(true)
  })

  it('a phone\'s search key adds the typed name and leaves the keyboard open; a tag that exists is ticked, not added again', async () => {
    vi.stubGlobal('matchMedia', (query: string) => ({ matches: /coarse|hover: none/.test(query), media: query, addEventListener: () => undefined, removeEventListener: () => undefined }))
    try {
      await render(<TagAssignPopover productIds={['b1']} cards={[]} rowCount={1} close={vi.fn()} />)
      expect(search().getAttribute('enterkeyhint')).toBe('search')
      await act(async () => { search().focus() })
      await typeInto(search(), 'Şal')
      await enter()
      await settle()
      expect(posts()).toEqual([{ name: 'Şal' }])
      expect(box('Şal').checked).toBe(true)
      expect(document.activeElement).toBe(search())
      await typeInto(search(), 'yazlık')
      await enter()
      await settle()
      expect(posts()).toHaveLength(1)
      expect(box('Yazlık').checked).toBe(true)
    } finally { vi.unstubAllGlobals() }
  })
})

const manageWindow = () => document.body.querySelector('[data-testid="ptag-manage"]')
const gear = (scope: ParentNode) => scope.querySelector<HTMLButtonElement>('button[aria-label="Etiketleri Yönet"]')!

// Owner, 19 Dec 2026: Etiketleri Yönet opens from the settings icon in the head of the tag panel too (a row's, the selection bar's).
describe('the tag panel\'s settings icon', () => {
  it('sits right in the head beside the title and opens Etiketleri Yönet after closing the panel', async () => {
    const close = vi.fn()
    await render(<><ProductTagFilterField value="" onChange={vi.fn()} /><TagAssignPopover productIds={['b1']} cards={[]} rowCount={1} close={close} /></>)
    const head = document.body.querySelector('[data-testid="ptag-pop"] > .ptag-head')!
    expect(head.textContent).toBe('Etiketler')
    expect(head.lastElementChild).toBe(gear(head))
    expect(gear(head).title).toBe('Etiketleri Yönet')
    expect(manageWindow()).toBeNull()
    await act(async () => { gear(head).click() })
    expect(close).toHaveBeenCalled()
    await vi.waitFor(() => expect(manageWindow()).not.toBeNull())
  })
})

// Review L-c: a selection over 2.000 records goes in several requests.
describe('a tag assignment over 2.000 records', () => {
  // 1.999 one-card models and model A, whose two colours are the first and the last picked record: 2.000 models, 2.001 records.
  const singles = Array.from({ length: 1999 }, (_, index) => `s${index}`)
  const productIds = ['a1', ...singles, 'a2']
  const cards = [{ id: 'a1', familyKey: 'model:a' }, { id: 'a2', familyKey: 'model:a' }, ...singles.map(id => ({ id, familyKey: `model:${id}` }))]
  const modelOf = new Map(cards.map(card => [card.id, card.familyKey]))
  // The server's answer: the models of the request's cards.
  const models = (body: Record<string, unknown>) => new Set((body.productIds as string[]).map(id => modelOf.get(id))).size

  it('counts each model once: a model\'s colours travel in one request', async () => {
    apiState.assign = body => ({ modelCount: models(body), addedCount: models(body), removedCount: 0 })
    expect(await assignProductTags(productIds, ['t3'], [], cards)).toBe(2000)
    const sent = apiState.calls.filter(call => call.path === '/catalog/product-tags/assignments').map(call => call.body.productIds as string[])
    expect(sent.map(ids => ids.length)).toEqual([2000, 1])
    expect(sent[0].slice(0, 2)).toEqual(['a1', 'a2'])
  })

  it('says how many product cards the saved requests reached when a later one fails, in the popover too', async () => {
    apiState.assign = (body, call) => { if (call > 1) throw new Error('Sunucuya ulaşılamadı.'); return { modelCount: models(body), addedCount: models(body), removedCount: 0 } }
    const failure = await assignProductTags(productIds, ['t3'], [], cards).catch((error: unknown) => error)
    expect(failure).toBeInstanceOf(TagAssignPartialError)
    expect(failure).toMatchObject({ appliedModels: 1999, remainingRecords: 1 })
    // The first request failing is a plain failure: nothing was written.
    apiState.assign = () => { throw new Error('Sunucuya ulaşılamadı.') }
    expect(await assignProductTags(productIds, ['t3'], [], cards).catch((error: unknown) => error)).not.toBeInstanceOf(TagAssignPartialError)

    apiState.calls = []
    apiState.assign = (body, call) => { if (call > 1) throw new Error('Sunucuya ulaşılamadı.'); return { modelCount: models(body), addedCount: models(body), removedCount: 0 } }
    const close = vi.fn()
    const onDone = vi.fn()
    await render(<TagAssignPopover productIds={productIds} cards={cards} rowCount={2000} close={close} onDone={onDone} />)
    await act(async () => { box('İndirim').click() })
    await act(async () => { button('Uygula').click() })
    await settle()
    expect(document.body.querySelector('[role="alert"]')?.textContent).toBe('1.999 modele uygulandı; kalan 1 renk kartına uygulanamadı: Sunucuya ulaşılamadı. Uygula ile yeniden deneyin (uygulananlar değişmez).')
    expect(close).not.toHaveBeenCalled()

    // Write-flow review (20 Dec 2026): Uygula again sends the whole change again under new keys, the saved part too; the server
    // skips a tag a model already carries (ProductTagsPostgreSqlTests: an assignment is idempotent), so nothing is written twice
    // and the result counts every model the change reached.
    apiState.calls = []
    apiState.assign = body => ({ modelCount: models(body), addedCount: 0, removedCount: 0 })
    await act(async () => { button('Uygula').click() })
    await settle()
    expect(apiState.calls.filter(call => call.path === '/catalog/product-tags/assignments').map(call => (call.body.productIds as string[]).length)).toEqual([2000, 1])
    expect(onDone).toHaveBeenCalledWith({ added: 1, removed: 0, modelCount: 2000 })
    expect(close).toHaveBeenCalled()
  })

  // Write-flow review (20 Dec 2026): one press of Uygula is one request, a double click too.
  it('a double click on Uygula sends the change once', async () => {
    const onDone = vi.fn()
    await render(<TagAssignPopover productIds={['a1', 'b1']} cards={cards} rowCount={2} close={vi.fn()} onDone={onDone} />)
    await act(async () => { box('İndirim').click() })
    const apply = button('Uygula')
    await act(async () => { apply.click(); apply.click() })
    await settle()
    expect(apiState.calls.filter(call => call.path === '/catalog/product-tags/assignments')).toHaveLength(1)
    expect(onDone).toHaveBeenCalledTimes(1)
  })
})

// The selection bar's Etiket group (bulk-actions.ts → BulkTagPanel): the tag list for the selected products, from the registry.
describe('the selection bar\'s Etiket group', () => {
  const context: BulkContext = {
    ids: ['a1', 'a2', 'b1'], cardCount: 2, elevatedDenied: false, updateMenu: { disabled: false, detail: '' },
    activate: { targets: 1, already: 1, drafts: 0 }, archive: { targets: 1, already: 1, drafts: 0 }, deleteDenied: false,
    // Model A (two colours) carries Penye Bluz and Yazlık, model B only Penye Bluz: Yazlık is mixed.
    tagCards: [
      { id: 'a1', familyKey: 'model:a', tags: [{ id: 't1', name: 'Penye Bluz' }, { id: 't2', name: 'Yazlık' }] },
      { id: 'a2', familyKey: 'model:a', tags: [{ id: 't1', name: 'Penye Bluz' }, { id: 't2', name: 'Yazlık' }] },
      { id: 'b1', familyKey: 'model:b', tags: [{ id: 't1', name: 'Penye Bluz' }] }
    ],
    open: { publish: vi.fn(), update: vi.fn(), resendStock: vi.fn(), compare: vi.fn(), editPrice: vi.fn(), editStock: vi.fn(), assignField: vi.fn(), activate: vi.fn(), archive: vi.fn(), remove: vi.fn(), updateSale: vi.fn() }
  }
  const trigger = () => container.querySelector<HTMLButtonElement>('.pbulk-open')!
  const tagItem = () => container.querySelector<HTMLButtonElement>('[role="menuitem"][data-action="tags.edit"]')!
  const panel = () => container.querySelector('.pbulk-panel[role="dialog"][aria-label="Etiketler"]')

  it('opens the tag list from the Etiketler item of the panel with a mixed selection: adds the newly ticked, removes the unticked, leaves the mixed alone', async () => {
    container.className = 'rr-pbulk'
    await render(<ProductSelectionMega context={context} />)
    await act(async () => { trigger().click() })
    expect(tagItem().getAttribute('aria-haspopup')).toBe('dialog')
    await act(async () => { tagItem().click() })
    // The list's code loads on the first open.
    await vi.waitFor(() => expect(panel()?.querySelector('[data-testid="ptag-pop"]')).not.toBeNull())
    await settle()
    // The bar's panel is the dialog: the list inside is not a second one, and has no popover frame of its own.
    expect(panel()!.querySelectorAll('[role="dialog"]')).toHaveLength(0)
    expect(panel()!.querySelector('[data-testid="ptag-pop"]')!.className).toBe('ptag-pop ptag-in')
    expect(panel()!.querySelector('.ptag-scope')?.textContent).toBe('2 model')
    expect([box('Penye Bluz').checked, box('Penye Bluz').indeterminate]).toEqual([true, false])
    expect([box('Yazlık').checked, box('Yazlık').indeterminate, box('Yazlık').getAttribute('aria-checked')]).toEqual([false, true, 'mixed'])
    expect([box('İndirim').checked, box('İndirim').indeterminate]).toEqual([false, false])

    await act(async () => { box('İndirim').click() })
    await act(async () => { box('Penye Bluz').click() })
    expect(box('Yazlık').indeterminate).toBe(true)
    expect(button('Uygula').textContent).toBe('Uygula (2)')
    await act(async () => { button('Uygula').click() })
    await settle()
    const assignments = apiState.calls.filter(call => call.path === '/catalog/product-tags/assignments')
    expect(assignments.map(call => call.body)).toEqual([{ productIds: ['a1', 'a2', 'b1'], addTagIds: ['t3'], removeTagIds: ['t1'] }])
    // Applied: the panel closes with its menu.
    expect(panel()).toBeNull()
    expect(trigger().getAttribute('aria-expanded')).toBe('false')
  })

  it('closes the panel with Vazgeç and sends no request', async () => {
    container.className = 'rr-pbulk'
    await render(<ProductSelectionMega context={context} />)
    await act(async () => { trigger().click() })
    await act(async () => { tagItem().click() })
    await vi.waitFor(() => expect(panel()?.querySelector('[data-testid="ptag-pop"]')).not.toBeNull())
    await settle()
    expect(box('Yazlık').indeterminate).toBe(true)
    await act(async () => { button('Vazgeç').click() })
    expect(panel()).toBeNull()
    expect(apiState.calls.some(call => call.path === '/catalog/product-tags/assignments')).toBe(false)
  })
})

describe('the selection bar\'s Etiketler panel head', () => {
  it('opens Etiketleri Yönet from its settings icon: the panel closes, the window opens', async () => {
    const context = { ids: ['b1'], cardCount: 1, elevatedDenied: false, updateMenu: { disabled: false, detail: '' }, activate: { targets: 1, already: 0, drafts: 0 }, archive: { targets: 1, already: 0, drafts: 0 }, deleteDenied: false,
      tagCards: [{ id: 'b1', familyKey: 'model:b', tags: [] }],
      open: { publish: vi.fn(), update: vi.fn(), resendStock: vi.fn(), compare: vi.fn(), editPrice: vi.fn(), editStock: vi.fn(), assignField: vi.fn(), activate: vi.fn(), archive: vi.fn(), remove: vi.fn(), updateSale: vi.fn() }
    } satisfies BulkContext
    container.className = 'rr-pbulk'
    await render(<><ProductTagFilterField value="" onChange={vi.fn()} /><ProductSelectionMega context={context} /></>)
    await act(async () => { container.querySelector<HTMLButtonElement>('.pbulk-open')!.click() })
    await act(async () => { container.querySelector<HTMLButtonElement>('[role="menuitem"][data-action="tags.edit"]')!.click() })
    const panel = () => container.querySelector('.pbulk-panel[aria-label="Etiketler"]')
    await vi.waitFor(() => expect(panel()?.querySelector('.ptag-head')).not.toBeNull())
    await settle()
    await act(async () => { gear(panel()!.querySelector('.ptag-head')!).click() })
    expect(panel()).toBeNull()
    await vi.waitFor(() => expect(manageWindow()).not.toBeNull())
  })
})

describe('ProductTagFilterField', () => {
  const openList = async () => {
    await act(async () => { document.body.querySelector<HTMLButtonElement>('.rr-trigger')!.click() })
    await vi.waitFor(() => expect(document.body.querySelector('[role="dialog"][aria-label="Etiket filtresi"]')).not.toBeNull())
    await settle()
  }

  // Owner, 19 Dec 2026: "etiketsizler diye de seçenek olsun".
  it('lists Etiketsiz first with its count, picks it beside tags, keeps it in the value and names it on the field', async () => {
    const onChange = vi.fn()
    await render(<ProductTagFilterField value="" onChange={onChange} />)
    await openList()
    expect([...document.body.querySelectorAll('.ptag-fpop .ptag-opt .ptag-name')].map(name => name.textContent)).toEqual(['Etiketsiz', 'İndirim', 'Penye Bluz', 'Yazlık'])
    expect(option('Etiketsiz').querySelector('.ptag-count')?.textContent).toBe('7')
    await act(async () => { box('Etiketsiz').click() })
    expect(onChange).toHaveBeenLastCalledWith('none')

    await render(<ProductTagFilterField value="none" onChange={onChange} />)
    expect(document.body.querySelector('.rr-trigger')!.textContent).toContain('Etiketsiz')
    expect(box('Etiketsiz').checked).toBe(true)
    await act(async () => { box('Penye Bluz').click() })
    expect(onChange).toHaveBeenLastCalledWith('none,t1')
    await render(<ProductTagFilterField value="none,t1" onChange={onChange} />)
    expect(document.body.querySelector('.rr-trigger')!.textContent).toContain('2 Etiket (Herhangi Biri)')
    // Etiketsiz is not a tag that went: it stays when the list is read.
    onChange.mockClear()
    await render(<ProductTagFilterField value="none,gone" onChange={onChange} />)
    expect(onChange).toHaveBeenCalledWith('none')
  })

  it('opens Etiketleri Yönet from the settings icon in the list head, with no button under the list', async () => {
    await render(<ProductTagFilterField value="t1" onChange={vi.fn()} />)
    await openList()
    const head = document.body.querySelector('.ptag-fpop > .rr-ph')!
    expect(head.textContent).toBe('EtiketTemizle')
    expect(head.querySelector('.ptag-hacts')!.lastElementChild).toBe(gear(head))
    expect(document.body.querySelector('.ptag-fpop .ptag-foot')).toBeNull()
    await act(async () => { gear(head).click() })
    expect(document.body.querySelector('[role="dialog"][aria-label="Etiket filtresi"]')).toBeNull()
    await vi.waitFor(() => expect(manageWindow()).not.toBeNull())
  })

  it('picks tags into the filter value and offers any or all once two are picked', async () => {
    const onChange = vi.fn()
    await render(<ProductTagFilterField value="" onChange={onChange} />)
    expect(document.body.querySelector('.rr-trigger')!.textContent).toContain('Tümü')
    await act(async () => { document.body.querySelector<HTMLButtonElement>('.rr-trigger')!.click() })
    // The list's code loads on the first press (product-tags-lazy.ts) and the field opens after it: wait for the window
    // itself, not a fixed time the download may outlast.
    await vi.waitFor(() => expect(document.body.querySelector('[role="dialog"][aria-label="Etiket filtresi"]')).not.toBeNull())
    await settle()
    expect(document.body.querySelector('.rr-trigger')!.getAttribute('aria-expanded')).toBe('true')
    await act(async () => { box('Penye Bluz').click() })
    expect(onChange).toHaveBeenLastCalledWith('t1')

    await render(<ProductTagFilterField value="t1,t2" onChange={onChange} />)
    expect(document.body.querySelector('.rr-trigger')!.textContent).toContain('2 Etiket (Herhangi Biri)')
    await act(async () => { button('Hepsi').click() })
    expect(onChange).toHaveBeenLastCalledWith('all:t1,t2')
  })

  it('says the tag list could not be read instead of calling it empty', async () => {
    apiState.listFails = true
    try {
      await render(<ProductTagFilterField value="" onChange={vi.fn()} />)
      await openList()
      await vi.waitFor(() => expect(document.body.querySelector('.ptag-fpop .ptag-note')?.textContent).toBe('Etiketler okunamadı. Sayfayı yenileyip yeniden deneyin.'))
    } finally {
      apiState.listFails = false
    }
  })

  it('says there is no tag yet when the list was read empty', async () => {
    apiState.tags = []
    await render(<ProductTagFilterField value="" onChange={vi.fn()} />)
    await openList()
    expect(document.body.querySelector('.ptag-fpop .ptag-note')?.textContent).toBe('Henüz etiket yok. Ürün satırındaki etiket düğmesiyle ekleyin.')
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
    expect(rows().find(text => text?.includes('Penye Bluz'))).toContain('3 model')

    const penyeRow = () => [...document.body.querySelectorAll<HTMLLIElement>('.ptag-mlist > li')].find(item => item.textContent?.includes('Penye Bluz'))!
    await act(async () => { [...penyeRow().querySelectorAll('button')].find(item => item.textContent?.includes('Yeniden Adlandır'))!.click() })
    await typeInto(document.body.querySelector<HTMLInputElement>('.ptag-medit input')!, 'Penye Tişört')
    await act(async () => { button('Kaydet').click() })
    await settle()
    expect(apiState.calls.find(call => call.method === 'PATCH')).toMatchObject({ path: '/catalog/product-tags/t1', body: { name: 'Penye Tişört' } })

    const row = [...document.body.querySelectorAll<HTMLLIElement>('.ptag-mlist > li')].find(item => item.textContent?.includes('Penye Tişört'))!
    await act(async () => { [...row.querySelectorAll('button')].find(item => item.textContent?.includes('Sil'))!.click() })
    expect(document.body.textContent).toContain('“Penye Tişört” etiketi 3 modelden kaldırılacak.')
    await act(async () => { button('Etiketi Sil').click() })
    await settle()
    expect(apiState.calls.find(call => call.method === 'DELETE')?.path).toBe('/catalog/product-tags/t1')
    expect(rows().some(text => text?.includes('Penye'))).toBe(false)
  })

  it('merges a tag renamed to another tag\'s name after a one-sentence confirmation, without a rename', async () => {
    await render(<ProductTagManageDialog onClose={vi.fn()} />)
    const row = (name: string) => [...document.body.querySelectorAll<HTMLLIElement>('.ptag-mlist > li')].find(item => item.textContent?.includes(name))!
    await act(async () => { [...row('Penye Bluz').querySelectorAll('button')].find(item => item.textContent?.includes('Yeniden Adlandır'))!.click() })
    await typeInto(document.body.querySelector<HTMLInputElement>('.ptag-medit input')!, ' YAZLIK ')
    await act(async () => { button('Kaydet').click() })
    await settle()
    expect(document.body.querySelector('.rv-confirm-message')?.textContent).toBe('“Penye Bluz” etiketi “Yazlık” etiketiyle birleştirilecek.')
    await act(async () => { button('Birleştir').click() })
    await settle()
    expect(apiState.calls.some(call => call.method === 'PATCH')).toBe(false)
    expect(apiState.calls.find(call => call.path.endsWith('/merge'))).toMatchObject({ method: 'POST', path: '/catalog/product-tags/t1/merge', body: { intoTagId: 't2' } })
    expect(document.body.querySelector('.ptag-medit')).toBeNull()
    expect(document.body.textContent).not.toContain('Penye Bluz')
  })

  it('offers the merge when the server finds the name taken by a tag the list did not have yet', async () => {
    apiState.taken = { id: 't9', name: 'Kadife', modelCount: 2, updatedAt: '2026-12-19T00:00:00Z' }
    await render(<ProductTagManageDialog onClose={vi.fn()} />)
    const row = [...document.body.querySelectorAll<HTMLLIElement>('.ptag-mlist > li')].find(item => item.textContent?.includes('İndirim'))!
    await act(async () => { [...row.querySelectorAll('button')].find(item => item.textContent?.includes('Yeniden Adlandır'))!.click() })
    await typeInto(document.body.querySelector<HTMLInputElement>('.ptag-medit input')!, 'kadife')
    await act(async () => { button('Kaydet').click() })
    await settle()
    expect(document.body.querySelector('.rv-confirm-message')?.textContent).toBe('“İndirim” etiketi “Kadife” etiketiyle birleştirilecek.')
    await act(async () => { button('Birleştir').click() })
    await settle()
    expect(apiState.calls.find(call => call.path.endsWith('/merge'))).toMatchObject({ path: '/catalog/product-tags/t3/merge', body: { intoTagId: 't9' } })
  })

  it('deletes a tag no row carries at once and refuses an empty or too long name', async () => {
    await render(<ProductTagManageDialog onClose={vi.fn()} />)
    const row = (name: string) => [...document.body.querySelectorAll<HTMLLIElement>('.ptag-mlist > li')].find(item => item.textContent?.includes(name))!
    await act(async () => { [...row('İndirim').querySelectorAll('button')].find(item => item.textContent?.includes('Sil'))!.click() })
    await settle()
    expect(document.body.querySelector('.rv-confirm-message')).toBeNull()
    expect(apiState.calls.find(call => call.method === 'DELETE')?.path).toBe('/catalog/product-tags/t3')

    await act(async () => { [...row('Yazlık').querySelectorAll('button')].find(item => item.textContent?.includes('Yeniden Adlandır'))!.click() })
    await typeInto(document.body.querySelector<HTMLInputElement>('.ptag-medit input')!, 'y'.repeat(61))
    await act(async () => { button('Kaydet').click() })
    expect(document.body.querySelector('[role="alert"]')?.textContent).toBe('Etiket adı en fazla 60 karakter olabilir.')
    await typeInto(document.body.querySelector<HTMLInputElement>('.ptag-medit input')!, '  ')
    await act(async () => { button('Kaydet').click() })
    expect(document.body.querySelector('[role="alert"]')?.textContent).toBe('Etiket adı boş olamaz.')
    expect(apiState.calls.some(call => call.method === 'PATCH')).toBe(false)
  })
})
