import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { testConnection } from '../../../../test/connection'

vi.mock('../../../../shared/api', async original => (await import('../../../../test/publish-gaps-world')).worldApi(await original<typeof import('../../../../shared/api')>()))

import { queryKeys } from '../../../../shared/api/query-keys'
import { resetWorld, world as api } from '../../../../test/publish-gaps-world'
import { settleWhileBusy } from '../../../../test/render'
import { BulkPublishDialog } from '../BulkPublishDialog'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

const stores = [testConnection({ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağaza', status: 'ACTIVE' }), testConnection({ id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada Mağaza', status: 'ACTIVE' })]
const onClose = vi.fn()
let main: HTMLElement
let root: Root
let client: QueryClient

beforeEach(() => {
  resetWorld(); onClose.mockReset()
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
    // Two categories on Hepsiburada; XL on Trendyol, which its two categories wait for, once.
    expect(tab('gaps').textContent).toBe('Eksikleri Gider3')
    expect([...panel().querySelectorAll('.pg-chip')].map(item => item.textContent)).toEqual(['Tümü3', 'Trendyol1', 'Hepsiburada2'])
    expect([...panel().querySelectorAll('.pg-value small > span')].map(item => item.textContent)).toEqual(['Trendyol', 'Gömlek, Kadın Bluz'])
    expect(panel().textContent).not.toContain(' · ')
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
    expect([...foot().querySelectorAll('.pg-foot-line > span')].map(item => item.textContent)).toEqual(['0 / 4 kayıt yayına hazır', '1 seçim kaydedilmedi'])
    api.calls = []
    await save()
    expect(foot().textContent).toContain('1 seçim kaydedildi.')
    expect(picker(bluzHb)).toBeNull()
    // The category left the list and Hepsiburada's own XL came with its fields.
    // Bluz now stands with the mapped categories, Gömlek still lacks Hepsiburada.
    expect(rowNames()).toEqual(['Gömlek', 'Bluz', 'Beden', 'Beden'])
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
    expect(xl).toHaveLength(1)
    await pick('XL için Trendyol Beden değeri', 'XL')
    await save()
    // One row and one save serve both categories: the server fills the other from the template.
    expect(api.calls.filter(call => call.startsWith('PUT'))).toEqual(['PUT /mappings/attribute-values/beden-XL'])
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
    expect(panel().querySelector('.pg-chip[aria-pressed="true"]')!.textContent).toBe('Trendyol1')
    // Trendyol lacks no category; its mapped ones stand there to be changed, no picker open.
    expect([...panel().querySelectorAll('.pg-cat .pg-current-name strong')].map(item => item.textContent)).toEqual(['Kadın Bluz', 'Gömlek'])
    expect(panel().querySelector('.pg-cat .vp-trigger')).toBeNull()
  })

  it('shows the gaps without pickers to a role that may not save mappings', async () => {
    await open('ACCOUNTING')
    expect(panel().querySelector('.vp-trigger')).toBeNull()
    expect(panel().textContent).toContain('Eşlenmemiş')
    expect(foot().textContent).toContain('Eşlemeleri yalnız sahip, yönetici ve operasyon rolleri kaydedebilir.')
  })

  it('changes a mapped category: the picker comes empty, Vazgeç brings the mapping back, a choice is saved over the old one and checked again', async () => {
    await open()
    const tyBluz = 'Bluz için Trendyol kategorisi'
    const current = () => [...panel().querySelectorAll('.pg-cat .pg-row')].find(row => row.textContent!.includes('Kadın Bluz'))!
    expect(current().querySelector('.pg-current-name small')!.textContent).toBe('Giyim')
    act(() => buttonIn(current(), 'Değiştir').click())
    await settle()
    // Nothing is chosen for the user, and leaving the change keeps the mapping.
    expect(picker(tyBluz)!.textContent).toBe('Yeni Kategori Seçin')
    expect(foot().textContent).not.toContain('kaydedilmedi')
    act(() => document.querySelector<HTMLButtonElement>(`[aria-label="Bluz için Trendyol kategorisini değiştirmekten vazgeç"]`)!.click())
    expect(picker(tyBluz)).toBeNull()
    act(() => buttonIn(panel(), 'Değiştir').click())
    await pick(tyBluz, 'Giyim > Gömlek')
    expect(foot().textContent).toContain('1 seçim kaydedilmedi')
    api.calls = []
    await save()
    expect(api.calls.filter(call => call.startsWith('PUT'))).toEqual(['PUT /mappings/categories/bluz'])
    expect(api.mapped.get('ty:bluz')).toBe('20')
    // Checked again on Trendyol: Bluz now stands on Gömlek, with its mapping to change again.
    expect(api.calls.some(call => call.includes('connectionId=ty'))).toBe(true)
    const rows = [...panel().querySelectorAll('.pg-cat .pg-row')].filter(row => row.querySelector('.pg-name strong')?.textContent === 'Bluz')
    expect(rows[0].querySelector('.pg-current-name strong')!.textContent).toBe('Gömlek')
  })

  it('holds the values of a category being changed: no picker, no Birebir Eşle, their choices out of the count until X', async () => {
    await open()
    const xl = 'XL için Trendyol Beden değeri'
    await pick(xl, 'XL')
    expect(foot().textContent).toContain('1 seçim kaydedilmedi')
    const bluz = [...panel().querySelectorAll('.pg-cat .pg-row')].find(row => row.textContent!.includes('Kadın Bluz'))!
    act(() => buttonIn(bluz, 'Değiştir').click())
    await settle()
    expect(picker(xl)!.disabled).toBe(true)
    expect(buttonIn(panel(), 'Birebir Eşle').disabled).toBe(true)
    expect(panel().querySelector('.pg-value .pg-note[role="status"]')!.textContent).toBe('Önce yeni kategoriyi kaydedin; değerler yeni kategoriye göre listelenecek.')
    expect(foot().textContent).not.toContain('kaydedilmedi')
    act(() => document.querySelector<HTMLButtonElement>('[aria-label="Bluz için Trendyol kategorisini değiştirmekten vazgeç"]')!.click())
    expect(picker(xl)!.disabled).toBe(false)
    expect(picker(xl)!.textContent).toBe('XL')
    expect(panel().querySelector('.pg-value .pg-note')).toBeNull()
    expect(foot().textContent).toContain('1 seçim kaydedilmedi')
  })

  it('"Birebir Eşle" picks the same-named store values in their rows and saves nothing until Kaydet', async () => {
    await open()
    api.calls = []
    await act(async () => { buttonIn(panel(), 'Birebir Eşle').click() })
    await settle()
    expect(picker('XL için Trendyol Beden değeri')!.textContent).toBe('XL')
    expect(panel().querySelector('.pg-value .pg-note[role="status"]')!.textContent).toBe("1 değer aynı adlı Trendyol değeriyle seçildi; kontrol edip Kaydet ve Yeniden Kontrol Et'e basın.")
    expect(api.calls.filter(call => call.startsWith('PUT'))).toEqual([])
    expect(foot().textContent).toContain('1 seçim kaydedilmedi')
    await save()
    expect(api.calls.filter(call => call.startsWith('PUT'))).toEqual(['PUT /mappings/attribute-values/beden-XL'])
  })
})
