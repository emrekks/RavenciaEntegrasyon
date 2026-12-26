import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render, waitFor } from '../../test/render'

type BulkBody = { action: string; items: Array<{ claimId: string; expectedVersion: number; label: string; command: Record<string, unknown> }> }
const api = vi.hoisted(() => ({ posts: [] as string[], body: null as BulkBody | null, keys: [] as string[], fail: null as Error | null, unread: false }))

vi.mock('../../shared/api', async importOriginal => ({
  ...(await importOriginal<typeof import('../../shared/api')>()),
  hubApi: vi.fn(async (path: string, init?: RequestInit) => {
    if (init?.method === 'POST') {
      api.posts.push(path)
      api.body = JSON.parse(String(init.body)) as BulkBody
      api.keys.push((init.headers as Record<string, string>)['Idempotency-Key']!)
      if (api.fail) throw api.fail
      return { runId: '0193f1b2-0000-7000-8000-000000000001', queued: [{ claimId: 'a', itemId: 'i-a', jobId: 'j-a' }], refused: [{ claimId: 'b', label: '#200', code: 'RETURN_ACTION_NOT_ALLOWED', message: 'İade artık karar beklemiyor.' }] }
    }
    if (path === '/returns/b' && api.unread) throw new Error('okunamadı')
    if (path === '/returns/a') return { lines: [{ id: 'a-1', orderLineId: 'ol-a', quantity: 2, remainingQuantity: 2, status: 'ACTION_REQUIRED', hasInventoryMapping: false, title: 'Gömlek', imageUrl: null }] }
    if (path === '/returns/b') return { lines: [{ id: 'b-1', orderLineId: 'ol-b', quantity: 1, remainingQuantity: 1, status: 'ACTION_REQUIRED', hasInventoryMapping: false, title: 'Pantolon', imageUrl: null }] }
    return { lines: [] }
  })
}))

import { ReturnBulkDecisionDialog, type BulkDecisionItem } from './ReturnBulkDecisionDialog'
import { takeStartedRun } from '../../shared/background-runs'

const line = (id: string, title: string, quantity: number) => ({ id, title, imageUrl: null, quantity, sku: `SKU-${id}`, barcode: null, color: null, size: null, modelCode: null, reason: null })
const items: BulkDecisionItem[] = [
  {
    id: 'a',
    connectionId: 'c1',
    version: 1,
    orderNumber: '#100',
    customerName: 'Ayşe',
    orderedAt: null,
    packageNumber: null,
    platformCode: 'TRENDYOL',
    platformName: 'Trendyol',
    reason: { label: 'Bedeni/Ebatı Küçük Geldi', note: ['Müşteri Notu', 'Dar kalıp'], sellerFault: false },
    lines: [line('ol-a', 'Gömlek', 2)]
  },
  { id: 'b', connectionId: 'c1', version: 4, orderNumber: '#200', customerName: 'Mehmet', orderedAt: null, packageNumber: null, platformCode: 'TRENDYOL', platformName: 'Trendyol', reason: null, lines: [line('ol-b', 'Pantolon', 1)] }
]

beforeEach(() => { api.posts = []; api.body = null; api.keys = []; api.fail = null; api.unread = false; localStorage.clear() })
afterEach(cleanup)

function renderDialog(onClose = vi.fn(), onDone = vi.fn()) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(<QueryClientProvider client={client}><ReturnBulkDecisionDialog mode="APPROVE" items={items} onClose={onClose} onDone={onDone} /></QueryClientProvider>)
  return { onClose, onDone, client }
}

async function confirmApproval() {
  await waitFor(() => byText(document.body, '.rr-bcard-p', 'Gömlek').textContent?.includes('SKU-ol-a'))
  await waitFor(() => !byText<HTMLButtonElement>(document.body, 'button', '2 İadeyi Onayla').disabled)
  click(byText(document.body, 'button', '2 İadeyi Onayla'))
  expect(api.posts).toEqual([])
  const question = await waitFor(() => document.querySelector('.rr-confirm-q'))
  await waitFor(() => question.textContent === '2 sipariş ve 3 ürün onaylanacak. Onaylamak istiyor musunuz?')
  click(byText(document.querySelectorAll('.rr-modal')[1]!, 'button', 'Onayla'))
}

