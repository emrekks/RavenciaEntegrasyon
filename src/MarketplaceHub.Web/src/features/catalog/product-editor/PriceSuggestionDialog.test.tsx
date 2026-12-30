import { act, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const apiState = vi.hoisted(() => ({ paths: [] as string[], figures: [] as unknown[] }))

// The hints are static text: the dialog asks the API for the shop's own cost figures only.
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return { ...original, hubApi: vi.fn(async (path: string) => { if (path === '/connections/cost-figures') return { items: apiState.figures }; apiState.paths.push(path); throw new Error('the dialog must not call the API') }) }
})

import { PriceSuggestionLink } from './PriceSuggestionDialog'
import { evaluatePrice, psychologicalPrice, roundLabel, suggestPrice } from './price-suggestion'
import { queryKeys } from '../../../shared/api/query-keys'
import { setStorageScope } from '../../../shared/storage-scope'
import { settleWhileBusy } from '../../../test/render'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let container: HTMLElement
let root: Root
let client: QueryClient

beforeEach(() => {
  try { window.localStorage.clear() } catch { /* no storage */ }
  apiState.paths = []
  apiState.figures = []
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  container = document.createElement('main')
  document.body.append(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

// The pricing card's fields as the editor holds them.
function Panel({ cost = '200', vatRate = '20' }: { cost?: string; vatRate?: string }) {
  const [sale, setSale] = useState('')
  const [list, setList] = useState('')
  return <section>
    <PriceSuggestionLink fields={{ cost, vatRate, vatIncluded: true, listPrice: list }} onApply={prices => { setSale(prices.salePrice); setList(prices.listPrice) }} />
    <label>Liste Fiyatı<input aria-label="Liste Fiyatı" value={list} readOnly /></label>
    <label>Satış Fiyatı<input aria-label="Satış Fiyatı" value={sale} readOnly /></label>
  </section>
}

const button = (text: string) => [...document.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent === text)!
const settle = () => settleWhileBusy(client, 1, 10)
const open = async (cost?: string, vatRate?: string) => {
  act(() => root.render(<QueryClientProvider client={client}><Panel cost={cost} vatRate={vatRate} /></QueryClientProvider>))
  act(() => button('Hesapla').click())
  await settle()
}
// The card a field's "i" opens, after a tap on it.
function hint(label: string) {
  const mark = document.querySelector<HTMLButtonElement>(`button.title-hint[aria-label="${label} hakkında"]`)!
  expect(mark).not.toBeNull()
  act(() => mark.click())
  const tip = document.getElementById(mark.getAttribute('aria-describedby')!)!
  expect(tip.hidden).toBe(false)
  const text = tip.textContent ?? ''
  act(() => { document.body.dispatchEvent(new Event('pointerdown', { bubbles: true })) })
  return text
}

const typed = (label: string) => [...document.querySelectorAll<HTMLInputElement>('.price-suggestion-field input')].find(input => document.querySelector(`label[for="${input.id}"]`)?.textContent === label)?.value

describe('PriceSuggestionLink', () => {
  it('opens with the commission typed before only for the account that typed it', async () => {
    window.localStorage.setItem('rv.priceSuggestion.assumptions.v2', '{"commissionRate":"17","cargo":"63"}')
    setStorageScope('tenant-a', 'user-1')
    try {
      await open()
      expect(typed('Komisyon Oranı (%)')).toBe('17')
      act(() => root.unmount())
      root = createRoot(container)
      setStorageScope('tenant-b', 'user-9')
      await open()
      expect(typed('Komisyon Oranı (%)')).toBe('21,5')
    } finally { setStorageScope(null, null) }
  })

  it('suggests nothing for a product without a KDV rate and says why', async () => {
    await open('200', '')
    expect(document.querySelector('[data-testid="price-suggestion-price"]')).toBeNull()
    expect(document.querySelector('.price-suggestion-empty')?.textContent).toBe('KDV oranı girilmemiş; önce KDV Oranı seçin.')
    expect(button('Fiyatı Uygula').disabled).toBe(true)
  })

  // O2: the editor's loaded cost may hold four decimals (12,3456); the window reads it as it is, not as an unreadable entry.
  it('reads a loaded four-decimal cost as it is', async () => {
    await open('12,3456')
    act(() => button('Fiyatı Uygula').click())
    const expected = String(suggestPrice({ cost: 12.3456, targetRate: 65, basis: 'cost', commissionRate: 21.5, cargo: 100, serviceFee: 13.19, vatRate: 20, vatIncluded: true })!.price).replace('.', ',')
    expect(container.querySelector<HTMLInputElement>('input[aria-label="Satış Fiyatı"]')!.value).toBe(expected)
  })
  // B5: the cost read "1.250" as 1,25 (Number with the comma swapped). One rule now: 1250, and "1.25" is refused.
  it('reads a typed cost of "1.250" as 1250 and refuses "1.25"', async () => {
    await open()
    const cost = document.querySelector<HTMLInputElement>('.price-suggestion-modal input')!
    const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!
    act(() => { setter.call(cost, '1.250'); cost.dispatchEvent(new Event('input', { bubbles: true })) })
    act(() => button('Fiyatı Uygula').click())
    const expected = String(suggestPrice({ cost: 1250, targetRate: 65, basis: 'cost', commissionRate: 21.5, cargo: 100, serviceFee: 13.19, vatRate: 20, vatIncluded: true })!.price).replace('.', ',')
    expect(container.querySelector<HTMLInputElement>('input[aria-label="Satış Fiyatı"]')!.value).toBe(expected)
    act(() => button('Hesapla').click())
    await settle()
    const again = document.querySelector<HTMLInputElement>('.price-suggestion-modal input')!
    act(() => { setter.call(again, '1.25'); again.dispatchEvent(new Event('input', { bubbles: true })) })
    expect(button('Fiyatı Uygula').disabled).toBe(true)
    expect(document.querySelector('.price-suggestion-modal')?.textContent).toContain('nokta yalnız binlik ayırıcıdır')
  })

  it('opens the window from Hesapla and Fiyatı Uygula fills Satış Fiyatı', async () => {
    await open()
    const modal = document.querySelector('.price-suggestion-modal')!
    expect(modal).not.toBeNull()
    expect(modal.querySelector<HTMLInputElement>('input')!.value).toBe('200')
    expect(button('Maliyete Göre').getAttribute('aria-pressed')).toBe('true')
    act(() => button('Fiyatı Uygula').click())
    expect(document.querySelector('.price-suggestion-modal')).toBeNull()
    const expected = String(suggestPrice({ cost: 200, targetRate: 65, basis: 'cost', commissionRate: 21.5, cargo: 100, serviceFee: 13.19, vatRate: 20, vatIncluded: true })!.price).replace('.', ',')
    expect(container.querySelector<HTMLInputElement>('input[aria-label="Satış Fiyatı"]')!.value).toBe(expected)
    expect(container.querySelector<HTMLInputElement>('input[aria-label="Liste Fiyatı"]')!.value).toBe(expected)
  })

  it('puts an "i" beside Komisyon, Kargo and Hizmet Bedeli with the published women\'s clothing figures, without calling the API', async () => {
    await open()
    expect(apiState.paths).toEqual([])
    // Each input keeps its label's text as its name: the hint sits beside the label, not inside it.
    for (const label of ['Komisyon Oranı (%)', 'Kargo Ücreti (₺)', 'Hizmet Bedeli (₺ ya da %)']) {
      const field = [...document.querySelectorAll('label')].find(item => item.textContent === label)!
      expect(document.getElementById(field.htmlFor)?.tagName).toBe('INPUT')
      expect(document.querySelector(`button.title-hint[aria-label="${label} hakkında"] .ui-icon-infoCircle`)).not.toBeNull()
    }

    const commission = hint('Komisyon Oranı (%)')
    expect(commission).toContain('Trendyol %21,5')
    expect(commission).toContain('Hepsiburada %21,6')
    expect(commission).toContain('N11 %20')
    expect(commission).toContain('Pazarama %19')
    expect(commission).toContain('PttAVM %15')
    expect(commission).toContain('Shopify %6,29')
    expect(commission).toContain('Kadın giyim, Ekim 2026’da yayınlanan değerler; sizinki farklı olabilir.')

    const cargo = hint('Kargo Ücreti (₺)')
    expect(cargo).toContain('Trendyol 98,34 ₺')
    expect(cargo).toContain('Hepsiburada 98,39 ₺')
    expect(cargo).toContain('N11 100,50 ₺')
    expect(cargo).toContain('Pazarama 112,33 ₺')
    expect(cargo).toContain('PttAVM 81,25 ₺')
    expect(cargo).toContain('Shopify 120 ₺')

    const fee = hint('Hizmet Bedeli (₺ ya da %)')
    expect(fee).toContain('Trendyol 13,19 ₺')
    expect(fee).toContain('Hepsiburada 13,19 ₺')
    expect(fee).toContain('N11 %2')
    expect(fee).toContain('Pazarama 8,28 ₺')
    expect(fee).toContain('PttAVM %1,5')
    expect(fee).toContain('Shopify 0 ₺')
  })
})

describe('PriceSuggestionDialog costs', () => {
  const box = (label: string) => document.getElementById([...document.querySelectorAll<HTMLLabelElement>('.price-suggestion-modal label')].find(item => item.textContent === label)!.htmlFor) as HTMLInputElement
  const type = (label: string, value: string) => act(() => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(box(label), value)
    box(label).dispatchEvent(new Event('input', { bubbles: true }))
  })
  const salePrice = () => container.querySelector<HTMLInputElement>('input[aria-label="Satış Fiyatı"]')!.value

  it('shows the hints, the installation’s own figures, to no other workspace', async () => {
    client.setQueryData(queryKeys.me(), { hostWorkspace: false })
    await open()
    expect(document.querySelector('.price-suggestion-modal, [role="dialog"]')).not.toBeNull()
    expect(document.querySelector('button.title-hint[aria-label="Kargo Ücreti (₺) hakkında"]')).toBeNull()
    expect(document.querySelector('button.title-hint[aria-label="Komisyon Oranı (%) hakkında"]')).toBeNull()
  })

  it('starts with the same costs in another workspace, and leaves its target empty', async () => {
    client.setQueryData(queryKeys.me(), { hostWorkspace: false })
    await open()
    expect(['Komisyon Oranı (%)', 'Kargo Ücreti (₺)', 'Hizmet Bedeli (₺ ya da %)'].map(label => box(label).value)).toEqual(['21,5', '100', '13,19'])
    expect(document.querySelector<HTMLInputElement>('.price-suggestion-fields > label:nth-child(2) input')!.value).toBe('')
    expect(button('Fiyatı Uygula').disabled).toBe(true)
  })

  it('opens with the figures the shop saved for its Trendyol store, over what the browser kept', async () => {
    client.setQueryData(queryKeys.me(), { hostWorkspace: false })
    const ty = { connectionId: 'c-ty', platformCode: 'TRENDYOL', commissionRate: 18, cargo: null, serviceFee: null, serviceFeeRate: null, onlyStore: true }
    await open()
    type('Kargo Ücreti (₺)', '90')
    act(() => root.render(null))
    apiState.figures = [{ ...ty, platformCode: 'HEPSIBURADA', commissionRate: 5 }, ty]
    client.clear()
    client.setQueryData(queryKeys.me(), { hostWorkspace: false })
    await open()
    expect([box('Komisyon Oranı (%)').value, box('Kargo Ücreti (₺)').value, box('Hizmet Bedeli (₺ ya da %)').value]).toEqual(['18', '90', '13,19'])
    type('Komisyon Oranı (%)', '17,5')
    expect(box('Komisyon Oranı (%)').value).toBe('17,5')
  })

  // The window names no store: with a second Trendyol store neither one's figures may price the product.
  it('takes no store’s figures when the shop has two Trendyol stores', async () => {
    client.setQueryData(queryKeys.me(), { hostWorkspace: false })
    apiState.figures = [{ connectionId: 'c-1', platformCode: 'TRENDYOL', commissionRate: 18, cargo: 80, serviceFee: 5, serviceFeeRate: null, onlyStore: false }]
    await open()
    expect([box('Komisyon Oranı (%)').value, box('Kargo Ücreti (₺)').value, box('Hizmet Bedeli (₺ ya da %)').value]).toEqual(['21,5', '100', '13,19'])
  })

  // L41-10: the hint says N11 %2 and PttAVM %1,5, and the box took lira only.
  it('takes the service fee as a share of the price', async () => {
    const base = { cost: 200, targetRate: 65, basis: 'cost', commissionRate: 21.5, cargo: 100, serviceFee: 0, vatRate: 20, vatIncluded: true } as const
    for (const typed of ['%2', '2%', '% 2']) {
      await open()
      type('Hizmet Bedeli (₺ ya da %)', typed)
      act(() => button('Fiyatı Uygula').click())
      expect(salePrice()).toBe(String(suggestPrice({ ...base, serviceFeeRate: 2 })!.price).replace('.', ','))
    }
    const at1000 = evaluatePrice(1000, { ...base, serviceFeeRate: 2 })
    expect(at1000).toEqual(evaluatePrice(1000, { ...base, serviceFee: 20 }))
  })

  // VKL-1: "Bu oran için fiyat bulunamadı" was said of an empty commission.
  it('names and marks the boxes that are empty or unreadable', async () => {
    await open()
    type('Komisyon Oranı (%)', '')
    const text = () => document.querySelector('.price-suggestion-empty')!.textContent
    expect(text()).toBe('Komisyon Oranı boş ya da okunamadı; 12,5 biçiminde yazın.')
    expect(box('Komisyon Oranı (%)').getAttribute('aria-invalid')).toBe('true')
    type('Hizmet Bedeli (₺ ya da %)', '1.25')
    expect(text()).toBe('Komisyon Oranı, Hizmet Bedeli boş ya da okunamadı; 12,5 biçiminde yazın.')
    type('Komisyon Oranı (%)', '99'); type('Hizmet Bedeli (₺ ya da %)', '0')
    expect(text()).toContain('Bu oran için fiyat bulunamadı')
  })
})

describe('PriceSuggestionDialog defaults', () => {
  it('opens with 21,5 % commission, 100 TL cargo, 65 % target rate and a decimal comma that can be typed', async () => {
    await open()
    const modal = document.querySelector('.price-suggestion-modal')!
    const value = (label: string) => (document.getElementById([...modal.querySelectorAll('label')].find(item => item.textContent === label)!.htmlFor) as HTMLInputElement).value
    expect(value('Komisyon Oranı (%)')).toBe('21,5')
    expect(value('Kargo Ücreti (₺)')).toBe('100')
    expect(value('Hizmet Bedeli (₺ ya da %)')).toBe('13,19')
    expect([...modal.querySelectorAll('input')].every(input => input.type === 'text')).toBe(true)
    expect([...modal.querySelectorAll('input')].some(input => input.value === '65')).toBe(true)
  })
})

describe('PriceSuggestionDialog Yuvarla', () => {
  const lira = new Intl.NumberFormat('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
  const shownPrice = () => document.querySelector('[data-testid="price-suggestion-price"]')!.textContent
  const calculated = () => document.querySelector('[data-testid="price-suggestion-calculated"]')!.textContent!.trim()
  const roundButton = () => document.querySelector<HTMLButtonElement>('.price-suggestion-round > button')!
  const type = (label: string, value: string) => {
    const input = [...document.querySelectorAll<HTMLLabelElement>('.price-suggestion-modal label')].find(item => item.textContent?.startsWith(label))!.control as HTMLInputElement
    act(() => { Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value')!.set!.call(input, value); input.dispatchEvent(new Event('input', { bubbles: true })) })
  }
  const suggest = (cost: number) => suggestPrice({ cost, targetRate: 65, basis: 'cost', commissionRate: 21.5, cargo: 100, serviceFee: 13.19, vatRate: 20, vatIncluded: true })!.price

  it('names the psychological price, shows it with 00 kuruş, keeps the calculated one in a line, and Fiyatı Uygula writes it', async () => {
    await open()
    const target = psychologicalPrice(suggest(200))
    expect(roundButton().textContent).toBe(roundLabel(target))
    expect(calculated()).toBe('')
    act(() => roundButton().click())
    expect(shownPrice()).toBe(`${lira.format(target)} ₺`)
    expect(calculated()).toBe(`Hesaplanan: ${lira.format(suggest(200))} ₺`)
    expect(roundButton().textContent).toBe('Yuvarlamayı Kaldır')
    act(() => button('Fiyatı Uygula').click())
    expect(container.querySelector<HTMLInputElement>('input[aria-label="Satış Fiyatı"]')!.value).toBe(String(target))
  })

  it('stays on while an input changes and applies to the new result; taking it off restores the calculated price', async () => {
    await open()
    act(() => roundButton().click())
    type('Maliyet', '300')
    expect(roundButton().textContent).toBe('Yuvarlamayı Kaldır')
    expect(shownPrice()).toBe(`${lira.format(psychologicalPrice(suggest(300)))} ₺`)
    expect(calculated()).toBe(`Hesaplanan: ${lira.format(suggest(300))} ₺`)
    act(() => roundButton().click())
    expect(shownPrice()).toBe(`${lira.format(suggest(300))} ₺`)
    expect(roundButton().textContent).toBe(roundLabel(psychologicalPrice(suggest(300))))
  })

  it('is off (disabled, no Hesaplanan line) when the calculated price already ends in 9,00', async () => {
    let cost = 0
    for (let cents = 10_000; cents < 40_000 && !cost; cents += 1) if (Math.round(suggest(cents / 100) * 100) % 1000 === 900) cost = cents / 100
    expect(cost).toBeGreaterThan(0)
    await open()
    type('Maliyet', String(cost).replace('.', ','))
    expect(shownPrice()).toMatch(/9,00 ₺$/)
    expect(roundButton().disabled).toBe(true)
    expect(calculated()).toBe('')
    act(() => button('Fiyatı Uygula').click())
    expect(container.querySelector<HTMLInputElement>('input[aria-label="Satış Fiyatı"]')!.value).toBe(String(suggest(cost)).replace('.', ','))
  })
})
