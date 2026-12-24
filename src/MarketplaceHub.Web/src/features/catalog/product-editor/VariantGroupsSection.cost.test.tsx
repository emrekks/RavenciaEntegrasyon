// @vitest-environment jsdom
import { act, createRef } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'
import { VariantGroupsSection } from './VariantGroupsSection'
import type { EditorContext } from './editor-context'

;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
let container: HTMLDivElement
let root: Root
beforeEach(() => { container = document.createElement('div'); document.body.appendChild(container) })
afterEach(() => { act(() => root.unmount()); container.remove() })

// The server leaves the unit cost out for READONLY (CostVisibility): the variant table has no Maliyet column for it. The
// cell is a hidden placeholder, so the other cells keep their child positions, and `is-cost-hidden` takes the track away.
const row = { key: 'a', optionSignature: 'Beden: S', options: { Beden: 'S' }, sku: 'SKU-A', barcode: '', stock: 3, salePrice: 100, listPrice: 120, costPrice: 40 }
const editor = {
  editProductId: 'p1', removedVariantRows: [], variantRows: [row], draggedVariantKey: null, dragOverVariantKey: null, barcodeSkuMenuOpen: false, barcodePasteMenuOpen: false, variantMobileGroup: 'stock',
  barcodePasteActionRef: createRef(), barcodeSkuActionRef: createRef(), variantBulkEdit: null, chartKey: '', fieldErrors: {}, variantCodeIssues: new Map(), variantCodeDuplicateRows: new Map(),
  heldVariantCodes: {}, variantCodeIssueSummary: null, trendyolMixedColours: [], variantPricingPlatforms: [], outgoingByRow: new Map(), sharedGalleryRows: new Map(), rowOptionEntries: () => [],
  barcodeRowCount: 0, emptySkuBarcodeRowCount: 0, emptyBarcodeRowCount: 0, editingDraftProduct: false, draftCodeSaveBlock: false
} as unknown as EditorContext

async function render(role: string) {
  const client = new QueryClient()
  client.setQueryData(queryKeys.me(), { role })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><VariantGroupsSection editor={editor} /></QueryClientProvider>) })
}

const shown = (element: Element) => !element.hasAttribute('hidden')
const headTitles = () => Array.from(container.querySelectorAll('.variant-table-head > *')).filter(shown).map(item => item.textContent)
const tabs = () => Array.from(container.querySelectorAll('.variant-mobile-groups button')).map(item => item.textContent)

describe('VariantGroupsSection Maliyet column', () => {
  it('is left out for READONLY: no header, no input, no bulk button, the tab says Stok, the table drops its track', async () => {
    await render('READONLY')
    expect(headTitles()).not.toContain('Maliyet')
    expect(headTitles().filter(Boolean)).toEqual(['#', 'Seçenek', 'Barkod', 'Stok Kodu', 'Stok', 'Fiyat', 'Liste Fiyatı', 'İşlem'])
    expect(container.querySelector('input[aria-label="Beden: S maliyeti"]')).toBeNull()
    expect(container.querySelector('button[aria-label="Maliyet için toplu değişiklik aç"]')).toBeNull()
    expect(container.querySelector('.variant-table-editor')?.classList.contains('is-cost-hidden')).toBe(true)
    expect(tabs()).toEqual(['Kodlar', 'Stok', 'Fiyat', 'İşlemler'])
    // Both rows keep nine children: the other cells stay on their positions.
    expect(container.querySelector('.variant-table-head')?.children).toHaveLength(9)
    expect(container.querySelector('.variant-table-row')?.children).toHaveLength(9)
    expect(Array.from(container.querySelectorAll('.variant-table-row > *')).filter(item => !shown(item))).toHaveLength(1)
    expect(container.querySelector('.variant-quick-edit-button')?.getAttribute('title')).not.toContain('maliyet')
  })

  it.each(['OWNER', 'OPERATIONS'])('is shown to %s as before', async role => {
    await render(role)
    expect(headTitles()).toContain('Maliyet')
    expect(container.querySelector<HTMLInputElement>('input[aria-label="Beden: S maliyeti"]')).not.toBeNull()
    expect(container.querySelector('button[aria-label="Maliyet için toplu değişiklik aç"]')).not.toBeNull()
    expect(container.querySelector('.variant-table-editor')?.classList.contains('is-cost-hidden')).toBe(false)
    expect(tabs()).toEqual(['Kodlar', 'Stok / Maliyet', 'Fiyat', 'İşlemler'])
    expect(Array.from(container.querySelectorAll('.variant-table-row > *')).filter(item => !shown(item))).toHaveLength(0)
  })
})
