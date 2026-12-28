import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'
import { cleanup, flush, render } from '../../../test/render'
import { OrderCostsPanel } from './OrderCostsPanel'

const empty = { cargo: null, cardPercent: null, cardFixed: null, platformPercent: null, paysReturnCargo: true, saved: false, version: 4 }
const api = vi.hoisted(() => ({ answer: {} as Record<string, unknown>, sent: [] as Array<{ body: unknown; ifMatch?: string }> }))
vi.mock('../../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../../shared/api')>(),
  hubApi: async (_path: string, init?: RequestInit) => {
    if (init?.method !== 'PUT') return api.answer
    const body = JSON.parse(String(init.body)) as Record<string, unknown>
    api.sent.push({ body, ifMatch: (init.headers as Record<string, string>)['If-Match'] })
    return { ...body, saved: true, version: 5 }
  }
}))

async function open(answer: Record<string, unknown>, role = 'OWNER') {
  api.answer = answer
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role })
  const { host } = render(<MemoryRouter><QueryClientProvider client={client}><OrderCostsPanel connectionId="c-1" /></QueryClientProvider></MemoryRouter>)
  await vi.waitFor(async () => { await flush(); expect(host.querySelector('form')).not.toBeNull() })
  const save = () => host.querySelector<HTMLButtonElement>('.cs-form-foot button')!
  const type = async (index: number, value: string) => {
    const input = host.querySelectorAll<HTMLInputElement>('.cs-form-grid input')[index]
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
  }
  return { client, host, save, type }
}

describe('Sipariş Masrafları', () => {
  beforeEach(() => { api.sent = [] })
  afterEach(cleanup)

  it('asks for every cost before it saves, and an empty one is not 0', async () => {
    const { host, save, type } = await open(empty)
    expect(save().disabled).toBe(true)
    expect(host.textContent).toContain('Shopify siparişlerinin kârı hesaplanmaz')
    await type(0, '80'); await type(1, '3,5'); await type(2, '0')
    expect(save().disabled).toBe(true)
    await type(3, '1')
    expect(host.textContent?.replaceAll(' ', ' ')).toContain('siparişten ₺80,00 kargo ve ₺45,00 kesinti düşülür')
    save().click()
    await vi.waitFor(async () => { await flush(); expect(api.sent).toHaveLength(1) })
    expect(api.sent[0]).toEqual({ body: { cargo: 80, cardPercent: 3.5, cardFixed: 0, platformPercent: 1, paysReturnCargo: true }, ifMatch: '"v4"' })
    await vi.waitFor(async () => { await flush(); expect(document.body.textContent).toContain('Sipariş Masrafları Kaydedildi') })
  })

  it('refuses a figure it cannot read and rates that take the whole sale', async () => {
    const { host, save, type } = await open({ ...empty, cargo: 120, cardPercent: 4.29, cardFixed: 0.25, platformPercent: 2 })
    expect(save().disabled).toBe(false)
    await type(1, '4.29')
    expect(save().disabled).toBe(true)
    await type(1, '98')
    expect(save().disabled).toBe(true)
    expect(host.textContent).toContain('toplamı %100’den küçük olmalı')
  })

  it('keeps what is being typed when only the version moved, and saves against the new one', async () => {
    const { client, host, save, type } = await open({ ...empty, cargo: 120, cardPercent: 4.29, cardFixed: 0.25, platformPercent: 2 })
    await type(0, '95')
    api.answer = { ...api.answer, version: 9 }
    await client.invalidateQueries({ queryKey: queryKeys.orderCosts('c-1') })
    await new Promise(resolve => setTimeout(resolve, 20))
    await flush()
    expect(host.querySelector<HTMLInputElement>('.cs-form-grid input')!.value).toBe('95')
    save().click()
    await vi.waitFor(async () => { await flush(); expect(api.sent).toHaveLength(1) })
    expect(api.sent[0]).toMatchObject({ body: { cargo: 95 }, ifMatch: '"v9"' })
  })

  it('only shows the costs to a role that may not change them', async () => {
    const { host, save } = await open({ ...empty, cargo: 120, cardPercent: 4.29, cardFixed: 0.25, platformPercent: 2 }, 'OPERATOR')
    expect(save().disabled).toBe(true)
    expect(host.querySelector<HTMLInputElement>('.cs-form-grid input')!.readOnly).toBe(true)
  })
})
