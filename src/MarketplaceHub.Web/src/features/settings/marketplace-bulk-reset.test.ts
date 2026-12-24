import { describe, expect, it } from 'vitest'
import { ApiRequestError } from '../../shared/api'
import type { ConnectionFullResetView } from '../marketplace/connection-data-reset'
import { isReauthRefusal, marketplaceResetCount, marketplaceResetTotal, partialResetMessage, progressText, runMarketplaceResets, type BulkResetProgress } from './marketplace-bulk-reset'

const view = (status: string | null, percent: number | null = null, label: string | null = null, jobId = 'j1'): ConnectionFullResetView =>
  ({ items: [], keptProducts: 0, job: status ? { jobId, status, progressLabel: label, progressPercent: percent, createdAt: '2026-11-12T10:00:00Z' } : null })

describe('marketplace bulk reset', () => {
  it('counts a connection without its product links and totals the chosen ones', () => {
    expect(marketplaceResetCount({ items: [{ scope: 'ORDERS', count: 10 }, { scope: 'PRODUCT_LINKS', count: 99 }, { scope: 'FINANCE', count: 5 }] })).toBe(15)
    expect(marketplaceResetCount(undefined)).toBeUndefined()
    expect(marketplaceResetTotal(['a', 'b'], { a: 15, b: 7, c: 100 })).toBe(22)
    expect(marketplaceResetTotal(['a', 'b'], { a: 15 })).toBeUndefined()
    expect(marketplaceResetTotal([], {})).toBe(0)
  })

  it('writes the progress in words', () => {
    expect(progressText({ state: 'running', label: 'Siparişler siliniyor', percent: 40 })).toBe('Siparişler siliniyor (%40)')
    expect(progressText({ state: 'running', label: null, percent: null })).toBe('Sıfırlama başlatıldı')
    expect(progressText({ state: 'done' })).toBe('Tamamlandı')
    expect(progressText(undefined)).toBeNull()
  })

  it('requests one connection at a time and follows each job to its end', async () => {
    const log: string[] = []
    const progress: Record<string, BulkResetProgress[]> = {}
    const polls: Record<string, ConnectionFullResetView[]> = { a: [view('LEASED', 50, 'Siparişler'), view('SUCCEEDED', 100)], b: [view('SUCCEEDED', 100, null, 'j2')] }
    const ok = await runMarketplaceResets([{ id: 'a', displayName: 'A', version: 1 }, { id: 'b', displayName: 'B', version: 2 }], {
      request: async item => { log.push(`request ${item.id}`); return view('PENDING', 0, 'Sırada', item.id === 'a' ? 'j1' : 'j2') },
      poll: async item => { log.push(`poll ${item.id}`); return polls[item.id].shift()! },
      sleep: async () => undefined,
      onProgress: (id, state) => { (progress[id] ??= []).push(state) }
    })
    expect(ok).toBe(true)
    // b is not requested before a has ended
    expect(log).toEqual(['request a', 'poll a', 'poll a', 'request b', 'poll b'])
    expect(progress.a.map(state => state.state)).toEqual(['waiting', 'running', 'running', 'done'])
    expect(progress.b.at(-1)).toEqual({ state: 'done' })
  })

  it('stops at the first failed connection and leaves the rest alone', async () => {
    const requested: string[] = []
    const progress: Record<string, BulkResetProgress> = {}
    const ok = await runMarketplaceResets([{ id: 'a', displayName: 'A', version: 1 }, { id: 'b', displayName: 'B', version: 1 }], {
      request: async item => { requested.push(item.id); return view('PENDING') },
      poll: async () => view('DEAD', 10, 'Kilit beklendi'),
      sleep: async () => undefined,
      onProgress: (id, state) => { progress[id] = state }
    })
    expect(ok).toBe(false)
    expect(requested).toEqual(['a'])
    expect(progress.a).toEqual({ state: 'failed', message: 'Sıfırlama tamamlanamadı: Kilit beklendi' })
    expect(progress.b).toEqual({ state: 'waiting' })
  })

  it('does not call a reset failed when only its state could not be read', async () => {
    const progress: Record<string, BulkResetProgress> = {}
    const requested: string[] = []
    const ok = await runMarketplaceResets([{ id: 'a', displayName: 'A', version: 1 }, { id: 'b', displayName: 'B', version: 1 }], {
      request: async item => { requested.push(item.id); return view('PENDING') }, poll: async () => { throw new Error('Sunucuya ulaşılamadı.') }, sleep: async () => undefined,
      onProgress: (id, state) => { progress[id] = state }
    })
    expect(ok).toBe(false)
    expect(requested).toEqual(['a'])
    expect(progress.a.state).toBe('unknown')
    expect(progressText(progress.a)).toBe('Durum okunamadı; silme arka planda sürüyor olabilir. İşlem Takibi’nden denetleyin.')
  })

  it('reports a refused request on its row', async () => {
    const progress: Record<string, BulkResetProgress> = {}
    const ok = await runMarketplaceResets([{ id: 'a', displayName: 'A', version: 1 }], {
      request: async () => { throw new ApiRequestError('Kayıt sürümü değişti.', 412, 'CONCURRENCY_CONFLICT') }, poll: async () => view('SUCCEEDED'), sleep: async () => undefined,
      onProgress: (id, state) => { progress[id] = state }
    })
    expect(ok).toBe(false)
    expect(progress.a).toEqual({ state: 'failed', message: 'Kayıt sürümü değişti.' })
  })
})

