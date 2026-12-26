import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { entry, readinessOf } from '../../../../test/publish-gaps'
import { cleanup, render } from '../../../../test/render'
import type { PublicationGap } from '../../publication-server-readiness'
import type { BulkProductReadiness } from '../bulk-publish-readiness'
import type { BulkReadiness } from '../use-bulk-readiness'
import PublishGapsTab from './PublishGapsTab'

const stores = [{ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol' }, { id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada' }] as never
const refusal = (changes: Partial<PublicationGap>): PublicationGap => ({
  code: 'PRODUCT_DESCRIPTION_INVALID', severity: 'BLOCK', scope: 'PRODUCT', field: 'description', title: 'Açıklama', message: 'Açıklama 30.000 karakterden uzun.', fix: 'PRODUCT_FIELD',
  brandId: null, categoryId: null, externalAttributeId: null, attributeName: null, localValueId: null, valueName: null, variantSku: null, variantId: null, ...changes
})
const empty = { field: 'description', label: 'Açıklama', problem: 'empty' as const, detail: 'Açıklama zorunludur.' }

const recheckProducts = vi.fn(async () => undefined)
afterEach(() => cleanup())
function show(byStore: Record<string, BulkProductReadiness[]>, filter = '') {
  const byConnection = readinessOf(byStore)
  const readiness = { byConnection, done: true, checked: 1, total: 1, rechecking: new Set(), recheck: vi.fn(), recheckStore: vi.fn(), recheckProducts } as unknown as BulkReadiness
  render(<QueryClientProvider client={new QueryClient()}><PublishGapsTab active readiness={readiness} connections={stores} products={[]} filter={filter} onFilter={vi.fn()} onSummary={vi.fn()} onBack={vi.fn()} /></QueryClientProvider>)
}
const side = () => [...document.querySelectorAll('.pg-side-item')].map(item => item.getAttribute('aria-label'))
const main = () => document.querySelector('.pg-main')!.textContent

describe('a product that could not be read', () => {
  const unread = entry('x', 'X', { unread: 'Ürün okunamadı.' })

  it('is unknown on every store: not "Hazır", and not "eksik" on the products', () => {
    show({ ty: [entry('a1', 'A'), unread], hb: [entry('a1', 'A'), unread] }, 'hb')
    expect(side()).toEqual(['Trendyol: Okunamayan kayıt var', 'Hepsiburada: Okunamayan kayıt var', 'Ürün Bilgileri: 1 kayıt okunamadı'])
    expect(main()).not.toContain('Hepsiburada hazır')
    expect(main()).toContain('Bazı kayıtlar okunamadı')
    act(() => document.querySelector<HTMLButtonElement>('.pg-icon-button')!.click())
    expect(recheckProducts).toHaveBeenCalledWith(['x'])
  })

  it('is told apart from the products that lack something, and leaves a store it is live on alone', () => {
    show({ ty: [entry('a1', 'A', { productGaps: [empty] }), entry('x', 'X', { skipped: true })], hb: [entry('a1', 'A', { productGaps: [empty] }), unread] })
    expect(side()).toEqual(['Trendyol: 1 adım kaldı', 'Hepsiburada: 1 adım kaldı', 'Ürün Bilgileri: 1 eksik, 1 okunamadı'])
    cleanup()
    show({ ty: [entry('x', 'X', { skipped: true })], hb: [unread] })
    expect(side()[0]).toBe('Trendyol: Hazır')
  })
})

describe('a field one model leaves empty and the send refuses on another', () => {
  const a = entry('a1', 'A', { productGaps: [empty] })
  const b = entry('b1', 'B', { serverGaps: [refusal({})] })

  it.each([['the empty one first', [a, b]], ['the refused one first', [b, a]]])('keeps each model’s own reason: %s', (_, entries) => {
    show({ ty: entries }, 'products')
    const state = (code: string) => document.querySelector(`.pg-prow[aria-label="${code}"] .pg-state`)!.textContent
    expect([state('A'), state('B')]).toEqual(['Açıklama boş', 'Açıklama 30.000 karakterden uzun.'])
    // One model's sentence is not the step's.
    expect(document.querySelector('.pg-step-title')!.textContent).not.toContain('30.000')
  })
})

it('a refusal about a product’s own listing names the product and does not send to Entegrasyonlar', () => {
  const split = refusal({ code: 'PRODUCT_APPROVAL_CONTENT_SPLIT', field: 'listingProfile', title: 'Yayın Kaydı', message: 'Trendyol varyantları birden fazla içerik kimliğine ayırdı.', fix: 'NONE' })
  const closed = refusal({ code: 'LISTING_PROFILE_DISABLED', field: 'listingProfile', title: 'Yayın Kaydı', message: 'Bu mağazadaki yayın kaydı devre dışı.', fix: 'NONE' })
  show({ ty: [entry('a1', 'MZ01', { serverGaps: [split] }), entry('b1', 'MZ02', { serverGaps: [closed] })] })
  const rows = [...document.querySelectorAll('.pg-blocked')].map(row => row.textContent)
  expect(rows).toHaveLength(2)
  expect(rows[0]).toContain('MZ01')
  expect(rows[1]).toContain('MZ02')
  expect(main()).not.toContain('Entegrasyonları Aç')
  expect(main()).not.toContain('Bağlantı ve Kontrol')
})
