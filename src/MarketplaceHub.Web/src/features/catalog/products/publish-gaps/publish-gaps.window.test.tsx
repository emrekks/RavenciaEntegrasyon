import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { testConnection } from '../../../../test/connection'

vi.mock('../../../../shared/api', async original => (await import('../../../../test/publish-gaps-world')).worldApi(await original<typeof import('../../../../shared/api')>()))

import { queryKeys } from '../../../../shared/api/query-keys'
import { resetWorld, world as api } from '../../../../test/publish-gaps-world'
import {
  WithToasts, buttonIn, foot, footLine, headNote, panel, selectSide, side, sideLabels, step, stepHead, stepNote, stepState, stepTitles, toasts
} from '../../../../test/publish-gaps-ui'
import { settleWhileBusy } from '../../../../test/render'
import { BulkPublishDialog } from '../BulkPublishDialog'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

// Two stores: Trendyol has both panel categories (Bluz, Gömlek) and lacks the value XL in each; Hepsiburada has neither (publish-gaps-world).
const stores = [testConnection({ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağaza', status: 'ACTIVE' }), testConnection({ id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada Mağaza', status: 'ACTIVE' })]
const onClose = vi.fn()
let main: HTMLElement
let root: Root
let client: QueryClient

beforeEach(() => {
  resetWorld(); onClose.mockReset(); toasts.length = 0
  main = document.createElement('main'); document.body.append(main); root = createRoot(main)
})
afterEach(() => { act(() => root.unmount()); main.remove() })

const settle = () => settleWhileBusy(client, 8, 5)
async function open(role = 'OWNER') {
  await Promise.all([import('../BulkPublishPlatformCard'), import('./PublishGapsTab')])
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role })
  await act(async () => {
    root.render(<QueryClientProvider client={client}><WithToasts>
      <BulkPublishDialog productIds={['a1', 'a2', 'b1', 'c1']} cardCount={3} connections={stores} products={[]} onClose={onClose} onDone={vi.fn()} />
    </WithToasts></QueryClientProvider>)
  })
  await settle()
  act(() => tab('gaps').click())
}
const tab = (name: string) => document.querySelector<HTMLButtonElement>(`[role="tab"][data-tab="${name}"]`)!
const picker = (label: string) => document.querySelector<HTMLButtonElement>(`.vp-trigger[aria-label="${label}"]`)
async function pick(label: string, option: string) {
  act(() => picker(label)!.click())
  await settle()
  act(() => [...document.querySelectorAll<HTMLButtonElement>('.vp-list [role="option"]')].find(item => item.textContent === option)!.click())
}
async function saveStep(title: string) { await act(async () => { buttonIn(step(title), 'Kaydet').click() }); await settle() }
const paths = () => [...step('Kategori').querySelectorAll('.pg-crow')].map(row => [row.querySelector('.pg-who-text > b')!.textContent, row.querySelector('.pg-path')?.textContent])
const bluzHb = 'Bluz için Hepsiburada kategorisi'
const gomlekHb = 'Gömlek için Hepsiburada kategorisi'
const xlTy = 'XL için Trendyol Beden değeri'

