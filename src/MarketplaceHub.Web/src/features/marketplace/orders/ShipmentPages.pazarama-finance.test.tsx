import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { expect, it, vi } from 'vitest'
import { until } from '../../../test/render'

// L83-1: Pazarama's totalAmountKDV is the commission invoice's total with VAT (commission and fee), not the VAT.
vi.mock('../../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../../shared/api')>(),
  hubApi: vi.fn(async () => ({ readAt: '2026-05-01T00:00:00Z', transactions: [], commissionInvoices: [{ orderNumber: '1000000101', invoiceNumber: 'E052026000000001', invoiceDate: null, vatAmount: -180.9, operationStatus: 'Satış' }] }))
}))

import { PazaramaFinancePanel } from './ShipmentPages'

it('names the commission invoice amount as its total, not as VAT', async () => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  const host = document.createElement('div')
  const root = createRoot(host)
  act(() => root.render(<QueryClientProvider client={new QueryClient()}><PazaramaFinancePanel orderId="o1" /></QueryClientProvider>))
  act(() => [...host.querySelectorAll('button')].find(button => button.textContent === 'Finans Bilgisini Getir')!.click())
  await until(() => host.textContent!.includes('E052026000000001'), 'the invoice')
  expect(host.textContent).toContain('Toplam -')
  expect(host.textContent).not.toContain('KDV')
  act(() => root.unmount())
})
