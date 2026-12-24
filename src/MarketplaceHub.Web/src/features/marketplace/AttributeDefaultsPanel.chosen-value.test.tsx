import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render, type, waitFor } from '../../test/render'

// L47-7: clearing the search hid the chosen value (the list shows the first 24) while Kaydet still sent it.
vi.mock('../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../shared/api')>()
  return { ...original, hubApi: vi.fn(async (path: string) => path.includes('/values?') ? { items: Array.from({ length: 40 }, (_, index) => ({ externalId: String(index), name: `Değer ${index}`, isActive: true })) } : []) }
})

import { AttributeDefaultsPanel } from './AttributeDefaultsPanel'

afterEach(cleanup)

it('keeps the chosen value in sight when the search is cleared or finds others', async () => {
  const attributes = [{ externalId: '7', name: 'Menşei', isActive: true, isRequired: true, allowsCustomValue: false }]
  const panel = <AttributeDefaultsPanel connectionId="c1" categoryScope="900" platformLabel="Trendyol" expanded remoteAttributes={attributes} onNotice={() => undefined} />
  render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>{panel}</QueryClientProvider>)
  click(await waitFor(() => document.querySelector<HTMLElement>('[aria-label^="Özellik:"]')))
  click(await waitFor(() => byText(document.body, '[role=option]', 'Menşei')))
  const search = await waitFor(() => document.querySelector<HTMLInputElement>('.attribute-defaults-form input'))
  const values = () => [...document.querySelectorAll('.attribute-defaults-values [role=option]')]
  await waitFor(() => values().length === 24)
  type(search, 'Değer 39')
  click(byText(document.body, '.attribute-defaults-values [role=option]', 'Değer 39'))
  type(search, '')
  expect(values().map(item => item.textContent)).toHaveLength(25)
  expect(document.querySelector('.attribute-defaults-values [aria-selected=true]')?.textContent).toBe('Değer 39')
  type(search, 'yok böyle')
  expect(values().map(item => item.textContent)).toEqual(['Değer 39'])
  expect(document.querySelector('.attribute-defaults-values')?.textContent).toContain('Aramayla eşleşen değer yok.')
})