describe('the start of a marketplace reset', () => {
  const start = async (reason: Error) => {
    const requested: string[] = []
    const progress: Record<string, BulkResetProgress> = {}
    const ok = await runMarketplaceResets([{ id: 'a', displayName: 'A', version: 1 }, { id: 'b', displayName: 'B', version: 1 }], {
      request: async item => { requested.push(item.id); throw reason }, poll: async () => view('SUCCEEDED'), sleep: async () => undefined,
      onProgress: (id, state) => { progress[id] = state }
    })
    expect(ok).toBe(false)
    expect(requested).toEqual(['a'])
    expect(progress.b).toEqual({ state: 'waiting' })
    return progress.a
  }

  it.each([
    ['a network error', new TypeError('Failed to fetch')],
    ['the time limit of the panel', new ApiRequestError('Sunucu 90 saniye içinde yanıt vermedi.', 0, 'CLIENT_TIMEOUT')],
    // The job is saved before the answer's counts are read: a server error may follow a queued job.
    ['a server error', new ApiRequestError('Sunucu hatası.', 500, 'INTERNAL')],
    ['a repeat of a start that is still open', new ApiRequestError('Bu işlem hâlâ sürüyor.', 409, 'IDEMPOTENCY_IN_PROGRESS')],
    ['a repeat of a start whose end is not known', new ApiRequestError('Önceki isteğin sonucu bilinmiyor.', 409, 'IDEMPOTENCY_RESULT_UNKNOWN')],
    ['a refused resend of a start without an answer', Object.assign(new ApiRequestError('Çok fazla istek gönderildi.', 429, 'RATE_LIMITED'), { resent: true as const })]
  ])('whose end is not known (%s) may be running on the server', async (_name, reason) => {
    const state = await start(reason)
    expect(state.state).toBe('unknown')
    expect(progressText(state)).toBe('Durum okunamadı; silme arka planda sürüyor olabilir. İşlem Takibi’nden denetleyin.')
  })

  it.each([[403, 'PERMISSION_DENIED'], [412, 'CONCURRENCY_CONFLICT'], [409, 'CONNECTION_FULL_RESET_RUNNING']])('answered with %i stays a failed one with the server reason', async (status, code) => {
    expect(await start(new ApiRequestError('Sunucunun nedeni.', status, code))).toEqual({ state: 'failed', message: 'Sunucunun nedeni.' })
  })
})

describe('a reset run that stopped part-way', () => {
  it('names what was reset and what was not, and asks for a fresh code after a refused one', () => {
    const refused = new ApiRequestError('İkinci doğrulama kodu kabul edilmedi.', 401, 'SECOND_FACTOR_FAILED')
    expect(isReauthRefusal(refused)).toBe(true)
    expect(isReauthRefusal(new ApiRequestError('Sunucu hatası.', 500, 'INTERNAL'))).toBe(false)
    const message = partialResetMessage({ reset: ['Trendyol'], notReset: ['N11', 'Pazarama'], panelLeft: true, reason: refused })
    expect(message).toBe("Trendyol sıfırlandı. N11, Pazarama pazaryeri bağlantıları ve seçilen panel verileri sıfırlanmadı: doğrulama kabul edilmedi. Doğrulama kodu bir kez kullanılabilir; yeni kodu girip Sıfırla'ya yeniden basın, yalnız kalanlar sıfırlanır.")
  })

  it('says a reset it could not watch may still be running, apart from what was not started', () => {
    expect(partialResetMessage({ reset: ['Trendyol'], notReset: ['Pazarama'], unwatched: ['N11'], panelLeft: true, reason: new Error('x') }))
      .toBe('Trendyol sıfırlandı. N11 sıfırlamasının durumu okunamadı; silme arka planda sürüyor olabilir, İşlem Takibi’nden denetleyin. Pazarama pazaryeri bağlantısı ve seçilen panel verileri sıfırlanmadı.')
  })

  it('says the catalog cleanup was not run after the marketplaces, with the server reason', () => {
    expect(partialResetMessage({ reset: ['Trendyol'], notReset: [], panelLeft: true, reason: new Error('Sıfırlama şu an başlatılamadı.') }))
      .toBe('Trendyol sıfırlandı. Seçilen panel verileri sıfırlanmadı: Sıfırlama şu an başlatılamadı.')
  })
})
