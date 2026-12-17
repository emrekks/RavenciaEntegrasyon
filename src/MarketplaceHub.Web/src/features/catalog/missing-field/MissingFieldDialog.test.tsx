import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const api = vi.hoisted(() => ({ posts: [] as Array<{ path: string; body: Record<string, unknown> }>, failures: [] as unknown[] }))
vi.mock('../../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../../shared/api')>(),
  hubApi: vi.fn(async (path: string, init?: RequestInit) => {
    if (init?.method === 'POST') { api.posts.push({ path, body: JSON.parse(String(init.body)) as Record<string, unknown> }); return { failures: api.failures } }
    const attribute = { id: 'mat', version: 1, code: 'mat', name: 'Materyal', dataType: 'SINGLE_SELECT', values: [{ id: 'pamuk', value: 'Pamuk' }, { id: 'keten', value: 'Keten' }] }
    return [{ attributeId: 'mat', isRequired: true, allowsCustomValue: false, displayOrder: 1, role: 'ATTRIBUTE', attribute }]
  }),
  loadAllPages: vi.fn(async () => ({ items: [{ id: 'b1', name: 'Ravencia', isActive: true, version: 1 }, { id: 'b2', name: 'Eski', isActive: false, version: 1 }], nextCursor: null, hasMore: false }))
}))

import { cleanup, flush, render, until } from '../../../test/render'
import { MissingFieldDialog } from './MissingFieldDialog'
import type { MissingFieldModel, MissingFieldOutcome } from './missing-field-save'

const models: MissingFieldModel[] = [{ key: 'a', code: 'RYP010', productIds: ['p1', 'p2'] }, { key: 'b', code: 'RYP011', productIds: ['p3'] }, { key: 'c', code: 'RYP012', productIds: ['p4'] }]
const dialog = () => document.querySelector<HTMLElement>('.mf-dialog')!
const triggers = () => [...dialog().querySelectorAll<HTMLElement>('.pm-trigger')]
const button = (text: string) => [...dialog().querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.startsWith(text))!
const press = async (element: HTMLElement) => { await act(async () => { element.click() }) }
async function pick(trigger: HTMLElement, name: string) {
  await press(trigger)
  await press([...document.querySelectorAll<HTMLElement>('.mf-list [role="option"]')].find(option => option.textContent === name)!)
}

async function open(props: Partial<Parameters<typeof MissingFieldDialog>[0]> = {}) {
  const onClose = vi.fn()
  const onSaved = vi.fn<(outcome: MissingFieldOutcome) => void>()
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}>
    <MissingFieldDialog field="attribute:mat" label="Materyal" categoryId="c1" models={models} need="Panelde zorunlu; Hepsiburada da istiyor." onSaved={onSaved} onClose={onClose} {...props} />
  </QueryClientProvider>)
  await until(() => triggers().length > 0, 'the value list')
  return { onClose, onSaved }
}

beforeEach(() => { api.posts = []; api.failures = [] })
afterEach(() => cleanup())

describe('the missing field window for several models', () => {
  it('opens with nothing chosen and gives every model the one value', async () => {
    const { onClose, onSaved } = await open()
    expect(dialog().querySelector('.rr-m-head')?.textContent).toContain('3 Model')
    expect(dialog().querySelector('.mf-form')?.textContent).toContain('Panelde zorunlu; Hepsiburada da istiyor.')
    expect(button('Kaydet').disabled).toBe(true)
    await pick(triggers()[0], 'Pamuk')
    await press(button('Kaydet'))
    await flush()
    expect(api.posts).toEqual([{ path: '/products/bulk-attribute', body: { attributeId: 'mat', items: [{ productIds: ['p1', 'p2', 'p3', 'p4'], values: [{ valueId: 'pamuk', textValue: null, numberValue: null, booleanValue: null }] }] } }])
    expect(onSaved.mock.calls[0][0].saved).toHaveLength(3)
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('takes a value per model, leaves an empty one out, and keeps a refused one open with its reason', async () => {
    const { onClose, onSaved } = await open()
    await press(button('Modele Göre'))
    expect(triggers()).toHaveLength(3)
    await pick(triggers()[0], 'Pamuk')
    await pick(triggers()[2], 'Keten')
    expect(button('Kaydet').textContent).toBe('Kaydet (2)')
    api.failures = [{ model: 'RYP012', code: 'CATEGORY_MISMATCH', message: 'Modelin kategorisinde Materyal özelliği yok; yazılmadı.', productIds: ['p4'] }]
    await press(button('Kaydet'))
    await flush()
    expect((api.posts[0].body.items as Array<{ productIds: string[] }>).map(item => item.productIds)).toEqual([['p1', 'p2'], ['p4']])
    expect(onSaved.mock.calls[0][0].saved.map(model => model.code)).toEqual(['RYP010'])
    expect(onClose).not.toHaveBeenCalled()
    // The written model left the window, the empty and the refused ones are still there.
    expect([...dialog().querySelectorAll('.mf-models > li > span:first-child')].map(item => item.textContent)).toEqual(['RYP011', 'RYP012'])
    expect(dialog().querySelector('.mf-models em')?.textContent).toContain('Materyal özelliği yok')
  })

  it('keeps the value of the one model left after a partly refused save', async () => {
    await open({ models: models.slice(0, 2) })
    await press(button('Modele Göre'))
    await pick(triggers()[0], 'Pamuk')
    await pick(triggers()[1], 'Keten')
    api.failures = [{ model: 'RYP011', code: 'CHANGED_MEANWHILE', message: 'Değişti; yazılmadı.', productIds: ['p3'] }]
    await press(button('Kaydet'))
    await flush()
    expect(triggers().map(trigger => trigger.textContent)).toEqual(['Keten'])
    expect(dialog().querySelector('.rr-err')?.textContent).toBe('Değişti; yazılmadı.')
    expect(button('Kaydet').disabled).toBe(false)
  })

  it('lists only the active brands', async () => {
    await open({ field: 'brandId', label: 'Marka', models: [models[0]] })
    await press(triggers()[0])
    expect([...document.querySelectorAll('.mf-list [role="option"]')].map(option => option.textContent)).toEqual(['Ravencia'])
  })
})
