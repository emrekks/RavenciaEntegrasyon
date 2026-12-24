import { act } from 'react'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'

const hubApi = vi.hoisted(() => vi.fn())
vi.mock('../../../shared/api', async importOriginal => ({ ...await importOriginal<typeof import('../../../shared/api')>(), hubApi }))
// A new version was released while the window was open: the file that writes the costs is gone from the server.
vi.mock('./quick-edit-cost-write', () => { throw new Error('Failed to fetch dynamically imported module') })

import { cleanup, click, render, type } from '../../../test/render'
import { testProduct, testVariant } from '../../../test/product'
import { ProductQuickEditModal } from './ProductQuickEditModal'

afterEach(cleanup)

const product = testProduct({ id: 'p1', title: 'Gömlek', modelCode: 'M1', activePlatforms: [], totalStock: 3, variants: [testVariant({
  id: 'v1', sku: 'SKU-v1', modelCode: 'M1', optionSignature: 'Renk:Bej|Beden:S', options: { Renk: 'Bej', Beden: 'S' }, onHand: 3, available: 3, inventoryVersion: 1, platformStatuses: [], defaultListPrice: 500, defaultSalePrice: 450, version: 4, costPrice: 40
})] })
const trigger = () => document.querySelector<HTMLButtonElement>('button[aria-label^="Düzenlenen Değer"]')!
const option = (label: string) => [...document.querySelectorAll<HTMLElement>('[role="option"]')].find(item => item.textContent?.startsWith(label))!
const button = (root: ParentNode, label: string) => [...root.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent === label)!

// 39-3: the stock was written, the cost and the price were not, and nothing said so.
it('writes nothing and says so when the cost cannot be written, and keeps the drafts', async () => {
  render(<QueryClientProvider client={new QueryClient()}><MemoryRouter><ProductQuickEditModal products={[product]} connections={[]} onChanged={async () => undefined} onClose={() => undefined} /></MemoryRouter></QueryClientProvider>)
  const stock = document.querySelector<HTMLInputElement>('input[aria-label="SKU-v1 stok"]')!
  type(stock, '9')
  click(trigger()); click(option('Maliyet'))
  type(document.querySelector<HTMLInputElement>('input[aria-label="SKU-v1 maliyet"]')!, '55')
  await vi.waitFor(() => expect(button(document, 'Kaydet')).toBeTruthy())
  click(button(document, 'Kaydet'))
  await act(async () => { button(document.querySelector('[role="alertdialog"]')!, 'Kaydet').click() })
  await vi.waitFor(() => expect(document.querySelector('.rr-m-foot')!.textContent).toContain('Hiçbir şey kaydedilmedi. Sayfayı yenileyip yeniden yazın.'))
  expect(hubApi).not.toHaveBeenCalled()
  expect(document.querySelector<HTMLInputElement>('input[aria-label="SKU-v1 maliyet"]')!.value).toBe('55,00')
})
