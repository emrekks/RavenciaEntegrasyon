// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'
import { EditorPricingSection } from './EditorPricingSection'
import type { EditorContext } from './editor-context'

vi.mock('./PriceSuggestionDialog', () => ({ PriceSuggestionLink: () => null }))
vi.mock('./SizeChartDialog', () => ({ SizeChartButton: () => null }))

;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
let container: HTMLDivElement
let root: Root
beforeEach(() => { container = document.createElement('div'); document.body.appendChild(container) })
afterEach(() => { act(() => root.unmount()); container.remove() })

// The server leaves the unit cost out for READONLY (CostVisibility): a one-variant product's Maliyet field is not shown to it.
const editor = {
  editProductId: 'p1', form: { listPrice: '', salePrice: '', costPrice: '', vatRate: '', vatIncluded: 'INCLUDED', currency: 'TRY', initialStock: '', safetyStock: '' }, variantRows: [{ key: 'a' }], setVariantRows: () => undefined,
  channelPricing: {}, fieldErrors: {}, setFieldErrors: () => undefined, updateField: () => undefined, requiredError: () => '', requiredFieldInvalid: () => false,
  variantStockTotal: 0, marketplacePricingOpen: false, setMarketplacePricingOpen: () => undefined, platformCards: [], sizeChartSizes: [], sizeChartDisabledReason: '',
  showVariantStockTotal: false, updateVariantRow: () => undefined, applySizeChart: () => undefined
} as unknown as EditorContext

async function render(role: string) {
  const client = new QueryClient()
  client.setQueryData(queryKeys.me(), { role })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><EditorPricingSection editor={editor} /></QueryClientProvider>) })
}

describe('EditorPricingSection Maliyet field', () => {
  it('is left out for READONLY, whose grid keeps its other fields', async () => {
    await render('READONLY')
    expect(container.querySelector('.product-cost-field')).toBeNull()
    expect(container.textContent).not.toContain('Maliyet')
    expect(container.textContent).toContain('Liste Fiyatı')
    expect(container.textContent).toContain('Güvenlik Stoğu')
  })

  it.each(['OWNER', 'OPERATIONS'])('is shown to %s', async role => {
    await render(role)
    expect(container.querySelector('.product-cost-field')?.textContent).toContain('Maliyet')
  })
})
