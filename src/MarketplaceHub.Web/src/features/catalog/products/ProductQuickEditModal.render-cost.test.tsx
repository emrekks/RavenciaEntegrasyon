import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return { ...original, hubApi: vi.fn(async (path: string) => { throw new Error(`Test API fixture does not handle ${path}`) }) }
})
vi.mock('../shared', async importOriginal => {
  const original = await importOriginal<typeof import('../shared')>()
  return { ...original, variantColorKey: vi.fn(original.variantColorKey), compareVariantOptionSignatures: vi.fn(original.compareVariantOptionSignatures) }
})

import { compareVariantOptionSignatures, variantColorKey } from '../shared'
import { ProductQuickEditModal } from './ProductQuickEditModal'
import { testProduct, testVariant } from '../../../test/product'

// 8 colours × 3 sizes, as the owner's window (30 Nov 2026).
const colors = ['Bej', 'Bordo', 'Gri', 'Lacivert', 'Mürdüm', 'Siyah', 'Tarçın', 'Zümrüt']
const sizes = ['L', 'XL', '2XL']
const product = testProduct({
  id: 'p1', title: 'Gömlek', modelCode: 'M1', totalStock: 72, activePlatforms: [],
  variants: colors.flatMap(color => sizes.map(size => testVariant({
    id: `${color}-${size}`,
    sku: `SKU-${color}-${size}`,
    modelCode: 'M1',
    optionSignature: `Renk: ${color} | Beden: ${size} | Boy: Regular | Cinsiyet: Kadın`,
    onHand: 3,
    available: 3,
    inventoryVersion: 1,
    currency: 'TRY',
    options: { Renk: color, Beden: size }
  })))
})

let container: HTMLDivElement
let root: Root
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  container = document.createElement('div')
  document.body.append(container)
})
afterEach(async () => {
  await act(async () => { root.unmount() })
  container.remove()
})

// A tick or a keystroke re-renders the whole window; the variants' option signatures (sorting, colour groups, labels) must
// be read once per product list, not again on every render, or the window lags on a large colour × size matrix.
it('reads the variants once, not on every tick or keystroke', async () => {
  const products = [product]
  root = createRoot(container)
  await act(async () => {
    root.render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><ProductQuickEditModal mode="stock" products={products} connections={[]} onClose={() => undefined} /></MemoryRouter></QueryClientProvider>)
  })
  expect(document.body.querySelectorAll('input[data-mr]')).toHaveLength(24)
  vi.mocked(variantColorKey).mockClear(); vi.mocked(compareVariantOptionSignatures).mockClear()

  await act(async () => { document.body.querySelector<HTMLInputElement>('input[aria-label="Gri rengindeki tüm varyantları seç"]')!.click() })
  await act(async () => { document.body.querySelector<HTMLInputElement>('input[aria-label="XL bedenindeki tüm varyantları seç"]')!.click() })
  const input = document.body.querySelector<HTMLInputElement>('input[aria-label="SKU-Gri-XL stok"]')!
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, '7')
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })

  expect(input.value).toBe('7')
  // A colour and a size ticked together: the one variant where they meet.
  expect(document.body.querySelectorAll('.rr-cr-pair.rr-on')).toHaveLength(1)
  expect(variantColorKey).not.toHaveBeenCalled()
  expect(compareVariantOptionSignatures).not.toHaveBeenCalled()
})
