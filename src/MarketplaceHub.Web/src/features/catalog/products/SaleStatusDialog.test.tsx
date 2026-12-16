import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { pazaramaStore, pttStore, salePreview } from './sale-request.fixture'
import type { SalePreview } from './sale-request'

const calls: Array<{ path: string; key: string | null; body: unknown }> = []
const server: { preview: SalePreview; refuse: Record<string, string> } = { preview: salePreview(pttStore, pazaramaStore), refuse: {} }

vi.mock('../../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../../shared/api')>(),
  hubApi: vi.fn(async (path: string, init?: { body?: string; headers?: Record<string, string> }) => {
    const body = JSON.parse(init?.body ?? '{}') as { connectionId?: string }
    calls.push({ path, key: init?.headers?.['Idempotency-Key'] ?? null, body })
    if (path.endsWith('/preview')) return server.preview
    const refusal = server.refuse[body.connectionId ?? '']
    if (refusal) throw new Error(refusal)
    return { jobId: `job-${body.connectionId}` }
  })
}))

import { cleanup, click, render, waitFor } from '../../../test/render'
import { SaleStatusDialog } from './SaleStatusDialog'

beforeEach(() => { calls.length = 0; server.preview = salePreview(pttStore, pazaramaStore); server.refuse = {} })
afterEach(cleanup)

async function open(close: boolean, platformCode?: string) {
  const onClose = vi.fn()
  const onQueued = vi.fn()
  render(<QueryClientProvider client={new QueryClient()}><SaleStatusDialog productIds={['p1', 'p2']} close={close} platformCode={platformCode} onClose={onClose} onQueued={onQueued} /></QueryClientProvider>)
  await waitFor(() => document.querySelector('.rr-sale-stores'))
  return { onClose, onQueued }
}
const rows = () => Array.from(document.querySelectorAll<HTMLElement>('.rr-sale-stores > li'))
const box = (index: number) => rows()[index].querySelector<HTMLInputElement>('input')!
const send = () => Array.from(document.querySelectorAll<HTMLButtonElement>('.rr-sale-modal button')).find(button => /Satışa (Aç|Kapat)$/.test(button.textContent ?? ''))!
const sent = () => calls.filter(call => !call.path.endsWith('/preview'))

describe('Pazaryerinde Satışa Aç / Kapat', () => {
  it('says per store what would change and sends nothing before its button', async () => {
    await open(false)
    expect(rows()[0].textContent).toContain('2 model satışa açılacak · 8 renk kartı · 48 varyant')
    expect(rows()[0].textContent).toContain('Zaten Satışta 4')
    expect(rows()[0].textContent).toContain('Bağlı Değil 1')
    expect(rows()[0].textContent).toContain('PttAVM bir modelin tüm renklerini birlikte açar ya da kapatır.')
    // Nothing to open on Pazarama: its box cannot be ticked.
    expect(box(1).disabled).toBe(true)
    expect(box(1).checked).toBe(false)
    expect(send().textContent).toBe('2 Modeli Satışa Aç')
    expect(sent()).toEqual([])
  })

  it('cannot be sent while no store is chosen', async () => {
    await open(false)
    click(box(0))
    expect(send().disabled).toBe(true)
    expect(send().textContent).toBe('Satışa Aç')
  })

  it('sends each chosen store its own request with its own key, then hands the jobs over', async () => {
    const { onQueued } = await open(true)
    expect(send().textContent).toBe('2 Mağazada Satışa Kapat')
    click(send())
    await waitFor(() => onQueued.mock.calls.length > 0)
    expect(sent().map(call => call.body)).toEqual([
      { productIds: ['p1', 'p2'], connectionId: 'c-ptt', close: true, expected: { models: 4, cards: 4, variants: 60 } },
      { productIds: ['p1', 'p2'], connectionId: 'c-pzr', close: true, expected: { models: 7, cards: 9, variants: 70 } }
    ])
    expect(new Set(sent().map(call => call.key)).size).toBe(2)
    expect(sent().every(call => call.key)).toBe(true)
    expect((onQueued.mock.calls[0][0] as Array<{ jobId: string }>).map(item => item.jobId)).toEqual(['job-c-ptt', 'job-c-pzr'])
  })

  it('keeps a refused store in the window with its reason and never sends the accepted one again', async () => {
    server.refuse = { 'c-pzr': 'Pazarama bağlantısı hazır değil.' }
    const { onQueued } = await open(true)
    click(send())
    await waitFor(() => document.querySelector('[role="alert"]'))
    expect(rows()[1].textContent).toContain('Pazarama bağlantısı hazır değil.')
    expect(onQueued).not.toHaveBeenCalled()
    expect(box(0).disabled).toBe(true)
    // The refused store is counted again: the next press confirms the new counts.
    await waitFor(() => calls.filter(call => call.path.endsWith('/preview')).length === 2)
    server.refuse = {}
    click(send())
    await waitFor(() => onQueued.mock.calls.length > 0)
    expect(sent().map(call => (call.body as { connectionId: string }).connectionId)).toEqual(['c-ptt', 'c-pzr', 'c-pzr'])
    expect(onQueued.mock.calls[0][0]).toHaveLength(2)
  })

  it('shows only the marketplace it was opened for, and says when no store takes the request', async () => {
    await open(true, 'PTTAVM')
    expect(rows()).toHaveLength(1)
    cleanup()
    server.preview = salePreview()
    await open(true)
    expect(document.querySelector('.rr-sale-modal')?.textContent).toContain('Bu işlemi alan bir mağaza bağlantısı (PttAVM, Pazarama) yok.')
    expect(send().disabled).toBe(true)
  })
})