describe('bulk return approval dialog', () => {
  it('shows the customer reason on the lines that have one and nothing on the others', async () => {
    renderDialog()
    const first = await waitFor(() => byText(document.body, '.rr-bcard-p', 'Gömlek'))
    expect(first.textContent).toContain('İade Sebebi: Bedeni/Ebatı Küçük Geldi')
    expect(first.textContent).toContain('Müşteri Notu: Dar kalıp')
    expect(byText(document.body, '.rr-bcard-p', 'Pantolon').textContent).not.toContain('İade Sebebi')
  })

  // Owner, 17 Dec 2026: "arka planda yapsın, yarıda kesilme olmaz; orda başlatıldı desin". Onayla closes the window at once
  // and sends ONE request; the start names the returns refused before anything was queued.
  it('asks with the order and unit counts, closes at once and starts the run with one request', async () => {
    const { onClose, onDone } = renderDialog()
    await confirmApproval()
    expect(onClose).toHaveBeenCalledTimes(1)
    await waitFor(() => onDone.mock.calls.length === 1)
    expect(api.posts).toEqual(['/returns/bulk-actions'])
    const [notice, details] = onDone.mock.calls[0]!
    expect(notice).toEqual({ kind: 'error', title: 'Toplu İade Onayı Kısmen Başlatıldı', message: expect.stringContaining('#200 (İade artık karar beklemiyor)') })
    expect(details).toEqual([{ label: '#200', value: 'İade artık karar beklemiyor.', tone: 'error' }])
    // This browser started the run: its end notice also comes as a toast here.
    expect(takeStartedRun('background-run:0193f1b2000070008000000000000001')).toBe(true)
  })

  // Each return carries the body POST /returns/{id}/actions takes and the version shown, never line ids.
  it('sends each return with the version shown and the instant decision body', async () => {
    renderDialog()
    await confirmApproval()
    await waitFor(() => api.body !== null)
    expect(api.body).toEqual({
      action: 'APPROVE',
      items: [
        { claimId: 'a', expectedVersion: 1, label: '#100', command: { action: 'APPROVE', reasonCode: null, explanation: null, evidenceAssetIds: [], finalizedWith: null, stockLines: [] } },
        { claimId: 'b', expectedVersion: 4, label: '#200', command: { action: 'APPROVE', reasonCode: null, explanation: null, evidenceAssetIds: [], finalizedWith: null, stockLines: [] } }
      ]
    })
    expect(api.keys[0]).toMatch(/^return-bulk:/u)
  })

  it('never says nothing was sent of a request that is done but whose answer was not kept', async () => {
    api.fail = Object.assign(new Error('İşlem daha önce tamamlandı.'), { status: 409, code: 'IDEMPOTENCY_RESPONSE_NOT_KEPT' })
    const view = renderDialog()
    await confirmApproval()
    await waitFor(() => view.onDone.mock.calls.length === 1)
    expect(view.onDone.mock.calls[0]![0]).toEqual({ kind: 'info', title: 'Toplu İade Onayı İsteği Tamamlandı', message: 'İstek tamamlandı ama yanıtı saklanmadı; iadelerin sonucunu Çalışanlar sekmesinde görün.' })
  })

  // S-c: no answer may still have started the run: the owner is sent to Çalışanlar, never told that nothing was sent.
  it('sends the owner to Çalışanlar when only the resend of a lost answer was refused', async () => {
    api.fail = Object.assign(new Error('Çok fazla istek gönderildi.'), { status: 429, code: 'RATE_LIMITED', resent: true })
    const { onDone } = renderDialog()
    await confirmApproval()
    await waitFor(() => onDone.mock.calls.length === 1)
    expect(onDone.mock.calls[0]![0]).toMatchObject({ message: 'Cevap alınamadı; Çalışanlar sekmesine bakın.' })
  })

  it('sends the owner to Çalışanlar when no answer came, and says nothing was sent only on a refusal', async () => {
    api.fail = new Error('Failed to fetch')
    const first = renderDialog()
    await confirmApproval()
    await waitFor(() => first.onDone.mock.calls.length === 1)
    expect(first.onDone.mock.calls[0]![0]).toEqual({ kind: 'error', title: 'Toplu İade Onayı Yanıtı Alınamadı', message: 'Cevap alınamadı; Çalışanlar sekmesine bakın.' })
    cleanup()
    api.posts = []
    api.fail = Object.assign(new Error('Toplu kararda 1 ile 50 arasında iade olmalıdır.'), { status: 422, code: 'VALIDATION_FAILED' })
    const second = renderDialog()
    await confirmApproval()
    await waitFor(() => second.onDone.mock.calls.length === 1)
    expect(second.onDone.mock.calls[0]![0]).toEqual({ kind: 'error', title: 'Toplu İade Onayı Başlatılamadı', message: 'Hiçbir iade gönderilmedi: Toplu kararda 1 ile 50 arasında iade olmalıdır.' })
  })

  // Write-flow review (20 Dec 2026): a double click on the question's Onayla started two runs under two keys; the second's
  // returns were all refused as "already in a running bulk decision" and told as a failed start.
  it('a double click on Onayla starts one run with one request and one notice', async () => {
    const { onClose, onDone } = renderDialog()
    await waitFor(() => byText(document.body, '.rr-bcard-p', 'Gömlek').textContent?.includes('SKU-ol-a'))
    await waitFor(() => !byText<HTMLButtonElement>(document.body, 'button', '2 İadeyi Onayla').disabled)
    click(byText(document.body, 'button', '2 İadeyi Onayla'))
    await waitFor(() => document.querySelector('.rr-confirm-q'))
    const confirm = byText<HTMLButtonElement>(document.querySelectorAll('.rr-modal')[1]!, 'button', 'Onayla')
    act(() => { confirm.click(); confirm.click() })
    await waitFor(() => onDone.mock.calls.length > 0)
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    expect(api.posts).toEqual(['/returns/bulk-actions'])
    expect(onDone).toHaveBeenCalledTimes(1)
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  // L47-3: a return whose detail could not be read kept Stoğa Ekle off without a reason, and the approval went out all the same.
  it('names a return whose detail could not be read and approves nothing until it is read', async () => {
    api.unread = true
    renderDialog()
    const callout = await waitFor(() => document.querySelector('.rr-callout.rr-danger'))
    expect(callout.textContent).toContain('#200 iadesinin ayrıntısı okunamadı')
    const submit = byText<HTMLButtonElement>(document.body, 'button', '2 İadeyi Onayla')
    expect(submit.disabled).toBe(true)
    api.unread = false
    click(byText(callout, 'button', 'Yeniden Dene'))
    await waitFor(() => !submit.disabled)
    expect(document.querySelector('.rr-callout.rr-danger')).toBeNull()
  })

  // Owner, 1 Dec 2026: "Toplu Stoğa Ekle'yi açabilmem lazım".
  it('turns every mappable product to stock with Tümünü Stoğa Ekle, skipping the unmapped ones', async () => {
    const mappedItems: BulkDecisionItem[] = [{ ...items[0]!, id: 'm1' }, { ...items[1]!, id: 'm2' }, { ...items[1]!, id: 'm3', orderNumber: '#300' }]
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(['return', 'm1'], { lines: [{ id: 'm1-1', orderLineId: 'ol-a', quantity: 2, remainingQuantity: 2, status: 'ACTION_REQUIRED', hasInventoryMapping: true, title: 'Gömlek', imageUrl: null }] })
    client.setQueryData(['return', 'm2'], { lines: [{ id: 'm2-1', orderLineId: 'ol-b', quantity: 1, remainingQuantity: 1, status: 'ACTION_REQUIRED', hasInventoryMapping: true, title: 'Pantolon', imageUrl: null }] })
    client.setQueryData(['return', 'm3'], { lines: [{ id: 'm3-1', orderLineId: 'ol-c', quantity: 1, remainingQuantity: 1, status: 'ACTION_REQUIRED', hasInventoryMapping: false, title: 'Kemer', imageUrl: null }] })
    render(<QueryClientProvider client={client}><ReturnBulkDecisionDialog mode="APPROVE" items={mappedItems} onClose={vi.fn()} onDone={vi.fn()} /></QueryClientProvider>)
    const master = await waitFor(() => document.querySelector<HTMLButtonElement>('.rr-stock-all button'))
    const switches = () => Array.from(document.querySelectorAll<HTMLButtonElement>('.rr-stockctl button[role="switch"]')).map(item => item.getAttribute('aria-checked'))
    expect(document.querySelector('.rr-stock-all')?.textContent).toContain('1 ürün yerel stok kaydıyla eşleşmediği için atlanır.')
    act(() => master.click())
    expect(master.getAttribute('aria-checked')).toBe('true')
    expect(switches()).toEqual(['true', 'true', 'false'])
    expect(document.body.textContent).toContain('Stoğa Eklenecek: +3 adet')
    act(() => document.querySelector<HTMLButtonElement>('.rr-stockctl button[role="switch"]')!.click())
    expect(master.getAttribute('aria-checked')).toBe('mixed')
    act(() => master.click())
    expect(switches()).toEqual(['true', 'true', 'false'])
    act(() => master.click())
    expect(switches()).toEqual(['false', 'false', 'false'])
  })
})

// T2-O1 (5 Nov 2026): each Hepsiburada claim is approved as the customer asked (Para İadesi or Değişim), never as a
// refund for all; a claim that does not say waits for the seller's choice.
describe('bulk Hepsiburada approval', () => {
  const hepsiburadaItem = (id: string, orderNumber: string, title: string, customerRequest: string | null): BulkDecisionItem => ({
    id, connectionId: 'c2', version: 1, orderNumber, customerName: 'Zeynep', orderedAt: null, packageNumber: null, platformCode: 'HEPSIBURADA', platformName: 'Hepsiburada', reason: null, lines: [line(`ol-${id}`, title, 1)], customerRequest
  })
  // Owner, 1 Dec 2026: a refund request offers no exchange; it is approved as a refund.
  const hepsiburada = [hepsiburadaItem('h1', '#300', 'Elbise', 'CHANGE'), hepsiburadaItem('h2', '#400', 'Etek', null), hepsiburadaItem('h3', '#500', 'Ceket', 'REFUND')]
  const choice = (orderNumber: string) => document.querySelector<HTMLButtonElement>(`button[aria-label^="${orderNumber} için Para İadesi / Değişim"]`)!

  it('preselects what each customer asked for and sends that choice per claim', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const onDone = vi.fn()
    render(<QueryClientProvider client={client}><ReturnBulkDecisionDialog mode="APPROVE" items={hepsiburada} onClose={vi.fn()} onDone={onDone} /></QueryClientProvider>)
    expect(choice('#300').textContent).toBe('Değişim')
    expect(document.body.textContent).toContain('Müşteri İsteği: Değişim')
    expect(choice('#400').textContent).toBe('Seçin')
    expect(document.body.textContent).toContain('Müşteri isteği bilinmiyor')
    expect(document.querySelector('button[aria-label^="#500 için"]')).toBeNull()
    expect(document.querySelector('.rr-finalized-fixed')?.textContent).toBe('Müşteri İsteği: Para İadesi')
    const submit = byText<HTMLButtonElement>(document.body, 'button', '3 İadeyi Onayla')
    expect(submit.disabled).toBe(true)

    act(() => { choice('#400').click() })
    act(() => { Array.from(document.querySelectorAll<HTMLButtonElement>('[role="option"]')).find(option => option.textContent === 'Para İadesi')!.click() })
    await waitFor(() => !submit.disabled)
    click(submit)
    await waitFor(() => document.querySelector('.rr-confirm-q'))
    click(byText(document.querySelectorAll('.rr-modal')[1]!, 'button', 'Onayla'))
    await waitFor(() => onDone.mock.calls.length === 1)
    expect(api.body!.items.map(item => [item.claimId, item.command.finalizedWith])).toEqual([['h1', 'Change'], ['h2', 'Refund'], ['h3', 'Refund']])
  })
})
