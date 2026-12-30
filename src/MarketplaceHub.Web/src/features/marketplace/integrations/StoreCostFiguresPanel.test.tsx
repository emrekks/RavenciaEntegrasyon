import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'
import { cleanup, flush, render } from '../../../test/render'
import { connectionScreenFacts } from './connection-screen-facts'
import { StoreCostFiguresPanel } from './StoreCostFiguresPanel'

const panel = { commissionRate: null, cargo: 98.34, cargoLearned: true, serviceFee: 13.19, serviceFeeRate: null }
const none = { commissionRate: null, cargo: null, serviceFee: null, serviceFeeRate: null, paysReturnCargo: null, panel, version: 0 }
const api = vi.hoisted(() => ({ answer: {} as Record<string, unknown>, sent: [] as Array<{ body: unknown; ifMatch?: string }> }))
vi.mock('../../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../../shared/api')>(),
  hubApi: async (_path: string, init?: RequestInit) => {
    if (init?.method !== 'PUT') return api.answer
    const body = JSON.parse(String(init.body)) as Record<string, unknown>
    api.sent.push({ body, ifMatch: (init.headers as Record<string, string>)['If-Match'] })
    return { ...api.answer, ...body, version: 5 }
  }
}))

async function open(answer: Record<string, unknown>, platform = 'TRENDYOL', role = 'OWNER') {
  api.answer = answer
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role })
  const { host } = render(<MemoryRouter><QueryClientProvider client={client}><StoreCostFiguresPanel connectionId="c-1" facts={connectionScreenFacts(platform).costFigures!} /></QueryClientProvider></MemoryRouter>)
  await vi.waitFor(async () => { await flush(); expect(host.querySelector('form')).not.toBeNull() })
  const inputs = () => [...host.querySelectorAll<HTMLInputElement>('.cs-form-grid input')]
  const button = (text: string) => [...host.querySelectorAll<HTMLButtonElement>('.cs-form-foot button')].find(item => item.textContent === text)
  const type = async (index: number, value: string) => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(inputs()[index], value)
    inputs()[index].dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
  }
  const save = async () => {
    button('Masrafları Kaydet')!.click()
    await vi.waitFor(async () => { await flush(); expect(api.sent).toHaveLength(1) })
    return api.sent[0]
  }
  return { host, inputs, button, type, save }
}

describe('Masraf Sayıları', () => {
  beforeEach(() => { api.sent = [] })
  afterEach(cleanup)

  it('shows the panel’s estimates in grey and sends only what is typed', async () => {
    const { inputs, button, type, save } = await open(none)
    expect(inputs().map(input => [input.value, input.placeholder])).toEqual([['', 'Siparişteki oran'], ['', '98,34'], ['', '13,19']])
    expect(button('Tahminlere Dön')).toBeUndefined()
    await type(0, '18,5')
    expect(await save()).toEqual({ body: { commissionRate: 18.5, cargo: null, serviceFee: null, serviceFeeRate: null, paysReturnCargo: null }, ifMatch: undefined })
    await vi.waitFor(async () => { await flush(); expect(document.body.textContent).toContain('Masraf Sayıları Kaydedildi') })
  })

  it('goes back to the estimates', async () => {
    const { inputs, button, save } = await open({ ...none, commissionRate: 18, cargo: 80, serviceFee: 10, paysReturnCargo: false, version: 3 })
    expect(inputs().map(input => input.value)).toEqual(['18', '80', '10'])
    button('Tahminlere Dön')!.click()
    await flush()
    expect(await save()).toEqual({ body: { commissionRate: null, cargo: null, serviceFee: null, serviceFeeRate: null, paysReturnCargo: null }, ifMatch: '"v3"' })
  })

  it('says that a Trendyol store without a recent cargo invoice has no estimate', async () => {
    const { inputs } = await open({ ...none, panel: { ...panel, cargo: null, cargoLearned: false } })
    expect(inputs()[1].placeholder).toBe('Son 60 günde fatura yok')
  })

  it('takes the service fee as a share where the marketplace does', async () => {
    const { host, inputs, type, save } = await open({ ...none, panel: { ...panel, cargo: null, cargoLearned: false, serviceFee: null, serviceFeeRate: 1.5 } }, 'PTTAVM')
    expect(host.textContent).toContain('Hizmet Bedeli (%)')
    expect(inputs().map(input => input.placeholder)).toEqual(['Siparişteki oran', 'Desiye göre tarife', '1,50'])
    await type(2, '1,2')
    expect((await save()).body).toMatchObject({ serviceFee: null, serviceFeeRate: 1.2 })
  })

  it('does not save a figure it cannot read, and names no order rate for Pazarama', async () => {
    const { host, inputs, button, type } = await open(none, 'PAZARAMA')
    expect(inputs()[0].placeholder).toBe('Mağazanın ortalaması')
    await type(1, '98.34')
    expect(inputs()[1].getAttribute('aria-invalid')).toBe('true')
    expect(button('Masrafları Kaydet')!.disabled).toBe(true)
    expect(host.textContent).toContain('okunamadı')
  })

  it('is read only for the other roles', async () => {
    const { inputs, button } = await open({ ...none, cargo: 80 }, 'TRENDYOL', 'OPERATIONS')
    expect(inputs().every(input => input.readOnly)).toBe(true)
    expect(button('Masrafları Kaydet')!.disabled).toBe(true)
    expect(button('Tahminlere Dön')).toBeUndefined()
  })
})
