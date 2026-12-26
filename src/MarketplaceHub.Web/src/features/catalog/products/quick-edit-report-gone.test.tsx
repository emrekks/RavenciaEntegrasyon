import { act } from 'react'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

const hubApi = vi.hoisted(() => vi.fn())
vi.mock('../../../shared/api', async importOriginal => ({ ...await importOriginal<typeof import('../../../shared/api')>(), hubApi }))
// A new version was released while the window was open: the file that words the bell's entry is gone from the server. Vite announces the
// failed download before the import rejects.
vi.mock('./quick-edit-report', () => { window.dispatchEvent(new Event('vite:preloadError', { cancelable: true })); throw new Error('Failed to fetch dynamically imported module') })
const readServerEntry = vi.hoisted(() => vi.fn(async () => null))
vi.mock('../../../shared/new-build', async importOriginal => ({ ...await importOriginal<typeof import('../../../shared/new-build')>(), readServerEntry }))

import { cleanup, click, render, type } from '../../../test/render'
import { testProduct, testVariant } from '../../../test/product'
import { listenForPreloadErrors } from '../../../shared/lazy-page'
import { ProductQuickEditModal } from './ProductQuickEditModal'
import { loadSaveReport } from './quick-edit-loaders'

let stop = () => {}
beforeEach(() => { hubApi.mockReset().mockImplementation(async () => ({ rows: [{ variantId: 'v1', stock: { id: 'v1', status: 200, version: 2 } }] })) })
afterEach(() => { stop(); cleanup() })
const button = (root: ParentNode, label: string) => [...root.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent === label)!

it('says the save was written when the text of its bell entry cannot be downloaded', async () => {
  const product = testProduct({ id: 'p1', title: 'Gömlek', modelCode: 'M1', activePlatforms: [], totalStock: 3, variants: [testVariant({
    id: 'v1', sku: 'SKU-v1', modelCode: 'M1', optionSignature: 'Renk:Bej|Beden:S', options: { Renk: 'Bej', Beden: 'S' }, onHand: 3, available: 3, inventoryVersion: 1, platformStatuses: [], version: 4
  })] })
  const results = vi.fn()
  render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><ProductQuickEditModal products={[product]} connections={[]} onChanged={async () => undefined} onClose={() => undefined} onResult={results} /></MemoryRouter></QueryClientProvider>)
  type(document.querySelector<HTMLInputElement>('input[aria-label="SKU-v1 stok"]')!, '9')
  await vi.waitFor(() => expect(button(document, 'Kaydet')).toBeTruthy())
  click(button(document, 'Kaydet'))
  await act(async () => { button(document.querySelector('[role="alertdialog"]')!, 'Kaydet').click() })
  await vi.waitFor(() => expect(results).toHaveBeenCalledWith('Stok Kaydedildi', '1 varyantın stoğu kaydedildi.', 'success', undefined))
})

it('does not reload the page over the result of the save', async () => {
  stop = listenForPreloadErrors()
  readServerEntry.mockClear()
  await expect(loadSaveReport()).resolves.toBeNull()
  expect(readServerEntry).not.toHaveBeenCalled()
})
