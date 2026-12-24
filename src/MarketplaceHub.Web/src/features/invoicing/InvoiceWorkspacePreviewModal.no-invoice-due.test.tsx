import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { pendingNoInvoiceDue } from './invoice-no-invoice-due'
import { noInvoiceDueWarning } from './InvoiceNoInvoiceDueWarning'

// Owner, 1 Dec 2026: "Faturayı da kestirmeden önce uyarsın: iptale keseceksiniz, kesilmesi gerekmez vs. diye."
type Target = { orderId: string; packageId: string; providerConnectionId: string; acknowledgeNoInvoiceDue?: boolean }
const requests = vi.hoisted(() => ({ previews: [] as Target[][], confirms: [] as unknown[] }))
const kinds: Record<string, 'RETURNED' | 'CANCELLED' | undefined> = { 'order-ret': 'RETURNED', 'order-can': 'CANCELLED', 'order-gone': 'CANCELLED' }

function previewOf(target: Target) {
  const kind = kinds[target.orderId]
  const blocked = kind && !target.acknowledgeNoInvoiceDue
  return {
    orderId: target.orderId, packageId: target.packageId, providerConnectionId: target.providerConnectionId, orderNumber: target.orderId.replace('order-', 'TY-').toUpperCase(),
    platformCode: 'TRENDYOL', platformName: 'Trendyol', environment: 'PRODUCTION', customerType: 'Bireysel', customerName: 'Test Alıcı', taxIdentityNumber: '11111111111',
    invoiceAddressJson: '{}', invoiceType: 'EARSIVFATURA', currency: 'TRY', taxExclusiveTotal: blocked ? 0 : 100, discountTotal: 0, taxTotal: blocked ? 0 : 20, payableTotal: blocked ? 0 : 120,
    lines: [], canConfirm: !blocked, blockedReason: blocked ? (kind === 'RETURNED' ? 'Tüm ürünler iade edildi, fatura kesilmez.' : 'Siparişin bütün ürünleri iptal edildi; faturalanacak ürün kalmadığı için satış faturası kesilmez.') : null,
    previewDigest: blocked ? '' : `digest-${target.orderId}`, existingInvoiceId: null, existingInvoiceStatus: null, nextAction: blocked ? null : 'CREATE_AND_SUBMIT', includeInternetSalesInfo: false,
    noInvoiceDue: kind ?? null, noInvoiceDueAcknowledged: Boolean(kind && target.acknowledgeNoInvoiceDue), noInvoiceDueForGood: target.orderId === 'order-gone'
  }
}

vi.mock('../../shared/api', () => ({
  hubPoll: vi.fn(),
  hubApi: vi.fn(async (path: string, init?: { body?: string }) => {
    const body = JSON.parse(init?.body ?? '{}') as { items: Target[] }
    if (path === '/invoice-workspace/confirm') {
      requests.confirms.push(body)
      return { items: body.items.map(item => ({ packageId: item.packageId, invoiceId: null, jobId: 'job', status: 'QUEUED', action: 'CREATE_AND_SUBMIT', message: 'Sırada.' })) }
    }
    requests.previews.push(body.items)
    return body.items.map(previewOf)
  })
}))

import { InvoiceWorkspacePreviewModal } from './InvoiceWorkspacePreviewModal'
import { settleWhileBusy } from '../../test/render'

let busyClient: QueryClient | null = null

let container: HTMLDivElement
let root: Root
let closed = 0

