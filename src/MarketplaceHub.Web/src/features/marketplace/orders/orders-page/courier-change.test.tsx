import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'
import { byText, cleanup, render } from '../../../../test/render'
import { ApiRequestError } from '../../../../shared/api'

const api = vi.hoisted(() => ({ sent: [] as string[], refuse: new Map<string, Error>() }))
vi.mock('../../../../shared/api', async importOriginal => ({
  ...(await importOriginal<typeof import('../../../../shared/api')>()),
  hubApi: vi.fn(async (path: string) => {
    const id = path.split('/')[2]
    api.sent.push(id)
    const refusal = api.refuse.get(id)
    if (refusal) throw refusal
    return { id, orderId: `o-${id}`, cargoProviderName: 'Aras Kargo' }
  })
}))

import type { Order } from '../../shared'
import { CourierChangeModal } from './OrderShippingModals'

afterEach(() => { cleanup(); api.sent.length = 0; api.refuse.clear(); localStorage.clear() })

const order = (id: string) => ({ id: `o-${id}`, orderNumber: id, platformCode: 'TRENDYOL', derivedStatus: 'NEW', cargoProviderName: null, packages: [{ id, orderId: `o-${id}`, status: 'NEW', statusOccurredAt: '2026-12-20T10:00:00Z', version: 1 }] }) as unknown as Order

// L49-6: after one refusal İşlemi Yap sent every package again, the changed and the still unanswered ones too.
it('sends only the refused packages again', async () => {
  api.refuse.set('p2', new ApiRequestError('Paket kargoda.', 422, 'REFUSED'))
  api.refuse.set('p3', new ApiRequestError('Yanıt kesinleşmedi.', 409, 'EXTERNAL_EFFECT_VERIFYING'))
  const onClose = vi.fn()
  const items = ['p1', 'p2', 'p3'].map(order)
  render(<QueryClientProvider client={new QueryClient()}><CourierChangeModal item={items[0]} items={items} onClose={onClose} onConfirmed={() => undefined} /></QueryClientProvider>)
  const press = () => act(async () => { byText<HTMLButtonElement>(document.body, 'button.rr-primary', 'İşlemi Yap').click() })
  await press()
  expect(api.sent).toEqual(['p1', 'p2', 'p3'])
  expect(document.body.textContent).toContain('1 paket güncellendi. 1 paket güncellenemedi')
  api.sent.length = 0
  api.refuse.delete('p2')
  await press()
  expect(api.sent).toEqual(['p2'])
  // p3 still waits for Trendyol: the window stays and says so instead of closing on the success.
  expect(onClose).not.toHaveBeenCalled()
  expect(document.body.textContent).toContain('1 paket güncellendi. 1 paket Trendyol yanıtını bekliyor')
})

it('closes once the refused package goes through and none waits', async () => {
  api.refuse.set('p2', new ApiRequestError('Paket kargoda.', 422, 'REFUSED'))
  const onClose = vi.fn()
  const items = ['p1', 'p2'].map(order)
  render(<QueryClientProvider client={new QueryClient()}><CourierChangeModal item={items[0]} items={items} onClose={onClose} onConfirmed={() => undefined} /></QueryClientProvider>)
  const press = () => act(async () => { byText<HTMLButtonElement>(document.body, 'button.rr-primary', 'İşlemi Yap').click() })
  await press()
  api.refuse.clear()
  await press()
  expect(onClose).toHaveBeenCalledOnce()
})
