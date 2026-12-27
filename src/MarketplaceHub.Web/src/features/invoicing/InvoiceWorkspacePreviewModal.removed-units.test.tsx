import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { RemovedUnitChoice, RemovedUnits } from './invoice-removed-units'

// Owner, 27 Dec 2026: a returned or cancelled product stays off the invoice, but the preview asks first.
type Target = { orderId: string; packageId: string; providerConnectionId: string; removedUnitChoices?: RemovedUnitChoice[] }
const server = vi.hoisted(() => ({
  previews: [] as Target[][], confirms: [] as Array<{ items: Array<Target & { previewDigest: string }> }>, rows: [] as RemovedUnits[], fail: null as Error | null, rateless: '',
  answer: { status: 'COMPLETED', runId: 'run-1' as string | null, message: 'Fatura kesildi ve pazaryerine iletildi.' }
}))
const returned: RemovedUnits = { orderLineId: 'line-1', kind: 'RETURNED', description: 'Örnek Bluz', sku: 'BLZ-1', orderedQuantity: 3, cancelledQuantity: 0, returnedQuantity: 1, included: false, canInclude: true, reason: null }
const cancelled: RemovedUnits = { orderLineId: 'line-2', kind: 'CANCELLED', description: 'Örnek Kemer', sku: null, orderedQuantity: 1, cancelledQuantity: 1, returnedQuantity: 0, included: false, canInclude: false, reason: 'İndirimin hangi ürüne ait olduğu bilinmiyor.' }

vi.mock('../../shared/api', () => ({
  hubPoll: vi.fn(),
  hubApi: vi.fn(async (path: string, init?: { body?: string }) => {
    const body = JSON.parse(init?.body ?? '{}') as { items: Array<Target & { previewDigest: string }> }
    if (path === '/invoice-workspace/confirm') {
      server.confirms.push(body)
      return { items: body.items.map(item => ({ packageId: item.packageId, invoiceId: 'invoice-1', jobId: 'job-1', status: server.answer.status, action: 'CREATE_AND_SUBMIT', message: server.answer.message })), runId: server.answer.runId }
    }
    server.previews.push(body.items)
    if (server.fail) throw server.fail
    return body.items.map(target => {
      const rows = server.rows.map(row => ({ ...row, included: target.removedUnitChoices?.some(choice => choice.orderLineId === row.orderLineId) ?? row.included }))
      // "Dahil Et" of a product whose VAT rate nobody knows: closed, with the question and the way back.
      const closed = target.orderId === server.rateless && rows.some(row => row.included)
      return {
        orderId: target.orderId, packageId: target.packageId, providerConnectionId: target.providerConnectionId, orderNumber: 'TEST-1', platformCode: 'HEPSIBURADA', platformName: 'Hepsiburada', environment: 'PRODUCTION',
        customerType: 'Bireysel', customerName: 'Test Alıcı', taxIdentityNumber: '11111111111', invoiceAddressJson: '{}', invoiceType: 'EARSIVFATURA', currency: 'TRY', taxExclusiveTotal: 100, discountTotal: 0, taxTotal: 20,
        payableTotal: 120, lines: [], canConfirm: !closed, blockedReason: closed ? 'Dahil ettiğin ürünün KDV oranı bilinmiyor.' : null, previewDigest: `digest-${rows.filter(row => row.included).length}`, existingInvoiceId: null, existingInvoiceStatus: null, nextAction: 'CREATE_AND_SUBMIT',
        includeInternetSalesInfo: false, returnedLines: [{ description: 'Örnek Bluz', sku: 'BLZ-1', quantity: 3, returnedQuantity: 1 }], removedUnits: rows.length ? rows : null
      }
    })
  })
}))

import { InvoiceWorkspacePreviewModal } from './InvoiceWorkspacePreviewModal'
// The question's own chunk, here before the first test: on a busy machine its first load outlasts one settle.
import './InvoiceRemovedUnitsQuestion'
import type { NotificationContext } from '../../shared/notifications'
import { settleWhileBusy } from '../../test/render'
import { takeStartedRun } from '../../shared/background-runs'

