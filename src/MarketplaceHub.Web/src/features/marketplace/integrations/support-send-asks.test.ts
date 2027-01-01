import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient } from '@tanstack/react-query'
import { setSupportView } from '../../../shared/support-view'
import { beforeOpening } from './support-send-asks'

vi.mock('../../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../../shared/api')>(),
  hubApi: vi.fn(async () => ({ following: 1200, followingWithoutPanelPrice: 4, customPrice: 30 }))
}))

const ask = async (status: string, firstSendState: string | null, act: 'test' | 'activate', answer = true) => {
  const confirm = vi.fn(async (options: { message: unknown }) => { void options; return answer })
  const go = vi.fn()
  beforeOpening({ id: 'c1', status, firstSendState }, act, confirm, new QueryClient(), go)
  const atOnce = go.mock.calls.length
  await new Promise(resolve => setTimeout(resolve, 0))
  return { atOnce, went: go.mock.calls.length, asked: confirm.mock.calls.map(([options]) => String(options.message)).join() }
}

describe('beforeOpening', () => {
  afterEach(() => setSupportView(null))

  it('goes on at once in the panel of the shop itself', async () => {
    for (const [status, act] of [['DRAFT', 'test'], ['DISABLED', 'activate']] as const) expect(await ask(status, 'ORDERS', act)).toEqual({ atOnce: 1, went: 1, asked: '' })
  })

  it('asks in the support view before a store opens, and a refusal stops it', async () => {
    setSupportView({ tenantName: 'Örnek Butik', endsAt: '2027-01-01T13:00:00Z' })
    // A new store, and one made passive before it was ever opened.
    for (const [status, act] of [['DRAFT', 'test'], ['DISABLED', 'activate']] as const) {
      const opening = await ask(status, 'ORDERS', act)
      expect(opening).toMatchObject({ atOnce: 0, went: 1 })
      expect(opening.asked).toContain('ilk fiyat ve stok gönderimi başlar')
    }
    // One that is verified but not open opens by its test as well, and one opened before goes on as it was.
    for (const [status, act] of [['VERIFIED', 'test'], ['DISABLED', 'activate']] as const) {
      const again = await ask(status, null, act, false)
      expect(again).toMatchObject({ atOnce: 0, went: 0 })
      expect(again.asked).toContain('1.234 bedenin')
    }
    // A store that is open already opens nothing by a test.
    for (const status of ['ACTIVE', 'DISABLED']) expect(await ask(status, null, 'test')).toEqual({ atOnce: 1, went: 1, asked: '' })
  })
})
