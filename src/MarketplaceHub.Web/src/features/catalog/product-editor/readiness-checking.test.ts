import { QueryClient, QueryObserver, onlineManager } from '@tanstack/react-query'
import { afterEach, describe, expect, it } from 'vitest'
import { answerAwaited, checkingReason, waitsForConnection } from './readiness-checking'

const key = ['readiness', 'q']
let release: Array<(value: string) => void> = []
let refuse: Array<(error: Error) => void> = []
const ask = () => new Promise<string>((resolve, reject) => { release.push(resolve); refuse.push(reject) })
const flush = () => new Promise(resolve => setTimeout(resolve, 5))

afterEach(() => { onlineManager.setOnline(true); release = []; refuse = [] })

async function answered() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const observer = new QueryObserver(client, { queryKey: key, queryFn: ask })
  observer.subscribe(() => undefined)
  expect(answerAwaited(client, key, observer.getCurrentResult())).toBe(true)
  release[0]('READY'); await flush()
  const awaited = () => answerAwaited(client, key, observer.getCurrentResult())
  expect(awaited()).toBe(false)
  return { client, observer, awaited }
}

describe('an answer the publication goes by', () => {
  it('is not awaited while the same question is read again in the background', async () => {
    const { observer, awaited } = await answered()
    void observer.refetch(); await flush()
    expect(observer.getCurrentResult().isFetching).toBe(true)
    expect(awaited()).toBe(false)
  })

  it('is awaited once something saved made it out of date', async () => {
    const { client, observer, awaited } = await answered()
    void client.invalidateQueries({ queryKey: key }); await flush()
    expect(observer.getCurrentResult().isFetching).toBe(true)
    expect(awaited()).toBe(true)
    release[1]('READY'); await flush()
    expect(awaited()).toBe(false)
  })

  it('is awaited while a failed read is tried again', async () => {
    const { observer, awaited } = await answered()
    void observer.refetch(); await flush()
    refuse[1](new Error('x')); await flush()
    void observer.refetch(); await flush()
    expect(awaited()).toBe(true)
  })

  it('waits for the connection, not for a running check, while offline', async () => {
    const { client, observer, awaited } = await answered()
    onlineManager.setOnline(false)
    void client.invalidateQueries({ queryKey: key }); await flush()
    expect(awaited()).toBe(true)
    expect(waitsForConnection(awaited(), observer.getCurrentResult())).toBe(true)
  })
})

it('names the missing connection before a running check, and nothing when no chosen store waits', () => {
  expect(checkingReason([undefined])).toBeNull()
  expect(checkingReason(['checking'])!.text).toBe('Seçilen platformların yayın kontrolü sürüyor.')
  expect(checkingReason(['checking', 'offline'])!.text).toBe('İnternet bağlantısı yok; bağlantı gelince yayın kontrolü kendiliğinden sürer.')
})