async function settle() { await settleWhileBusy(busyClient, 1, 20) }
async function open(orderIds: string[]) {
  const client = new QueryClient()
  busyClient = client
  client.setQueryData(['me'], { id: 'user-1', email: 'u@example.invalid', displayName: 'U', role: 'OWNER', state: 'ACTIVE', tenantId: 'tenant-1' })
  const targets = orderIds.map(orderId => ({ orderId, packageId: `pkg-${orderId}`, providerConnectionId: 'provider-1' }))
  await act(async () => { root.render(<QueryClientProvider client={client}><InvoiceWorkspacePreviewModal targets={targets} onClose={() => { closed++ }} onComplete={() => {}} onNotice={() => {}} /></QueryClientProvider>) })
  await settle()
}
const button = (label: string) => Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent === label)
const dialogTitle = () => document.body.querySelector('[role="dialog"] h2')?.textContent

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  requests.previews.length = 0
  requests.confirms.length = 0
  closed = 0
  container = document.createElement('div')
  document.body.appendChild(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

describe('Bu Sipariş İçin Fatura Gerekmiyor', () => {
  it('words the warning by what happened and says what an invoice anyway holds', () => {
    const returned = noInvoiceDueWarning([{ orderId: 'a', orderNumber: '1001', noInvoiceDue: 'RETURNED' }], 1)
    expect(returned.title).toBe('Bu Sipariş İçin Fatura Gerekmiyor')
    expect(returned.state).toBe('Siparişin Tamamı İade Edildi')
    expect(returned.lines).toEqual(['Sipariş #1001 için bütün ürünler iade edildi', 'Bu sipariş için satış faturası kesilmesi gerekmez', 'Yine de keserseniz fatura siparişin ilk hâlindeki bütün ürünler için sipariş tutarıyla kesilir'])
    expect(returned.question).toBe('Yine de kesmek istiyor musunuz?')
    expect(returned.returnedIds).toEqual(['a'])
    const cancelled = noInvoiceDueWarning([{ orderId: 'b', orderNumber: '1002', noInvoiceDue: 'CANCELLED' }], 1)
    expect(cancelled.state).toBe('Sipariş İptal Edildi')
    expect(cancelled.lines[0]).toBe('Sipariş #1002 bütün ürünleriyle iptal edildi')
    expect(cancelled.text).toContain('ilk hâlindeki bütün ürünler için')
    expect(cancelled.returnedIds).toEqual(['b'])
    const bulk = noInvoiceDueWarning([{ orderId: 'a', orderNumber: '1001', noInvoiceDue: 'RETURNED' }, { orderId: 'b', orderNumber: '1002', noInvoiceDue: 'CANCELLED' }], 5)
    expect(bulk.lines).toEqual([
      'Seçilen 5 siparişten 2 tanesi için satış faturası kesilmesi gerekmez',
      '1 siparişin bütün ürünleri iade edildi',
      '1 sipariş iptal edildi',
      'Yine de keserseniz fatura siparişin ilk hâlindeki bütün ürünler için sipariş tutarıyla kesilir'
    ])
    expect(bulk.question).toBe('')
    for (const copy of [returned, cancelled, bulk]) expect(copy.text).not.toMatch(/[();:]/u)
    expect(bulk.others).toBe(3)
    // A split package's new package not read yet: the warning says the cancellation may be temporary.
    expect(noInvoiceDueWarning([{ orderId: 'b', orderNumber: '1002', noInvoiceDue: 'CANCELLED', noInvoiceDueMayBeTemporary: true }], 1).text).toContain('bu durum geçici olabilir')
    expect(cancelled.text).not.toContain('geçici')
    expect(pendingNoInvoiceDue([{ orderId: 'a', orderNumber: '1', noInvoiceDue: 'RETURNED', noInvoiceDueAcknowledged: true }, { orderId: 'c', orderNumber: '3', noInvoiceDue: null }])).toEqual([])
  })

  it('asks first for one fully returned order, Vazgeç focused, and Yine de Kes previews it with the acknowledgement', async () => {
    await open(['order-ret'])
    expect(dialogTitle()).toBe('Bu Sipariş İçin Fatura Gerekmiyor')
    expect(document.body.textContent).toContain('Sipariş #TY-RET için bütün ürünler iade edildi')
    expect(document.body.textContent).toContain('Siparişin Tamamı İade Edildi')
    expect(button('Vazgeç')?.hasAttribute('data-autofocus')).toBe(true)
    expect(button('Onayla ve Faturayı Kes')).toBeUndefined()
    await act(async () => { button('Yine de Kes')!.click() })
    await settle()
    expect(requests.previews.at(-1)).toEqual([{ orderId: 'order-ret', packageId: 'pkg-order-ret', providerConnectionId: 'provider-1', acknowledgeNoInvoiceDue: true }])
    expect(document.body.textContent).toContain('siparişin ilk hâlindeki bütün ürünler için kesilecek')
    await act(async () => { button('Onayla ve Faturayı Kes')!.click() })
    await settle()
    expect(requests.confirms).toEqual([{ items: [{ orderId: 'order-ret', packageId: 'pkg-order-ret', providerConnectionId: 'provider-1', previewDigest: 'digest-order-ret', acknowledgeNoInvoiceDue: true }], includeInternetSalesInfo: false }])
  })

  // Owner, 1 Dec 2026 evening: a fully cancelled order can be invoiced too, after the warning; Vazgeç stays the default.
  it('warns before a fully cancelled order too, Vazgeç default, and Vazgeç closes', async () => {
    await open(['order-can'])
    expect(document.body.textContent).toContain('Sipariş #TY-CAN bütün ürünleriyle iptal edildi')
    expect(button('Yine de Kes')).toBeDefined()
    expect(button('Vazgeç')?.hasAttribute('data-autofocus')).toBe(true)
    await act(async () => { button('Vazgeç')!.click() })
    expect(closed).toBe(1)
    expect(requests.confirms).toEqual([])
  })

  // Owner, 23 Dec 2026 ("Hiç Fatura Olmasın"): every package cancelled, so there is nothing to choose.
  it('offers no invoice for an order whose every package was cancelled', async () => {
    await open(['order-gone'])
    expect(document.body.textContent).toContain('Sipariş #TY-GONE bütün paketleriyle iptal edildi')
    expect(document.body.textContent).toContain('İptal edilen siparişe fatura kesilmez')
    expect(document.body.textContent).not.toContain('Yine de')
    expect(button('Yine de Kes')).toBeUndefined()
    await act(async () => { button('Kapat')!.click() })
    expect(closed).toBe(1)
    expect(requests.confirms).toEqual([])
  })

  it('in a selection, never sends the order whose every package was cancelled', async () => {
    await open(['order-ok', 'order-ret', 'order-gone'])
    expect(button('Hepsini Kes')).toBeUndefined()
    // The list names the order that stays out; the button does not say "İptal Edilenler" (one with cancelled lines is still invoiced).
    const line = (number: string) => Array.from(document.body.querySelectorAll('li')).find(item => item.textContent?.includes(number))?.textContent
    expect([line('#TY-GONE'), line('#TY-RET')]).toEqual(['#TY-GONE: Bütün paketleri iptal edildi, fatura kesilmez', '#TY-RET: Bütün ürünleri iade edildi'])
    await act(async () => { button('Fatura Kesilmeyecekler Hariç Kes')!.click() })
    await settle()
    expect(requests.previews.at(-1)?.map(item => [item.orderId, item.acknowledgeNoInvoiceDue ?? false])).toEqual([['order-ok', false], ['order-ret', true], ['order-gone', false]])
    expect(document.body.textContent).not.toContain('#TY-GONE')
    await act(async () => { button('Onayla ve Faturayı Kes (2)')!.click() })
    await settle()
    expect((requests.confirms[0] as { items: Target[] }).items.map(item => item.orderId)).toEqual(['order-ok', 'order-ret'])
  })

  it('in a selection skips them by default and invoices only the others', async () => {
    await open(['order-ok', 'order-ret', 'order-can'])
    expect(dialogTitle()).toBe('Bazı Siparişler İçin Fatura Gerekmiyor')
    expect(document.body.textContent).toContain('Seçilen 3 siparişten 2 tanesi için satış faturası kesilmesi gerekmez')
    expect(button('Bunları Atla ve Diğerlerini Kes')?.hasAttribute('data-autofocus')).toBe(true)
    expect(button('Hepsini Kes')).toBeDefined()
    // Three choices stack full width on a phone (responsive.css rv-modal-stacked).
    expect(document.body.querySelector('.rv-modal.rv-modal-stacked')).not.toBeNull()
    await act(async () => { button('Bunları Atla ve Diğerlerini Kes')!.click() })
    await settle()
    expect(document.body.textContent).not.toContain('#TY-RET')
    await act(async () => { button('Onayla ve Faturayı Kes')!.click() })
    await settle()
    expect((requests.confirms[0] as { items: Target[] }).items.map(item => item.orderId)).toEqual(['order-ok'])
  })

  it('in a selection, Hepsini Kes keeps them all with the acknowledgement', async () => {
    await open(['order-ok', 'order-ret', 'order-can'])
    await act(async () => { button('Hepsini Kes')!.click() })
    await settle()
    expect(requests.previews.at(-1)?.map(item => [item.orderId, item.acknowledgeNoInvoiceDue ?? false])).toEqual([['order-ok', false], ['order-ret', true], ['order-can', true]])
    await act(async () => { button('Onayla ve Faturayı Kes (3)')!.click() })
    await settle()
    expect((requests.confirms[0] as { items: Target[] }).items.map(item => [item.orderId, item.acknowledgeNoInvoiceDue ?? false])).toEqual([['order-ok', false], ['order-ret', true], ['order-can', true]])
  })
})
