import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, click, render, waitFor } from '../../test/render'

// A value picked by searching stayed out of sight once the search was emptied: the list shows 24 values only.
vi.mock('../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../shared/api')>()
  const values = Array.from({ length: 60 }, (_, index) => ({ externalId: String(index), name: 'Ülke ' + (100 + index), isActive: true }))
  return { ...original, hubApi: vi.fn(async (path: string) => path.includes('/values') ? { items: values } : []) }
})

import { AttributeDefaultsPanel } from './AttributeDefaultsPanel'

afterEach(cleanup)

const rows = () => [...document.querySelectorAll<HTMLButtonElement>('.attribute-defaults-values [role="option"]')]
const button = (text: string) => [...document.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent === text)!
function type(value: string) {
  const field = document.querySelector<HTMLInputElement>('input[type="search"]')!
  act(() => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(field, value)
    field.dispatchEvent(new Event('input', { bubbles: true }))
  })
}

describe('AttributeDefaultsPanel value list', () => {
  it('keeps the chosen value listed, first, after the search that found it is emptied', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const attributes = [{ externalId: '7', name: 'Menşei', isActive: true, isRequired: true, allowsCustomValue: false }] as never
    render(<QueryClientProvider client={client}>
      <AttributeDefaultsPanel connectionId="c1" categoryScope="900" platformLabel="Trendyol" expanded remoteAttributes={attributes} onNotice={() => undefined} />
    </QueryClientProvider>)
    await waitFor(() => document.querySelector('[aria-label="Özellik"], [aria-label^="Özellik"]'))
    click(document.querySelector<HTMLElement>('[aria-label^="Özellik"]')!)
    click([...document.querySelectorAll<HTMLElement>('[role="option"]')].find(item => item.textContent?.startsWith('Menşei'))!)
    await waitFor(() => document.querySelector('.attribute-defaults-values'))
    type('Ülke 150')
    click(button('Ülke 150'))
    type('')
    expect(rows()).toHaveLength(25)
    expect(rows()[0].textContent).toBe('Ülke 150')
    expect(rows()[0].getAttribute('aria-selected')).toBe('true')
  })
})
