import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { vatRateOptions } from './InvoiceVatRateConflicts'
import type { VatRateChoice } from './invoice-vat-conflict'

// Owner, 26 Dec 2026: the marketplace's VAT rate is not the panel's: "Dursun, bana sor".
type Target = { orderId: string; packageId: string; providerConnectionId: string; vatRateChoices?: VatRateChoice[] }
const server = vi.hoisted(() => ({ previews: [] as Target[][], confirms: [] as Array<{ items: Array<Target & { previewDigest: string }> }>, takes: true, hold: null as Promise<void> | null }))
const line = { orderLineId: 'line-1', description: 'Örnek Bluz', sku: 'BLZ-1', reportedRate: 20, storedRate: 20, cardRate: 10 }

function previewOf(target: Target) {
  const asks = target.orderId === 'order-vat'
  const chosenRate = (server.takes ? target.vatRateChoices?.[0]?.vatRate : undefined) ?? null
  const open = asks && chosenRate === null
  return {
    orderId: target.orderId, packageId: target.packageId, providerConnectionId: target.providerConnectionId, orderNumber: target.orderId.replace('order-', 'TY-').toUpperCase(),
    platformCode: 'TRENDYOL', platformName: 'Trendyol', environment: 'PRODUCTION', customerType: 'Bireysel', customerName: 'Test Alıcı', taxIdentityNumber: '11111111111',
    invoiceAddressJson: '{}', invoiceType: 'EARSIVFATURA', currency: 'TRY', taxExclusiveTotal: 100, discountTotal: 0, taxTotal: 20, payableTotal: 120, lines: [],
    canConfirm: !open, blockedReason: open ? 'Fatura, sen KDV oranını seçene kadar bekler.' : null, previewDigest: `digest-${target.orderId}-${chosenRate}`,
    existingInvoiceId: null, existingInvoiceStatus: null, nextAction: 'CREATE_AND_SUBMIT', includeInternetSalesInfo: false,
    vatRateConflicts: asks ? [{ ...line, chosenRate }] : null
  }
}

vi.mock('../../shared/api', () => ({
  hubPoll: vi.fn(),
  hubApi: vi.fn(async (path: string, init?: { body?: string }) => {
    const body = JSON.parse(init?.body ?? '{}') as { items: Array<Target & { previewDigest: string }> }
    if (path === '/invoice-workspace/confirm') {
      server.confirms.push(body)
      return { items: body.items.map(item => ({ packageId: item.packageId, invoiceId: null, jobId: 'job', status: 'QUEUED', action: 'CREATE_AND_SUBMIT', message: 'Sırada.' })) }
    }
    server.previews.push(body.items)
    if (server.hold) await server.hold
    return body.items.map(previewOf)
  })
}))

import { InvoiceWorkspacePreviewModal } from './InvoiceWorkspacePreviewModal'
import { settleWhileBusy } from '../../test/render'

let client: QueryClient
let container: HTMLDivElement
let root: Root
const settle = () => settleWhileBusy(client, 1, 20)

