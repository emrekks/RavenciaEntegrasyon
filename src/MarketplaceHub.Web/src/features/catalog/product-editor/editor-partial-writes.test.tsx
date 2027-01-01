import { act, type ReactNode } from 'react'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

const hubApi = vi.hoisted(() => vi.fn())
vi.mock('../../../shared/api', async importOriginal => ({ ...await importOriginal<typeof import('../../../shared/api')>(), hubApi }))

import { cleanup, render } from '../../../test/render'
import { useChannelPricing } from './use-channel-pricing'
import { useVariantMediaAutoSave } from './use-variant-media-autosave'

// Writes of the editor outside Kaydet that stop half way: what was written is the editor's own change, said and taken over.
const latest = { id: 'p1', version: 9 }
const showFeedback = vi.fn()
const adoptOwnProductWrite = vi.fn()
const shared = { editProductId: 'p1', showFeedback, adoptOwnProductWrite, client: { invalidateQueries: vi.fn(async () => undefined) }, productToEdit: { data: { id: 'p1', title: 'Elbise', version: 7, variants: [] }, refetch: vi.fn(async () => ({ data: latest })) } }
const refuseSecond = () => { let calls = 0; hubApi.mockImplementation(async () => { if (++calls === 2) throw new Error('Sunucu yanıt vermedi.'); return { id: 'o', version: 2 } }) }

beforeEach(() => { vi.clearAllMocks(); refuseSecond() })
afterEach(cleanup)

// L41-7
it('says how many marketplace prices were written before one was refused, and takes them as its own', async () => {
  const platform = { platform: 'Trendyol', platformCode: 'TRENDYOL', isLinked: true, connectionId: 'ty', vatRate: 20, offerVersion: 1 }
  const rows = ['v1', 'v2', 'v3'].map(key => ({ key, sku: key, listPrice: 100, salePrice: 90, platformStatuses: [{ ...platform, offerId: `o-${key}` }] }))
  let save: () => Promise<void>
  function Probe(): ReactNode {
    const pricing = useChannelPricing({ ...shared, form: {}, variantRows: rows, setVariantRows: vi.fn(), setNotice: vi.fn(), variantPlatformPricing: { rowKey: 'v1' }, setVariantPlatformPricing: vi.fn(), setVariantPlatformPricingSaving: vi.fn(), variantPricingPlatforms: [] } as never)
    save = () => pricing.saveVariantPlatformPricingMatrix(Object.fromEntries(rows.map(row => [`${row.key}:TRENDYOL:ty`, { listPrice: 120, salePrice: 110 }])))
    return null
  }
  render(<Probe />)
  await act(() => save())
  expect(showFeedback).toHaveBeenLastCalledWith('Platform Fiyatları Kısmen Kaydedildi', 'Sunucu yanıt vermedi. 1 fiyat kaydedildi, kalan 2 fiyat kaydedilmedi.', 'error')
  expect(adoptOwnProductWrite.mock.calls).toEqual([[latest, ['ty']]])
})

// L41-8
it('stands on the version its written pictures left when a later one is refused, so Kaydet retries the rest', async () => {
  const rows = ['v1', 'v2'].map(key => ({ key, optionSignature: key, mediaRefs: [`url|https://cdn.example/${key}.jpg`] }))
  const saved = { current: { v1: [], v2: [] } as Record<string, string[]> }
  const adjustBaseline = vi.fn()
  const inFlight = { current: false }
  function Probe({ tick }: { tick: number }): ReactNode {
    useVariantMediaAutoSave({ ...shared, submitting: false, mediaAutoSaveTick: tick, setMediaAutoSaveTick: vi.fn(), variantRows: rows, chartKey: null, requestBaseline: vi.fn(), adjustBaseline, initialEditVariantMediaRefs: saved, mediaAssignmentFormWasClean: { current: true }, mediaAutoSave: { current: null }, mediaAutoSaveInFlight: inFlight, editorDirty: true } as never)
    return null
  }
  render(<Probe tick={1} />)
  await vi.waitFor(() => expect(showFeedback).toHaveBeenCalled())
  expect(showFeedback.mock.calls[0][0]).toBe('Görsel Ataması Kaydedilemedi')
  expect(saved.current).toEqual({ v1: rows[0].mediaRefs, v2: [] })
  expect(adjustBaseline).toHaveBeenCalledTimes(1)
  expect(adoptOwnProductWrite.mock.calls).toEqual([[latest]])
  expect(inFlight.current).toBe(false)
})
