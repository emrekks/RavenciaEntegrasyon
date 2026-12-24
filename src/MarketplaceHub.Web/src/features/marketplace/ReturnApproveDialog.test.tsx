import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ApiRequestError, hubApi } from '../../shared/api'
import { approvalStockSentence, ReturnApproveDialog, type ReturnApproveOrderInfo, type ReturnApproveRow } from './ReturnApproveDialog'

vi.mock('../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../shared/api')>(),
  hubApi: vi.fn(async () => { throw new Error('the dialog must not send anything in this test') })
}))

const row = (id: string, orderLineId: string, title: string): ReturnApproveRow => ({ id, orderLineId, title, imageUrl: null, quantity: 1, sku: `SKU-${id}`, barcode: null, color: null, size: null, modelCode: null, hasInventoryMapping: false })
const rows = [row('a', 'line-1', 'Gömlek'), row('b', 'line-2', 'Pantolon')]
const order: ReturnApproveOrderInfo = { connectionId: 'c1', platformCode: 'TRENDYOL', platformName: 'Trendyol', orderNumber: '1001', customer: 'Ayşe', orderedAt: null, packageNumber: null, claimCode: 'CLM', reason: null }

let container: HTMLDivElement
let root: Root
const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
const render = (claimId: string) => act(() => root.render(<QueryClientProvider client={client}>
  <ReturnApproveDialog open claimId={claimId} version={1} marketplaceName="Trendyol" order={order} rows={rows} loading={false} error={null} onClose={() => {}} onDone={() => {}} />
</QueryClientProvider>))
const productBox = (title: string) => document.querySelector<HTMLInputElement>(`input[aria-label="${title} işleme dahil"]`)!

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(() => { act(() => root.unmount()); container.remove() })

