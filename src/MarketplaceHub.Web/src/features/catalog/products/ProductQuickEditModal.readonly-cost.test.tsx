import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return { ...original, hubApi: vi.fn(async (path: string) => { throw new Error(`Test API fixture does not handle ${path}`) }) }
})

import { queryKeys } from '../../../shared/api/query-keys'
import { ProductQuickEditModal } from './ProductQuickEditModal'
import type { QuickEditDraftRow } from './quick-edit-draft'

// The server leaves the unit cost out for READONLY (CostVisibility): the editor window does not offer Maliyet to it.
const row = (key: string, size: string): QuickEditDraftRow => ({ key, optionSignature: `Renk:Bej|Beden:${size}`, options: { Renk: 'Bej', Beden: size }, sku: `SKU-${key}`, barcode: '', stock: 3, salePrice: 100, listPrice: 120, costPrice: null })

let container: HTMLDivElement
let root: Root
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  container = document.createElement('div')
  document.body.append(container)
})
afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

async function valueOptions(role: string) {
  const client = new QueryClient()
  client.setQueryData(queryKeys.me(), { role })
  root = createRoot(container)
  await act(async () => {
    root.render(<QueryClientProvider client={
      client
    }>
      <MemoryRouter><ProductQuickEditModal onClose={() => undefined} draft={{ title: 'Gömlek', modelCode: 'MZ070', rows: [row('b-s', 'S'), row('b-xl', 'XL')], onApply: () => undefined }} /></MemoryRouter>
    </QueryClientProvider>)
  })
  await act(async () => { document.body.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!.click() })
  return Array.from(document.body.querySelectorAll('[role="option"]')).map(item => item.textContent)
}

describe('ProductQuickEditModal Maliyet value in the editor window', () => {
  it('is not offered to READONLY', async () => {
    expect(await valueOptions('READONLY')).toEqual(['Stok', 'Liste Fiyatı', 'Satış Fiyatı'])
  })

  it('is still offered to the working roles', async () => {
    expect(await valueOptions('OPERATIONS')).toEqual(['Stok', 'Maliyet', 'Liste Fiyatı', 'Satış Fiyatı'])
  })
})