let client: QueryClient
let container: HTMLDivElement
let root: Root
let notices: Array<{ message: string; kind: string; context?: NotificationContext }>
const settle = () => settleWhileBusy(client, 1, 20)

async function open(orders = ['order-1']) {
  client = new QueryClient()
  client.setQueryData(['me'], { id: 'user-1', email: 'u@example.invalid', displayName: 'U', role: 'OWNER', state: 'ACTIVE', tenantId: 'tenant-1' })
  await act(async () => {
    root.render(<QueryClientProvider client={client}><InvoiceWorkspacePreviewModal targets={orders.map(orderId => ({ orderId, packageId: orderId.replace('order', 'pkg'), providerConnectionId: 'provider-1' }))} onClose={() => {}} onComplete={() => {}}
      onNotice={(message, kind, context) => notices.push({ message, kind, context })} /></QueryClientProvider>)
  })
  await settle()
}
const radios = () => Array.from(document.body.querySelectorAll<HTMLInputElement>('input[type="radio"]'))
const state = () => radios().map(item => [item.closest('label')?.textContent, item.checked, item.disabled])
const confirmButton = () => Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent?.startsWith('Onayla ve Faturayı Kes'))!
const confirm = async () => { await act(async () => { confirmButton().click() }); await settle() }
const choice: RemovedUnitChoice = { orderLineId: 'line-1', kind: 'RETURNED', orderedQuantity: 3, cancelledQuantity: 0, returnedQuantity: 1 }

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  Object.assign(server, { previews: [], confirms: [], rows: [returned, cancelled], fail: null, rateless: '', answer: { status: 'COMPLETED', runId: 'run-1', message: 'Fatura kesildi ve pazaryerine iletildi.' } })
  notices = []
  localStorage.clear()
  container = document.createElement('div')
  document.body.appendChild(container)
  root = createRoot(container)
})
afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

describe('İade veya iptal edilen ürün faturaya dahil edilsin mi?', () => {
  it('asks per product with "Çıkar" picked, and approving untouched includes nothing', async () => {
    await open()
    expect(document.body.textContent).toContain('İade edilen ürün faturaya dahil edilsin mi?')
    expect(document.body.textContent).toContain('İptal edilen ürün faturaya dahil edilsin mi?')
    expect(document.body.textContent).toContain('3 adetten 1 adet iade edildi')
    expect(document.body.textContent).toContain('1 adedin tümü iptal edildi')
    expect(state()).toEqual([['Çıkar', true, false], ['Dahil Et', false, false], ['Çıkar', true, false], ['Dahil Et', false, true]])
    expect(document.body.textContent).toContain('İndirimin hangi ürüne ait olduğu bilinmiyor.')
    expect(document.body.textContent).not.toContain('İade Edilenler Faturaya Girmez')
    expect(document.body.textContent).not.toContain('İade Belgesi Gerekli')
    expect(server.previews[0]).toEqual([{ orderId: 'order-1', packageId: 'pkg-1', providerConnectionId: 'provider-1' }])
    await confirm()
    expect(server.confirms[0].items).toEqual([{ orderId: 'order-1', packageId: 'pkg-1', providerConnectionId: 'provider-1', previewDigest: 'digest-0', removedUnitChoices: [] }])
  })

  it('works the invoice out again with "Dahil Et", says what follows, and sends what the preview shows', async () => {
    await open()
    await act(async () => { radios()[1].click() })
    await settle()
    expect(server.previews.at(-1)?.[0].removedUnitChoices).toEqual([choice])
    expect(state().slice(0, 2)).toEqual([['Çıkar', false, false], ['Dahil Et', true, false]])
    expect(document.body.textContent).toContain('İade Belgesi Gerekli uyarısı açılır')
    await confirm()
    expect(server.confirms[0].items[0]).toMatchObject({ previewDigest: 'digest-1', removedUnitChoices: [choice] })
  })

  it('goes back to "Çıkar" with an explicit empty answer', async () => {
    server.rows = [{ ...returned, included: true }]
    await open()
    expect(state()).toEqual([['Çıkar', false, false], ['Dahil Et', true, false]])
    await act(async () => { radios()[0].click() })
    await settle()
    expect(server.previews.at(-1)?.[0].removedUnitChoices).toEqual([])
  })

  it('keeps the approval closed and shows neither answer when working it out again failed', async () => {
    await open()
    server.fail = new Error('Sunucuya ulaşılamadı.')
    await act(async () => { radios()[1].click() })
    await settle()
    expect(state().slice(0, 2)).toEqual([['Çıkar', false, false], ['Dahil Et', false, false]])
    expect(confirmButton().disabled).toBe(true)
  })

  // Review, 27 Dec 2026: the question went away with the closed approval, and an order of a bulk went with it unsaid.
  it.each([[['order-1']], [['order-2', 'order-1']]])('keeps the question of an included product that closes the approval (%s)', async orders => {
    server.rateless = 'order-1'
    server.rows = [returned]
    await open(orders)
    const [leaveOut, include] = [radios().length - 2, radios().length - 1]
    await act(async () => { radios()[include].click() })
    await settle()
    expect(state().slice(-2)).toEqual([['Çıkar', false, false], ['Dahil Et', true, false]])
    expect(document.body.textContent).toContain('Dahil ettiğin ürünün KDV oranı bilinmiyor.')
    expect(document.body.textContent).toContain('1 sipariş seçimini bekliyor, bu onayla kesilmez')
    expect(confirmButton().disabled).toBe(orders.length === 1)
    await act(async () => { radios()[leaveOut].click() })
    await settle()
    expect(confirmButton().disabled).toBe(false)
    expect(document.body.textContent).not.toContain('seçimini bekliyor')
    await confirm()
    expect(server.confirms[0].items.map(item => item.orderId)).toEqual(orders)
  })

  it('keeps the plain list when nothing is asked', async () => {
    server.rows = []
    await open()
    expect(radios()).toHaveLength(0)
    expect(document.body.textContent).toContain('İade Edilenler Faturaya Girmez')
  })
})