describe('ReturnApproveDialog', () => {
  it('starts again with every product picked when it shows another claim with the same products', () => {
    render('claim-1')
    expect(productBox('Gömlek').checked).toBe(true)
    act(() => productBox('Gömlek').click())
    expect(productBox('Gömlek').checked).toBe(false)

    render('claim-2')
    expect(productBox('Gömlek').checked).toBe(true)
    expect(productBox('Pantolon').checked).toBe(true)
  })

  // T2-O1 (5 Nov 2026): a Hepsiburada claim is approved as the customer asked, chosen before anything is sent.
  const renderHepsiburada = (customerRequest: string | null) => act(() => root.render(<QueryClientProvider client={client}>
    <ReturnApproveDialog open
      claimId="hb-1"
      version={
      1
    }
      marketplaceName="Hepsiburada"
      order={
      { ...order, platformCode: 'HEPSIBURADA', platformName: 'Hepsiburada' }
    }
      rows={
      rows
    }
      loading={
      false
    }
      error={
      null
    }
      wholeClaim
      finalizedWithChoice
      customerRequest={
      customerRequest
    }
      onClose={
      () => {}
    }
      onDone={
      () => {}
    } />
  </QueryClientProvider>))
  const choice = () => document.querySelector<HTMLButtonElement>('.rr-finalized button.rr-trigger')!
  const pick = (label: string) => {
    act(() => { choice().click() })
    act(() => { Array.from(document.querySelectorAll<HTMLButtonElement>('[role="option"]')).find(option => option.textContent === label)!.click() })
  }
  const approveButton = () => Array.from(document.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === 'Onayla')!

  // Owner, 1 Dec 2026: no Para İadesi / Değişim choice unless the customer asked for an exchange.
  it('approves a refund request as a refund without offering an exchange', () => {
    renderHepsiburada('REFUND')
    expect(document.querySelector('.rr-finalized button.rr-trigger')).toBeNull()
    expect(document.querySelector('.rr-finalized-fixed')?.textContent).toBe('Müşteri İsteği: Para İadesi')
    expect(approveButton().disabled).toBe(false)
  })

  it('preselects Değişim and keeps the choice when the customer asked for an exchange', () => {
    renderHepsiburada('CHANGE')
    expect(choice().textContent).toBe('Değişim')
    expect(document.body.textContent).toContain('Müşteri İsteği: Değişim')
    expect(approveButton().disabled).toBe(false)
  })

  // Owner, 1 Dec 2026: "Toplu Stoğa Ekle'yi açabilmem lazım" - one switch over every product's own Stoğa Ekle.
  it('turns every mappable product to stock with Tümünü Stoğa Ekle and shows a mixed state', () => {
    const mapped = [{ ...row('a', 'line-1', 'Gömlek'), hasInventoryMapping: true }, { ...row('b', 'line-2', 'Pantolon'), hasInventoryMapping: true }, row('c', 'line-3', 'Kemer')]
    act(() => root.render(<QueryClientProvider client={client}>
      <ReturnApproveDialog open claimId="stock-1" version={1} marketplaceName="Trendyol" order={order} rows={mapped} loading={false} error={null} onClose={() => {}} onDone={() => {}} />
    </QueryClientProvider>))
    const master = () => document.querySelector<HTMLButtonElement>('.rr-stock-all button')!
    const productSwitches = () => Array.from(document.querySelectorAll<HTMLButtonElement>('.rr-apr-side button[role="switch"]'))
    expect(master().getAttribute('aria-checked')).toBe('false')
    expect(document.querySelector('.rr-stock-all')?.textContent).toContain('1 ürün yerel stok kaydıyla eşleşmediği için atlanır.')
    act(() => master().click())
    expect(master().getAttribute('aria-checked')).toBe('true')
    expect(productSwitches().map(item => item.getAttribute('aria-checked'))).toEqual(['true', 'true', 'false'])
    expect(document.body.textContent).toContain('Stoğa Eklenecek: +2 adet')
    act(() => productSwitches()[0]!.click())
    expect(master().getAttribute('aria-checked')).toBe('mixed')
    act(() => master().click())
    expect(productSwitches().map(item => item.getAttribute('aria-checked'))).toEqual(['true', 'true', 'false'])
    act(() => master().click())
    expect(productSwitches().map(item => item.getAttribute('aria-checked'))).toEqual(['false', 'false', 'false'])
    // Scan D-7: a product left out of the approval is not "unmatched": only the picked unmapped one is counted.
    act(() => productBox('Gömlek').click())
    expect(document.querySelector('.rr-stock-all')?.textContent).toContain('1 ürün yerel stok kaydıyla eşleşmediği için atlanır.')
  })

  it('waits for the seller to choose when the claim does not say what the customer asked for', () => {
    renderHepsiburada(null)
    expect(choice().textContent).toBe('Seçin')
    expect(approveButton().disabled).toBe(true)
    pick('Değişim')
    expect(approveButton().disabled).toBe(false)
  })

  // Report item 8: Shopify approves a whole return; the product choice is locked and no refund/exchange choice is asked.
  it('locks the product choice of a Shopify return without asking for refund or exchange', () => {
    act(() => root.render(<QueryClientProvider client={client}>
      <ReturnApproveDialog open claimId="shp-1" version={1} marketplaceName="Shopify" order={{ ...order, platformCode: 'SHOPIFY', platformName: 'Shopify' }} rows={rows} loading={false} error={null} wholeClaim onClose={() => {}} onDone={() => {}} />
    </QueryClientProvider>))
    expect(productBox('Gömlek').disabled).toBe(true)
    expect(productBox('Pantolon').checked).toBe(true)
    expect(document.querySelector('.rr-finalized')).toBeNull()
    expect(document.body.textContent).toContain('Shopify kararı bu talepteki tüm ürün satırlarına uygulanır.')
    expect(approveButton().disabled).toBe(false)
  })

  // SIPARIS-STOK-5: the approval notice's stock sentence, the third case being the stock the next read of the return adds.
  it('says the stock is added at the next sync when the answer says so', () => {
    expect(approvalStockSentence(false, 0, false)).toBe('')
    expect(approvalStockSentence(true, 2, false)).toBe(' ve stok 2 adet artırıldı')
    expect(approvalStockSentence(true, 0, false)).toBe(' ama stok artırılamadı; stok kararını iade detayından verin')
    expect(approvalStockSentence(true, 0, true)).toBe(', stok bir sonraki eşitlemede eklenecek')
  })

  // Write-flow review (20 Dec 2026): the decision goes to the marketplace. One press is one request; pressing again after an
  // answered failure is a new request, after no answer the same one again (the claim's version is in the key).
  describe('sending the decision', () => {
    const keys: string[] = []
    // What the next requests meet, in order: a server error (an HTTP answer), no answer at all, or the approval.
    const answers: Array<'ok' | 'network' | 'server-error' | 'verifying' | 'refused' | ApiRequestError> = []
    const onDone = vi.fn()
    const renderClaim = (claimId: string) => act(() => root.render(<QueryClientProvider client={client}>
      <ReturnApproveDialog open claimId={claimId} version={3} marketplaceName="Trendyol" order={order} rows={rows} loading={false} error={null} onClose={() => {}} onDone={onDone} />
    </QueryClientProvider>))
    const settle = () => act(async () => { await new Promise(resolve => setTimeout(resolve, 0)) })

    beforeEach(() => {
      keys.length = 0
      answers.length = 0
      onDone.mockReset()
      vi.mocked(hubApi).mockImplementation(async (_path: string, init?: RequestInit) => {
        keys.push(new Headers(init?.headers).get('Idempotency-Key')!)
        const next = answers.shift() ?? 'ok'
        if (next instanceof ApiRequestError) throw next
        if (next === 'network') throw new TypeError('Failed to fetch')
        if (next === 'server-error') throw new ApiRequestError('Beklenmeyen bir hata oluştu; yeniden deneyin.', 500, 'INTERNAL_ERROR')
        if (next === 'verifying') throw new ApiRequestError('Pazaryerinin yanıtı kesinleşmedi.', 409, 'EXTERNAL_EFFECT_VERIFYING')
        if (next === 'refused') throw new ApiRequestError('Talep kapanmış.', 502, 'TRENDYOL_CLAIM_CLOSED')
        return { lines: [], stockPendingNextSync: false } as never
      })
    })
    afterEach(() => { vi.mocked(hubApi).mockImplementation(async () => { throw new Error('the dialog must not send anything in this test') }) })

    it('a double click on Onayla sends the decision once', async () => {
      renderClaim('send-once')
      await act(async () => { approveButton().click(); approveButton().click() })
      await settle()
      expect(keys).toHaveLength(1)
      expect(onDone.mock.calls.map(call => call[1])).toEqual(['success'])
    })

    it('a press after a server error is a new request; a press after a lost answer sends the same request again', async () => {
      renderClaim('send-again')
      answers.push('server-error', 'network', 'ok')
      for (let press = 0; press < 3; press++) {
        await act(async () => { approveButton().click() })
        await settle()
      }
      expect(keys).toHaveLength(3)
      expect(keys[0]).toMatch(/^return-action:send-again:v3:/u)
      expect(keys[1]).not.toBe(keys[0])
      expect(keys[2]).toBe(keys[1])
      expect(onDone.mock.calls.map(call => call[1])).toEqual(['info', 'info', 'success'])
      expect(onDone.mock.calls[0][4]).toBe('İade Kabul Kararının Sonucu Bilinmiyor')
    })

    // L47-1: both may follow a decision the marketplace already has, so neither is a refusal.
    it.each([
      ['a decision still open', new ApiRequestError('Bu iade kararının sonucu henüz kesinleşmedi.', 409, 'RETURN_DECISION_IN_PROGRESS')],
      ['the server\'s time limit', new ApiRequestError('İşlem sunucunun süre sınırında tamamlanamadı.', 503, 'INLINE_BUDGET_EXHAUSTED')]
    ])('says the result is not known after %s', async (_, reason) => {
      renderClaim('left-open')
      answers.push(reason)
      await act(async () => { approveButton().click() })
      await settle()
      expect(onDone.mock.calls[0].slice(0, 2)).toEqual([`1001 siparişinin iade kabul kararının sonucu bilinmiyor: ${reason.message}`, 'info'])
      expect(onDone.mock.calls[0][4]).toBe('İade Kabul Kararının Sonucu Bilinmiyor')
    })

    // L47-1: a decision nobody knew the end of read "iletilemedi", as a refused one does.
    it('says a decision is being verified and leaves nothing to press, and says "iletilemedi" only for a refusal', async () => {
      const onClose = vi.fn()
      act(() => root.render(<QueryClientProvider client={client}>
        <ReturnApproveDialog open claimId="open-end" version={3} marketplaceName="Trendyol" order={order} rows={rows} loading={false} error={null} onClose={onClose} onDone={onDone} />
      </QueryClientProvider>))
      answers.push('refused', 'verifying')
      await act(async () => { approveButton().click() })
      await settle()
      expect(onDone.mock.calls[0].slice(0, 2)).toEqual(['1001 siparişinin iade kabul kararı Trendyol’a iletilemedi: Talep kapanmış.', 'error'])
      expect(onClose).not.toHaveBeenCalled()
      await act(async () => { approveButton().click() })
      await settle()
      expect(onDone.mock.calls[1].slice(0, 2)).toEqual(['1001 siparişinin iade kabul kararı doğrulanıyor: Pazaryerinin yanıtı kesinleşmedi.', 'info'])
      expect(onDone.mock.calls[1][4]).toBe('İade Kabul Kararı Doğrulanıyor')
      expect(onClose).toHaveBeenCalledOnce()
    })
  })
})