describe('Eksikleri Gider, step by step', () => {
  it('lists the stores with a plain status and opens the first with steps left on its numbered steps', async () => {
    await open()
    // Trendyol's values (XL in both categories, one decision) and Hepsiburada's categories: two steps left.
    expect(tab('gaps').textContent).toBe('Eksikleri Gider2')
    expect(sideLabels()).toEqual(['Trendyol: 1 adım kaldı', 'Hepsiburada: Kategori seçilmeli'])
    expect(side('Trendyol').getAttribute('aria-pressed')).toBe('true')
    // Nothing the products lack: no "Ürün Bilgileri".
    expect(panel().textContent).not.toContain('Ürün Bilgileri')
    expect(stepTitles()).toEqual(['Kategori', 'Beden Değerleri'])
    expect(headNote()).toBe("2 adımın 1'i tamam")
    expect([stepState('Kategori'), stepState('Beden Değerleri')]).toEqual(['is-done', 'is-open'])
    // Where each panel category stands on Trendyol, by its whole path, with the models it serves.
    expect(paths()).toEqual([['Bluz', 'Giyim›Kadın Bluz'], ['Gömlek', 'Giyim›Gömlek']])
    expect(step('Kategori').querySelector('.pg-who-text small')!.textContent).toBe('MZ01, MZ02')
    expect(stepNote('Beden Değerleri')).toBe('Kategori: Gömlek, Kadın Bluz')
    expect([...step('Beden Değerleri').querySelectorAll('.pg-vrow.is-head > span')].map(item => item.textContent)).toEqual(['Sizin Bedeniniz', 'Trendyol’daki Karşılığı'])
    expect(picker(xlTy)!.textContent).toBe('Seçin')
    expect(footLine()).toBe('Trendyol için 1 / 2 adım tamam')
    expect(panel().textContent).not.toContain(' · ')
  })

  it('shows each model’s picture and opens it large in the product list’s preview', async () => {
    await open()
    const thumb = step('Kategori').querySelector<HTMLAnchorElement>('a.pg-thumb[aria-label="MZ01 MZ01 a1 görselini büyüt"]')!
    // A link to the picture itself (a new tab with the middle button); a press opens the preview.
    expect(thumb.getAttribute('href')).toContain('cdn.example/a.jpg')
    expect(thumb.querySelector('img')!.getAttribute('src')).toContain('cdn.example/a.jpg')
    act(() => thumb.click())
    const preview = document.querySelector('.rr-layer .rr-modal')!
    expect(preview.querySelector('h2')!.textContent).toBe('MZ01 a1')
    expect(preview.querySelector('.rr-m-head p')!.textContent).toBe('Model Kodu: MZ01')
    expect(preview.querySelector('.rr-img-preview img')!.getAttribute('src')).toContain('cdn.example/a.jpg')
  })

  it('reads a store’s category list only when a picker opens, and chooses nothing', async () => {
    await open()
    selectSide('Hepsiburada')
    expect(stepTitles()).toEqual(['Kategori'])
    expect(stepNote('Kategori')).toBe('2 panel kategorisi için Hepsiburada kategorisini seçin')
    expect(api.calls.some(call => call === 'GET /reference-data/categories?connectionId=hb')).toBe(false)
    act(() => picker(bluzHb)!.click())
    await settle()
    expect(api.calls.filter(call => call === 'GET /reference-data/categories?connectionId=hb')).toHaveLength(1)
    expect(document.querySelector('.vp-group')).toBeNull()
    expect(picker(bluzHb)!.textContent).toBe('Hepsiburada Kategorisi Seçin')
  })

  it('saves a step by itself, says so, ticks it and opens the values the categories bring; the step count stays', async () => {
    await open()
    selectSide('Hepsiburada')
    await pick(bluzHb, 'Giyim > Kadın Bluz')
    await pick(gomlekHb, 'Giyim > Gömlek')
    expect(step('Kategori').querySelector('.pg-tag.is-warning')!.textContent).toBe('Kaydedilmedi')
    expect(foot().querySelector('.pg-unsaved')!.textContent).toBe('2 seçim kaydedilmedi')
    api.calls = []
    await saveStep('Kategori')
    expect(toasts).toEqual(['Hepsiburada: 2 kategori kaydedildi'])
    expect(api.calls.filter(call => call.startsWith('PUT'))).toEqual(['PUT /mappings/categories/bluz', 'PUT /mappings/categories/gomlek'])
    // Only Hepsiburada was checked again, and no product was read.
    expect(api.calls.filter(call => /\/products\/|connectionId=ty/.test(call))).toEqual([])
    // The category step stays, ticked, with the paths; Hepsiburada's own XL came with the fields and is the step open now.
    expect(stepTitles()).toEqual(['Kategori', 'Beden Değerleri'])
    expect([stepState('Kategori'), stepState('Beden Değerleri')]).toEqual(['is-done', 'is-open'])
    expect(paths()).toEqual([['Bluz', 'Giyim›Kadın Bluz'], ['Gömlek', 'Giyim›Gömlek']])
    expect(picker('XL için Hepsiburada Beden değeri')).not.toBeNull()
    expect(headNote()).toBe("2 adımın 1'i tamam")
    expect(sideLabels()).toEqual(['Trendyol: 1 adım kaldı', 'Hepsiburada: 1 adım kaldı'])
    expect(foot().querySelector('.pg-unsaved')).toBeNull()
  })

  it('keeps a finished step on the list, ticked, and calls the store ready', async () => {
    await open()
    await pick(xlTy, 'XL')
    await saveStep('Beden Değerleri')
    // One row and one save serve both categories: the server fills the other from the template.
    expect(api.calls.filter(call => call.startsWith('PUT'))).toEqual(['PUT /mappings/attribute-values/beden-XL'])
    expect(toasts).toEqual(['Trendyol Beden değeri kaydedildi'])
    expect(stepTitles()).toEqual(['Kategori', 'Beden Değerleri'])
    expect(stepState('Beden Değerleri')).toBe('is-done')
    expect(stepNote('Beden Değerleri')).toBe('Tamamlandı')
    expect(headNote()).toBe("2 adımın 2'si tamam")
    expect(footLine()).toBe('Trendyol için 2 / 2 adım tamam')
    expect(sideLabels()[0]).toBe('Trendyol: Hazır')
    expect(panel().querySelector('.pg-ready-line')!.textContent).toContain('Trendyol hazır')
  })

  it('reaches "Hepsi hazır" and leads back to stores that can be picked', async () => {
    api.mapped = new Map([['ty:bluz', '10'], ['ty:gomlek', '20'], ['hb:bluz', '10'], ['hb:gomlek', '20']]); api.values = new Set(['hb'])
    await open()
    await pick(xlTy, 'XL')
    await saveStep('Beden Değerleri')
    expect(panel().textContent).toContain('Hepsi hazır')
    expect(footLine()).toBe('Hepsi hazır')
    act(() => buttonIn(foot(), 'Platformlara Dön').click())
    const heads = [...document.querySelectorAll<HTMLButtonElement>('.publish-platform-card-head')]
    expect(heads.map(head => head.disabled)).toEqual([false, false])
  })

  it('shows a refusal on its own row, keeps that choice and saves the others', async () => {
    api.refuse = 'bluz'
    await open()
    selectSide('Hepsiburada')
    await pick(bluzHb, 'Giyim > Kadın Bluz')
    await pick(gomlekHb, 'Giyim > Gömlek')
    await saveStep('Kategori')
    const row = step('Kategori').querySelector('.pg-crow[aria-label="Bluz"]')!
    expect(row.querySelector('[role="alert"]')!.textContent).toBe('Kategori kapalı.')
    expect(picker(bluzHb)!.textContent).toBe('Kadın Bluz')
    expect(picker(gomlekHb)).toBeNull()
    expect(toasts).toEqual(['Hepsiburada kategorisi kaydedildi', '1 seçim kaydedilemedi; nedeni satırında.'])
    expect(foot().querySelector('.pg-unsaved')!.textContent).toBe('1 seçim kaydedilmedi')
  })

  it('keeps the choices while the stores and the tabs change, asks before the window closes, and a step’s Vazgeç drops its own', async () => {
    await open()
    selectSide('Hepsiburada')
    await pick(bluzHb, 'Giyim > Kadın Bluz')
    selectSide('Trendyol')
    expect(picker(bluzHb)).toBeNull()
    act(() => tab('stores').click())
    act(() => tab('gaps').click())
    selectSide('Hepsiburada')
    expect(picker(bluzHb)!.textContent).toBe('Kadın Bluz')
    act(() => document.querySelector<HTMLButtonElement>('.bulk-publish-window .modal-close')!.click())
    expect(onClose).not.toHaveBeenCalled()
    expect(document.body.textContent).toContain('Kapatırsanız 1 değişiklik silinir.')
    act(() => buttonIn(document.body, 'Düzenlemeye Dön').click())
    act(() => buttonIn(step('Kategori'), 'Vazgeç').click())
    expect(picker(bluzHb)!.textContent).toBe('Hepsiburada Kategorisi Seçin')
    act(() => document.querySelector<HTMLButtonElement>('.bulk-publish-window .modal-close')!.click())
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('opens on the store whose red pill was pressed', async () => {
    await open()
    act(() => tab('stores').click())
    act(() => [...document.querySelectorAll<HTMLButtonElement>('.publish-gap-pill')].find(item => item.getAttribute('aria-label')!.includes('Hepsiburada'))!.click())
    expect(side('Hepsiburada').getAttribute('aria-pressed')).toBe('true')
    expect(picker(bluzHb)).not.toBeNull()
  })

  it('shows the steps without pickers to a role that may not save mappings', async () => {
    await open('ACCOUNTING')
    expect(panel().querySelector('.vp-trigger')).toBeNull()
    expect(panel().querySelector('.pg-step-save button')).toBeNull()
    expect(step('Beden Değerleri').textContent).toContain('Eşlenmemiş')
    expect(foot().textContent).toContain('Eşlemeleri yalnız sahip, yönetici ve operasyon rolleri kaydedebilir.')
  })

  it('changes a mapped category: the picker comes empty, the values wait locked, X brings the mapping back, a choice is saved and checked again', async () => {
    await open()
    const tyBluz = 'Bluz için Trendyol kategorisi'
    await pick(xlTy, 'XL')
    act(() => buttonIn(step('Kategori').querySelector('.pg-crow[aria-label="Bluz"]')!, 'Değiştir').click())
    await settle()
    // Nothing is chosen for the user; the values of the category being changed wait for it, their choice out of the count.
    expect(picker(tyBluz)!.textContent).toBe('Yeni Kategori Seçin')
    expect(step('Kategori').querySelector('.pg-was')!.textContent).toBe('Şu an: Giyim›Kadın Bluz')
    expect(stepState('Kategori')).toBe('is-open')
    expect(stepState('Beden Değerleri')).toBe('is-locked')
    expect(stepHead('Beden Değerleri').disabled).toBe(true)
    expect(stepNote('Beden Değerleri')).toBe('Kategoriyi kaydedince açılır; Beden değerleri seçtiğiniz kategoriye göre listelenir.')
    expect(foot().querySelector('.pg-unsaved')).toBeNull()
    act(() => document.querySelector<HTMLButtonElement>('[aria-label="Bluz için Trendyol kategorisini değiştirmekten vazgeç"]')!.click())
    expect(picker(tyBluz)).toBeNull()
    expect(stepState('Beden Değerleri')).toBe('is-open')
    expect(picker(xlTy)!.textContent).toBe('XL')
    expect(foot().querySelector('.pg-unsaved')!.textContent).toBe('1 seçim kaydedilmedi')
    act(() => buttonIn(step('Kategori').querySelector('.pg-crow[aria-label="Bluz"]')!, 'Değiştir').click())
    await pick(tyBluz, 'Giyim > Gömlek')
    // A category chosen and not saved keeps its values locked too.
    expect(stepState('Beden Değerleri')).toBe('is-locked')
    api.calls = []
    await saveStep('Kategori')
    expect(api.calls.filter(call => call.startsWith('PUT'))).toEqual(['PUT /mappings/categories/bluz'])
    expect(api.mapped.get('ty:bluz')).toBe('20')
    expect(toasts).toEqual(['Trendyol kategorisi kaydedildi'])
    expect(api.calls.some(call => call.includes('connectionId=ty'))).toBe(true)
    expect(paths()[0]).toEqual(['Bluz', 'Giyim›Gömlek'])
  })

  it('"Aynı Adlıları Seç" fills the same-named store values in their pickers and saves nothing until the step’s Kaydet', async () => {
    await open()
    api.calls = []
    await act(async () => { buttonIn(step('Beden Değerleri'), 'Aynı Adlıları Seç').click() })
    await settle()
    expect(picker(xlTy)!.textContent).toBe('XL')
    expect(step('Beden Değerleri').querySelector('.pg-note[role="status"]')!.textContent).toBe('1 değer aynı adlı Trendyol değeriyle seçildi; kontrol edip Kaydet’e basın.')
    expect(api.calls.filter(call => call.startsWith('PUT'))).toEqual([])
    expect(step('Beden Değerleri').querySelector('.pg-tag.is-warning')!.textContent).toBe('Kaydedilmedi')
    await saveStep('Beden Değerleri')
    expect(api.calls.filter(call => call.startsWith('PUT'))).toEqual(['PUT /mappings/attribute-values/beden-XL'])
  })

  it('drops the note of "Aynı Adlıları Seç" with the choices a Vazgeç gives up (L44-7)', async () => {
    await open()
    await act(async () => { buttonIn(step('Beden Değerleri'), 'Aynı Adlıları Seç').click() })
    await settle()
    expect(step('Beden Değerleri').querySelector('.pg-note')).not.toBeNull()
    act(() => buttonIn(step('Beden Değerleri'), 'Vazgeç').click())
    expect(picker(xlTy)!.textContent).toBe('Seçin')
    expect(step('Beden Değerleri').querySelector('.pg-note')).toBeNull()
  })

  it('does not call a store ready while a record of it could not be read (L44-1)', async () => {
    resetWorld({ mapped: new Map([['ty:bluz', '10'], ['ty:gomlek', '20'], ['hb:bluz', '10'], ['hb:gomlek', '20']]), values: new Set(['ty', 'hb']), unreadable: new Set(['c1']) })
    await open()
    expect(sideLabels()).toEqual(['Trendyol: Okunamayan kayıt var', 'Hepsiburada: Okunamayan kayıt var', 'Ürün Bilgileri: 1 kayıt okunamadı'])
    selectSide('Trendyol')
    expect(panel().querySelector('.pg-ready-line')).toBeNull()
    expect(panel().querySelector('.pg-waiting')!.textContent).toContain('Yeniden Kontrol Et')
  })
})

// Owner, 22 Dec 2026: a store whose send refuses the brand cannot be chosen, and the brand is mapped over the window.
describe('a brand the store has no counterpart for', () => {
  const storeCard = (name: string) => [...document.querySelectorAll('.publish-platform-card')].find(card => card.textContent?.includes(name))!
  const head = (name: string) => storeCard(name).querySelector<HTMLButtonElement>('.publish-platform-card-head')!

  it('keeps the store off, names the reason and opens it again once the brand is mapped there', async () => {
    resetWorld({ mapped: new Map([['ty:bluz', '10'], ['ty:gomlek', '20'], ['hb:bluz', '10'], ['hb:gomlek', '20']]), values: new Set(['ty', 'hb']), brandUnmapped: new Set(['hb']) })
    await open()
    act(() => tab('stores').click())
    expect(head('Hepsiburada').disabled).toBe(true)
    expect(head('Trendyol').disabled).toBe(false)
    // Tümünü Seç leaves the refused store out of the count.
    act(() => [...document.querySelectorAll<HTMLButtonElement>('.bulk-publish-foot button')].find(button => button.textContent === 'Tümünü Seç')!.click())
    expect(document.querySelector('.bulk-publish-foot strong')!.textContent).toBe('1 platform seçildi')

    act(() => tab('gaps').click())
    selectSide('Hepsiburada')
    expect(stepTitles()).toContain('Marka Eşleme')
    expect(step('Marka Eşleme').textContent).toContain('Hepsiburada markası eşlenmemiş')
    expect(step('Marka Eşleme').textContent).toContain('MZ01, MZ02, MZ03')
    const address = window.location.href
    act(() => buttonIn(step('Marka Eşleme'), 'Marka Eşle').click())
    await settle()
    const dialog = document.querySelector<HTMLElement>('.brand-mapping-dialog')!
    // Nothing is chosen for the user, though a brand of the same name is listed.
    expect(dialog.querySelector('.is-chosen')).toBeNull()
    expect(buttonIn(dialog, 'Eşlemeyi Kaydet').disabled).toBe(true)
    act(() => buttonIn(dialog, 'RAVENCIA').click())
    await act(async () => buttonIn(dialog, 'Eşlemeyi Kaydet').click())
    await settle()
    expect(api.brandSaves).toEqual([{ connectionId: 'hb', snapshotId: 'brands', externalId: 'rv', externalName: 'RAVENCIA', status: 'VERIFIED' }])
    expect(document.querySelector('.brand-mapping-dialog')).toBeNull()
    expect(window.location.href).toBe(address)
    act(() => tab('stores').click())
    expect(head('Hepsiburada').disabled).toBe(false)
    // What was chosen before stays chosen.
    expect(head('Trendyol').getAttribute('aria-pressed')).toBe('true')
  })
})
