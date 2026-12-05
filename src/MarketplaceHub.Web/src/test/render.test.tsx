import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query'
import { afterEach, describe, expect, it } from 'vitest'
import { busyExcept, cleanup, render, settleWhileBusy } from './render'

afterEach(cleanup)

describe('settleWhileBusy', () => {
  it('returns only after the page has drawn the last answer, not the moment the client turns quiet', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    function Answer() {
      const query = useQuery({ queryKey: ['answer'], queryFn: async () => { await new Promise(resolve => setTimeout(resolve, 5)); return 'in' } })
      return <p>{query.data ?? 'waiting'}</p>
    }
    const { host } = render(<QueryClientProvider client={client}><Answer /></QueryClientProvider>)
    await settleWhileBusy(client, 0)
    expect(host.textContent).toBe('in')
  })
})

describe('busyExcept', () => {
  it('leaves the held queries and mutations out of the busy count and counts the rest', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    let answer: (value: string) => void = () => undefined
    void client.fetchQuery({ queryKey: ['held', 1], queryFn: () => new Promise<string>(() => undefined) })
    void client.fetchQuery({ queryKey: ['other'], queryFn: () => new Promise<string>(resolve => { answer = resolve }) })
    const held = client.getMutationCache().build(client, { mutationKey: ['send'], mutationFn: () => new Promise(() => undefined) })
    void held.execute(undefined)
    const busy = busyExcept(client, { queries: [{ queryKey: ['held'] }], mutations: [{ mutationKey: ['send'] }] })

    expect(client.isFetching()).toBe(2)
    expect(busy.isFetching()).toBe(1)
    expect(client.isMutating()).toBe(1)
    expect(busy.isMutating()).toBe(0)

    answer('in')
    await settleWhileBusy(busy, 1, 1)
    expect(busy.isFetching()).toBe(0)
    expect(client.isFetching()).toBe(1)
  })

  it('lets settleWhileBusy end while a held request still hangs', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    void client.fetchQuery({ queryKey: ['held'], queryFn: () => new Promise<string>(() => undefined) })
    const started = Date.now()
    await settleWhileBusy(busyExcept(client, { queries: [{ queryKey: ['held'] }] }), 1, 1, 2000)
    expect(Date.now() - started).toBeLessThan(1000)
  })
})
