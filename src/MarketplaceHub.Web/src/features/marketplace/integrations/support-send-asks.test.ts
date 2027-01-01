import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient } from '@tanstack/react-query'
import { setSupportView } from '../../../shared/support-view'
import { beforeOpening } from './support-send-asks'

vi.mock('../../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../../shared/api')>(),
  hubApi: vi.fn(async () => ({ following: 1200, followingWithoutPanelPrice: 4, customPrice: 30 }))
}))

const ask = async (opensItself: boolean, act: 'test' | 'activate', answer = true) => {
  const confirm = vi.fn(async (options: { message: unknown }) => { void options; return answer })
  const go = vi.fn()
  beforeOpening({ id: 'c1', opensItself }, act, confirm, new QueryClient(), go)
  const atOnce = go.mock.calls.length
  await new Promise(resolve => setTimeout(resolve, 0))
  return { atOnce, went: go.mock.calls.length, asked: confirm.mock.calls.map(([options]) => String(options.message)).join() }
}

describe('beforeOpening', () => {
  afterEach(() => setSupportView(null))

  it('goes on at once in the panel of the shop itself', async () => {
    for (const [itself, act] of [[true, 'test'], [false, 'activate']] as const) expect(await ask(itself, act)).toEqual({ atOnce: 1, went: 1, asked: '' })
  })

  it('asks in the support view before a store opens, and a refusal stops it', async () => {
    setSupportView({ tenantName: 'Örnek Butik', endsAt: '2027-01-01T13:00:00Z' })
    const opening = await ask(true, 'test')
    expect(opening).toMatchObject({ atOnce: 0, went: 1 })
    expect(opening.asked).toContain('ilk fiyat ve stok gönderimi başlar')
    const again = await ask(false, 'activate', false)
    expect(again).toMatchObject({ atOnce: 0, went: 0 })
    expect(again.asked).toContain('1.234 bedenin')
    // A store that is open already opens nothing by a test.
    expect(await ask(false, 'test')).toEqual({ atOnce: 1, went: 1, asked: '' })
  })
})