// Owner, 27 Dec 2026: the bell gets one entry for an issued invoice, the server's.
describe('the result of an approval the server follows', () => {
  const told = () => notices.filter(notice => notice.kind !== 'pending')

  it('stays on screen only when the server tells it', async () => {
    await open()
    await confirm()
    expect(told().map(notice => [notice.context?.title, notice.context?.toastOnly])).toEqual([['Fatura Kesildi', true]])
    expect(takeStartedRun('background-run:run1')).toBe(false)
  })

  it('is kept here when the server noted no run', async () => {
    server.answer.runId = null
    await open()
    await confirm()
    expect(told().map(notice => [notice.context?.title, notice.context?.toastOnly])).toEqual([['Fatura Kesildi', undefined]])
  })

  // The server's end notice follows: "maybe issued" is a toast here, and one entry in the bell (review, 27 Dec 2026).
  it.each([['run-1', true], [null, undefined]])('leaves an unknown result to the server it follows (%s)', async (runId, toastOnly) => {
    server.answer = { status: 'UNKNOWN_RESULT', runId, message: 'Fatura kesilmiş olabilir; sonucu kontrol ediliyor.' }
    await open()
    await confirm()
    const unknown = notices.filter(notice => notice.context?.title === 'Fatura Sonucu Kontrol Ediliyor')
    expect(unknown.map(notice => notice.context?.toastOnly)).toEqual([toastOnly])
  })

  it('keeps a refusal, and shows the end of an invoice still on its way as a toast later', async () => {
    server.answer = { status: 'FAILED', runId: 'run-1', message: 'E-Faturam reddetti.' }
    await open()
    await confirm()
    expect(told().map(notice => [notice.context?.title, notice.context?.toastOnly])).toEqual([['Fatura Kesilemedi', undefined]])
    server.answer = { status: 'ISSUED', runId: 'run-1', message: 'Fatura kesildi.' }
    notices = []
    await confirm()
    expect(told().map(notice => notice.context?.title)).toEqual(['Fatura Kesildi, İletiliyor'])
    expect(takeStartedRun('background-run:run1')).toBe(true)
  })
})
