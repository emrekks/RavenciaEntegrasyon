import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render, type, waitFor } from '../../../../test/render'

const state = vi.hoisted(() => ({ keys: [] as string[], answers: [] as Array<{ status: number; code: string } | 'lost'> }))

vi.mock('../../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../../shared/api')>()
  return {
    ...original,
    hubApi: vi.fn(async (path: string, init?: RequestInit) => {
      if (path.startsWith('/orders/')) return { id: 'o1', packages: [{ status: 'NEW' }] }
      state.keys.push((init!.headers as Record<string, string>)['Idempotency-Key'])
      const answer = state.answers.shift()!
      if (answer === 'lost') throw new TypeError('Failed to fetch')
      throw new original.ApiRequestError('Reddedildi.', answer.status, answer.code)
    })
  }
})

import type { Order } from '../../shared'
import { InvoiceUploadModal } from './OrderInvoiceModals'

afterEach(cleanup)

// The server stores a refusal under its key and replays it for a day: the next press needs a new key. While the outcome is
// open (a lost answer, a server error) the key stays.
describe('Fatura Yükle request key', () => {
  it('is renewed after a refusal only', async () => {
    state.answers = ['lost', { status: 500, code: 'UNEXPECTED' }, { status: 409, code: 'INVOICE_PACKAGE_REQUIRED' }, 'lost']
    const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
    const feedback = vi.fn()
    render(<QueryClientProvider client={client}><InvoiceUploadModal item={{ id: 'o1', orderNumber: '1', platformCode: 'TRENDYOL' } as unknown as Order} onClose={() => undefined} onFeedback={feedback} /></QueryClientProvider>)
    type(await waitFor(() => document.querySelector<HTMLInputElement>('input[type="url"]')), 'https://example.com/a.pdf')
    const save = () => byText<HTMLButtonElement>(document.body, 'button', 'Belgeyi Kaydet')
    await waitFor(() => !save().disabled)
    for (let press = 1; press <= 4; press += 1) {
      click(save())
      await waitFor(() => feedback.mock.calls.length === press && !save().disabled)
    }
    const [lost, serverError, refused, next] = state.keys
    expect(serverError).toBe(lost)
    expect(refused).toBe(lost)
    expect(next).not.toBe(refused)
  })
})