async function open(orderIds: string[]) {
  client = new QueryClient()
  client.setQueryData(['me'], { id: 'user-1', email: 'u@example.invalid', displayName: 'U', role: 'OWNER', state: 'ACTIVE', tenantId: 'tenant-1' })
  const targets = orderIds.map(orderId => ({ orderId, packageId: `pkg-${orderId}`, providerConnectionId: 'provider-1' }))
  await act(async () => { root.render(<QueryClientProvider client={client}><InvoiceWorkspacePreviewModal targets={targets} onClose={() => {}} onComplete={() => {}} onNotice={() => {}} /></QueryClientProvider>) })
  await settle()
}
const radios = () => Array.from(document.body.querySelectorAll<HTMLInputElement>('input[type="radio"]'))
const confirmButton = () => Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent?.startsWith('Onayla ve Faturayı Kes'))!
const pick = async (rate: number) => { await act(async () => { radios().find(item => item.value === String(rate))!.click() }) }
const choice = (vatRate: number): VatRateChoice => ({ orderLineId: 'line-1', vatRate, reportedRate: 20, storedRate: 20, cardRate: 10 })

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  Object.assign(server, { previews: [], confirms: [], takes: true, hold: null })
  container = document.createElement('div')
  document.body.appendChild(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

describe('KDV Oranı Uyuşmuyor', () => {
  it('offers one option per rate and names the stored rate only when no other source has it', () => {
    const of = (reportedRate: number, storedRate: number, cardRate: number | null) => vatRateOptions({ ...line, reportedRate, storedRate, cardRate, chosenRate: null }).map(option => `${option.source}: ${option.rate}`)
    expect(of(20, 20, 10)).toEqual(['Pazaryerinin Bildirdiği: 20', 'Ürün Kartındaki: 10'])
    expect(of(20, 10, 10)).toEqual(['Pazaryerinin Bildirdiği: 20', 'Ürün Kartındaki: 10'])
    expect(of(20, 0, 10)).toEqual(['Pazaryerinin Bildirdiği: 20', 'Ürün Kartındaki: 10', 'Siparişte Kayıtlı: 0'])
    expect(of(10, 0, 10)).toEqual(['Pazaryerinin Bildirdiği ve Ürün Kartındaki: 10', 'Siparişte Kayıtlı: 0'])
    expect(of(10, 0, null)).toEqual(['Pazaryerinin Bildirdiği: 10', 'Siparişte Kayıtlı: 0'])
  })

  it('picks nothing itself, keeps the approval closed until a pick, and sends the pick with the approval', async () => {
    await open(['order-vat'])
    expect(server.previews[0]).toEqual([{ orderId: 'order-vat', packageId: 'pkg-order-vat', providerConnectionId: 'provider-1' }])
    expect(document.body.querySelector('[role="radiogroup"]')?.getAttribute('aria-label')).toBe('Örnek Bluz için KDV Oranı')
    expect(radios().map(item => [item.closest('label')?.textContent, item.checked])).toEqual([['Pazaryerinin Bildirdiği: %20', false], ['Ürün Kartındaki: %10', false]])
    expect(document.body.textContent).toContain('Fatura, sen KDV oranını seçene kadar bekler.')
    expect(confirmButton().disabled).toBe(true)

    let release = () => {}
    server.hold = new Promise(resolve => { release = resolve })
    await pick(10)
    // The rows stay while the preview is worked out again, the approval closed.
    expect(radios().map(item => item.checked)).toEqual([false, true])
    expect(confirmButton().disabled).toBe(true)
    await act(async () => { release() })
    await settle()
    expect(server.previews.at(-1)?.[0].vatRateChoices).toEqual([choice(10)])
    expect(radios().map(item => item.checked)).toEqual([false, true])
    expect(confirmButton().disabled).toBe(false)

    server.hold = null
    await pick(20)
    await settle()
    expect(server.previews.at(-1)?.[0].vatRateChoices).toEqual([choice(20)])
    await act(async () => { confirmButton().click() })
    await settle()
    expect(server.confirms).toEqual([{ items: [{ orderId: 'order-vat', packageId: 'pkg-order-vat', providerConnectionId: 'provider-1', previewDigest: 'digest-order-vat-20', vatRateChoices: [choice(20)] }], includeInternetSalesInfo: false }])
  })

  it('shows no pick the server did not take', async () => {
    server.takes = false
    await open(['order-vat'])
    await pick(10)
    await settle()
    expect(radios().map(item => item.checked)).toEqual([false, false])
    expect(confirmButton().disabled).toBe(true)
  })

  it('in a selection leaves only the order without a pick out', async () => {
    await open(['order-vat', 'order-ok'])
    expect(confirmButton().textContent).toBe('Onayla ve Faturayı Kes')
    await act(async () => { confirmButton().click() })
    await settle()
    expect(server.confirms[0].items).toEqual([{ orderId: 'order-ok', packageId: 'pkg-order-ok', providerConnectionId: 'provider-1', previewDigest: 'digest-order-ok-null' }])
  })
})
