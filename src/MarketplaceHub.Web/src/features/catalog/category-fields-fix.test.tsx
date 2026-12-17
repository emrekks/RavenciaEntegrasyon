import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ApiRequestError } from '../../shared/api'
import { categoryFieldsFixFrom, refusalFixAction, requestCategoryFieldsFix, useCategoryFieldsFixRequests, type CategoryFieldsFixRequest } from './category-fields-fix'
import { operationFeedbackToast } from './operation-feedback-toast'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let root: Root | undefined
afterEach(() => { if (root) act(() => root?.unmount()); root = undefined })

function Card({ connectionId, enabled = true, open }: { connectionId: string; enabled?: boolean; open: (request: CategoryFieldsFixRequest) => void }) {
  useCategoryFieldsFixRequests(connectionId, enabled, open)
  return null
}

// Owner, 17 Dec 2026 (MZ068BT): a publication refused over a marketplace field leads to that field in the category fields window.
describe('category fields fix from a refusal', () => {
  const conflict = new ApiRequestError("Hepsiburada, Tunik kategorisi: 'Kalıp' alanına iki panel özelliği eşli (Kalıp, Kesim). Birini kaldırın.", 409, 'ATTRIBUTE_MAPPING_AMBIGUOUS',
    { externalAttributeId: ['00005OH6'], categoryExternalId: ['12095591'] })

  it('reads the field from a refusal that names it, and nothing from others', () => {
    expect(categoryFieldsFixFrom(conflict, 'hb')).toEqual({ connectionId: 'hb', externalAttributeId: '00005OH6', title: 'Özellik Eşleme Çakışması', detail: conflict.message })
    expect(categoryFieldsFixFrom(new ApiRequestError('Fiyat eksik', 422, 'CHANNEL_OFFER_REQUIRED'), 'hb')).toBeNull()
    expect(categoryFieldsFixFrom(new Error('ağ hatası'), 'hb')).toBeNull()
  })

  it('opens the window of the store the refusal came from, and says when no card took it', () => {
    const hepsiburada = vi.fn()
    const trendyol = vi.fn()
    const host = document.createElement('div')
    root = createRoot(host)
    act(() => root?.render(<><Card connectionId="hb" open={hepsiburada} /><Card connectionId="ty" open={trendyol} /></>))
    const request = categoryFieldsFixFrom(conflict, 'hb')!
    expect(requestCategoryFieldsFix(request)).toBe(true)
    expect(hepsiburada).toHaveBeenCalledWith(request)
    expect(trendyol).not.toHaveBeenCalled()
    expect(requestCategoryFieldsFix({ ...request, connectionId: 'n11' })).toBe(false)
  })

  it('gives the save toast a Düzelt only for a refusal that names a field, and opens the mappings page off the editor', () => {
    const navigate = vi.fn()
    expect(refusalFixAction([{}], navigate)).toEqual({})
    const { action } = refusalFixAction([{}, { fix: categoryFieldsFixFrom(conflict, 'n11')! }], navigate)
    expect(action?.label).toBe('Düzelt')
    action?.run()
    expect(navigate).toHaveBeenCalledWith('/mappings/categories')
  })

  it('passes the toast action through and keeps it off a plain toast', () => {
    const run = vi.fn()
    expect(operationFeedbackToast({ message: 'x', kind: 'error', action: { label: 'Düzelt', run } }).action).toEqual({ label: 'Düzelt', run })
    expect('action' in operationFeedbackToast({ message: 'x', kind: 'error' })).toBe(false)
  })
})
