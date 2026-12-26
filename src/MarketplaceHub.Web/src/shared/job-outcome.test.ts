import { describe, expect, it, vi } from 'vitest'
import { followJobOutcomes, groupedOutcomeFeedback, incompleteResultCode, saleStatusUnconfirmedSuffix, unknownResultWords, jobOutcome, jobOutcomeFeedback, locative, outcomeTarget, reportedRefusal, type FollowedJob, type FollowedJobDetail, type JobOutcomeFeedback } from './job-outcome'
import { jobOutcomeNotification } from './job-outcome-notice'
import { jobOutcomeReport } from './job-outcome-report'

// node:fs without @types/node; the URL is built from a variable so the bundler does not turn it into an asset address.
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
const testFileUrl = import.meta.url

describe('many jobs of one press (Toplu Yayın, a store-wide push)', () => {
  const jobs: FollowedJob[] = [
    { jobId: 'a', platformName: 'Trendyol', what: 'ürün', label: 'Elbise' },
    { jobId: 'b', platformName: 'Trendyol', what: 'ürün', label: 'Gömlek' },
    { jobId: 'c', platformName: 'n11', what: 'ürün', label: 'Etek' },
    { jobId: 'd', platformName: 'n11', what: 'ürün', label: 'Ceket' }
  ]
  const one = (status: string, summary: string | null = null): FollowedJobDetail => ({ job: { id: 'x', status, lastErrorCode: null, lastErrorSummary: summary } })

  it('counts each marketplace by outcome and names the refused records with their reasons', () => {
    const outcomes = [
      jobOutcome(jobs[0], one('SUCCEEDED')),
      jobOutcome(jobs[1], one('BLOCKED', 'Desi eksik: GM-1 varyantına desi girin.')),
      jobOutcome(jobs[2], one('SUCCEEDED')),
      jobOutcome(jobs[3], one('LEASED'))
    ]
    expect(groupedOutcomeFeedback(jobs, outcomes, '2 Platforma')).toEqual({
      title: '2 Platforma Kısmen Aktarıldı', kind: 'warning', settled: false,
      lines: ['Trendyol: 1 ürün aktarıldı, 1 ürün aktarılamadı.', 'n11: 1 ürün aktarıldı, 1 ürün sürüyor.', 'Trendyol (Gömlek): Desi eksik: GM-1 varyantına desi girin.']
    })
  })

  it('reads the jobs in one call and never calls a running batch a success', async () => {
    const asked: string[][] = []
    let round = 0
    let time = 0
    const last = await followJobOutcomes(jobs, '2 Platforma', () => undefined, {
      now: () => (time += 1000), sleep: async () => undefined,
      readJobs: async ids => { asked.push([...ids]); round++; return new Map(ids.map(id => [id, one(round > 1 ? 'SUCCEEDED' : 'LEASED')])) },
      summarize: outcomes => groupedOutcomeFeedback(jobs, outcomes, '2 Platforma')
    })
    expect(asked[0]).toEqual(['a', 'b', 'c', 'd'])
    expect(round).toBe(2)
    expect(last).toMatchObject({ title: '2 Platforma Aktarıldı', kind: 'success', lines: ['Trendyol: 2 ürün aktarıldı.', 'n11: 2 ürün aktarıldı.'] })
  })
})

// L37-01: from four jobs on the variants left out were not named and the end read as done.
it('reads a few ended jobs one by one for the variants left out', async () => {
  const jobs: FollowedJob[] = ['a', 'b', 'c', 'd'].map(jobId => ({ jobId, platformName: 'Hepsiburada', what: 'ürün bilgisi' }))
  vi.stubGlobal('fetch', vi.fn(async (url: string) => Response.json(url.includes('/jobs?ids=') ? jobs.map(job => ({ ...detail('SUCCEEDED').job, id: job.jobId }))
    : detail('SUCCEEDED', {}, url.endsWith('/jobs/b') ? [variant('RYP1', 'SENT'), variant('RYP2', 'NOT_SENT', 'Desi eksik')] : []))))
  const last = await followJobOutcomes(jobs, 'Hepsiburada', () => undefined, { sleep: async () => undefined })
  vi.unstubAllGlobals()
  expect(last.kind).not.toBe('success')
  expect(last.lines.join(' ')).toContain('RYP2: Desi eksik')
})

// L37-01: over twenty jobs no detail was read at all, so the variants left out were never said.
it('reads many ended jobs a few at a time, and says how many stayed unread', async () => {
  const jobs: FollowedJob[] = Array.from({ length: 203 }, (_, at) => ({ jobId: `n${at}`, platformName: 'Hepsiburada', what: 'ürün bilgisi' }))
  let open = 0
  let most = 0
  let single = 0
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url.includes('/jobs?ids=')) return Response.json(url.split('ids=')[1].split('&')[0].split(',').map(id => ({ ...detail('SUCCEEDED').job, id })))
    single++
    most = Math.max(most, ++open)
    await new Promise(resolve => setTimeout(resolve, 0))
    open--
    return Response.json(detail('SUCCEEDED', {}, url.endsWith('/jobs/n30') ? [variant('RYP1', 'SENT'), variant('RYP2', 'NOT_SENT', 'Desi eksik')] : []))
  }))
  const last = await followJobOutcomes(jobs, 'Hepsiburada', () => undefined, { sleep: async () => undefined })
  vi.unstubAllGlobals()
  expect(single).toBe(200)
  expect(most).toBe(4)
  expect(last.lines.join(' ')).toContain('RYP2: Desi eksik')
  expect(last.lines.at(-1)).toContain('3 işin varyant ayrıntısı okunmadı')
})

const trendyol: FollowedJob = { jobId: 'j1', platformName: 'Trendyol', what: 'ürün bilgisi' }
const detail = (status: string, extra: Partial<FollowedJobDetail['job']> = {}, items: NonNullable<FollowedJobDetail['variantResults']>['items'] = []): FollowedJobDetail => ({
  job: { id: 'j1', status, lastErrorCode: null, lastErrorSummary: null, ...extra },
  variantResults: { source: items.length ? 'RECORDED' : 'NONE', items }
})
const variant = (stockCode: string, status: string, reason: string | null = null) => ({ barcode: null, stockCode, status, reason })

describe('the result of a followed marketplace job', () => {
  it('reads a finished job as transferred', () => {
    expect(jobOutcome(trendyol, detail('SUCCEEDED'))).toEqual({ state: 'succeeded', line: 'Trendyol: ürün bilgisi aktarıldı.' })
  })

  // RYP003T, 7 Nov 2026: the update stopped for review 1.3 s after a success toast.
  it('reads a job stopped for review with its plain reason, never as a success', () => {
    const outcome = jobOutcome(trendyol, detail('MANUAL_REVIEW', { lastErrorCode: 'PRODUCT_UPDATE_STATE_INCOMPLETE', lastErrorSummary: 'Bu ürünün pazaryeri kaydı panelde eksik; güncelleme pazaryerine gönderilmedi.' }))
    expect(outcome.state).toBe('review')
    expect(outcome.line).toBe('Trendyol: inceleme bekliyor — Bu ürünün pazaryeri kaydı panelde eksik; güncelleme pazaryerine gönderilmedi.')
    expect(jobOutcomeFeedback([outcome], 'Trendyol’a')).toMatchObject({ title: 'İnceleme Bekliyor', kind: 'warning', settled: true })
  })

  it('names the refused variants and their reasons, and a partial result is not a success', () => {
    const outcome = jobOutcome(trendyol, detail('SUCCEEDED', {}, [variant('RYP003T-T17', 'SENT'), variant('RYP003T-T18', 'SENT'), variant('RYP003T-T20', 'APPROVED'), variant('RYP003T-T19', 'REJECTED', 'Desi eksik.')]))
    expect(outcome).toMatchObject({ state: 'partial', line: 'Trendyol: 3 varyant aktarıldı, 1 varyant aktarılamadı — RYP003T-T19: Desi eksik.', reason: 'RYP003T-T19: Desi eksik' })
    expect(jobOutcomeFeedback([outcome], 'Trendyol’a')).toMatchObject({ title: 'Trendyol’a Kısmen Aktarıldı', kind: 'warning' })
  })

  it('counts the variants left out as already live as live, not refused (RYP006: the missing colour sent)', () => {
    const live = (code: string) => variant(code, 'NOT_SENT', 'Daha önceki bir yayınla zaten yayında; bu gönderime alınmadı.')
    const outcome = jobOutcome(trendyol, detail('SUCCEEDED', {}, [live('RYP006-01'), live('RYP006-02'), variant('RYP006-19', 'SENT'), variant('RYP006-20', 'SENT')]))
    expect(outcome).toMatchObject({ state: 'succeeded', line: 'Trendyol: 2 varyant aktarıldı; 2 varyant zaten yayında.' })
    const mixed = jobOutcome(trendyol, detail('SUCCEEDED', {}, [live('RYP006-01'), variant('RYP006-19', 'SENT'), variant('RYP006-21', 'NOT_SENT', 'Desi eksik.')]))
    expect(mixed.line).toBe('Trendyol: 1 varyant aktarıldı; 1 varyant zaten yayında, 1 varyant aktarılamadı — RYP006-21: Desi eksik.')
  })

  it('counts a variant left out while the marketplace reviews it as waiting, not refused (L37-04)', () => {
    const waiting = variant('RYP006-02', 'NOT_SENT', 'Pazaryerinde onay bekliyor; bu gönderime alınmadı.')
    expect(jobOutcome(trendyol, detail('SUCCEEDED', {}, [waiting, variant('RYP006-19', 'SENT')])))
      .toEqual({ state: 'succeeded', line: 'Trendyol: 1 varyant aktarıldı; 1 varyant onay bekliyor.' })
    const mixed = jobOutcome(trendyol, detail('SUCCEEDED', {}, [waiting, variant('RYP006-19', 'SENT'), variant('RYP006-21', 'NOT_SENT', 'Desi eksik.')]))
    expect(mixed.line).toBe('Trendyol: 1 varyant aktarıldı; 1 varyant onay bekliyor, 1 varyant aktarılamadı — RYP006-21: Desi eksik.')
  })

  it('never says "aktarıldı" when every variant was left out (L37-04)', () => {
    const waiting = variant('RYP006-02', 'NOT_SENT', 'Pazaryerinde onay bekliyor; bu gönderime alınmadı.')
    const live = variant('RYP006-19', 'NOT_SENT', 'Daha önceki bir yayınla zaten yayında; bu gönderime alınmadı.')
    const outcome = jobOutcome(trendyol, detail('SUCCEEDED', {}, [waiting, live]))
    expect(outcome).toEqual({ state: 'none', line: 'Trendyol: 1 varyant zaten yayında, 1 varyant onay bekliyor; yeni gönderim yapılmadı.' })
    expect(jobOutcomeFeedback([outcome], 'Trendyol’a')).toMatchObject({ title: 'Yeni Gönderim Yapılmadı', kind: 'info', settled: true })
    expect(jobOutcomeReport([outcome], [{ ...trendyol, card: 'Siyah' }]).blocks).toEqual([{ name: 'Trendyol', status: undefined, rows: [{ text: '1 varyant zaten yayında, 1 varyant onay bekliyor; yeni gönderim yapılmadı.' }] }])
  })

  it('never reads a job as done while the last send of a variant it left out has no answer (L37-04)', () => {
    const unanswered = variant('RYP006-02', 'NOT_SENT', 'Önceki gönderiminin sonucu bilinmiyor; bu gönderime alınmadı.')
    const outcome = jobOutcome(trendyol, detail('SUCCEEDED', {}, [unanswered, variant('RYP006-19', 'SENT')]))
    expect(outcome).toEqual({ state: 'review', line: 'Trendyol: 1 varyant aktarıldı; 1 varyantın önceki gönderim sonucu bilinmiyor.' })
    expect(jobOutcomeFeedback([outcome], 'Trendyol’a')).toMatchObject({ title: 'İnceleme Bekliyor', kind: 'warning', settled: true })
  })

  it('reads a blocked job as not transferred, and a variant without a reason says so', () => {
    expect(jobOutcome(trendyol, detail('BLOCKED', { lastErrorSummary: 'Trendyol ürünü reddetti: kategori kapalı.' })).line).toBe('Trendyol: aktarılamadı — Trendyol ürünü reddetti: kategori kapalı.')
    expect(jobOutcome(trendyol, detail('SUCCEEDED', {}, [variant('A-1', 'REJECTED')])).line).toBe('Trendyol: aktarılamadı — A-1: neden bildirilmedi.')
  })

  it('keeps a retry after an error as scheduled and an unreadable job as unknown', () => {
    const scheduled = jobOutcome(trendyol, detail('RETRY_SCHEDULED', { lastErrorSummary: 'Trendyol istek sınırına ulaşıldı.', nextRetryAt: null }))
    expect(scheduled).toMatchObject({ state: 'scheduled', line: 'Trendyol: sırada — Trendyol istek sınırına ulaşıldı.' })
    expect(jobOutcomeFeedback([scheduled], 'Trendyol’a')).toMatchObject({ title: 'Aktarım Sırada', kind: 'info', settled: false })
    const unknown = jobOutcome(trendyol, null)
    expect(unknown.state).toBe('unknown')
    expect(jobOutcomeFeedback([unknown], 'Trendyol’a')).toMatchObject({ title: 'Sonuç Henüz Bilinmiyor', kind: 'info' })
  })

  it('titles the toast by the marketplaces it covers', () => {
    expect(outcomeTarget([trendyol])).toBe('Trendyol’a')
    expect(outcomeTarget([{ ...trendyol, platformName: 'Hepsiburada' }])).toBe('Hepsiburada’ya')
    expect(outcomeTarget([{ ...trendyol, platformName: 'n11' }])).toBe('n11’e')
    expect(outcomeTarget([{ ...trendyol, platformName: 'PttAVM' }])).toBe('PttAVM’ye')
    expect(outcomeTarget([{ ...trendyol, platformName: 'Shopify' }])).toBe('Shopify’a')
    expect(outcomeTarget([trendyol, { ...trendyol, platformName: 'n11' }])).toBe('2 Platforma')
    expect(jobOutcomeFeedback([jobOutcome(trendyol, detail('SUCCEEDED'))], 'Trendyol’a')).toEqual({ title: 'Trendyol’a Aktarıldı', kind: 'success', lines: ['Trendyol: ürün bilgisi aktarıldı.'], settled: true })
  })
})

describe('following the jobs of one press', () => {
  const clock = () => {
    let time = 0
    return { now: () => time, sleep: async (ms: number) => { time += ms } }
  }

  it('turns "Aktarım Başladı" into the failure as soon as the job stops', async () => {
    const statuses = ['LEASED', 'MANUAL_REVIEW']
    const updates: Array<[JobOutcomeFeedback, boolean]> = []
    await followJobOutcomes([trendyol], 'Trendyol’a', (feedback, interim) => updates.push([feedback, interim]), {
      ...clock(), readJob: async () => detail(statuses.shift() ?? 'MANUAL_REVIEW', { lastErrorSummary: 'Desi eksik: RYP003T-T19 varyantına desi girin.' })
    })
    expect(updates).toHaveLength(1)
    expect(updates[0][1]).toBe(false)
    expect(updates[0][0]).toMatchObject({ title: 'İnceleme Bekliyor', kind: 'warning' })
  })

  it('says the transfer is still running after the short wait, then gives the result when it comes', async () => {
    let reads = 0
    const updates: Array<[JobOutcomeFeedback, boolean]> = []
    await followJobOutcomes([trendyol], 'Trendyol’a', (feedback, interim) => updates.push([feedback, interim]), {
      ...clock(), shortWaitMs: 3000, pollMs: 1000, slowPollMs: 5000,
      readJob: async () => detail(++reads > 6 ? 'SUCCEEDED' : 'LEASED')
    })
    expect(updates.map(([feedback, interim]) => [feedback.title, interim])).toEqual([['Aktarım Sürüyor', true], ['Trendyol’a Aktarıldı', false]])
    expect(updates[0][0].lines).toEqual(['Trendyol: ürün bilgisi aktarımı sürüyor; sonuç gelince bildirilecek.'])
  })

  it('leaves a job that never settled unknown, never a success', async () => {
    const updates: Array<[JobOutcomeFeedback, boolean]> = []
    const last = await followJobOutcomes([trendyol], 'Trendyol’a', (feedback, interim) => updates.push([feedback, interim]), {
      ...clock(), shortWaitMs: 2000, longWaitMs: 10_000, pollMs: 1000, slowPollMs: 5000, readJob: async () => detail('LEASED')
    })
    expect(last.title).toBe('Sonuç Henüz Bilinmiyor')
    expect(last.kind).toBe('info')
    expect(last.lines[0]).toContain('sonucu henüz bilinmiyor')
    expect(updates.at(-1)?.[1]).toBe(false)
  })

  it('reads a job that cannot be read as unknown and keeps following it', async () => {
    let reads = 0
    const last = await followJobOutcomes([trendyol], 'Trendyol’a', () => undefined, {
      ...clock(), readJob: async () => { if (++reads < 3) throw new Error('ağ hatası'); return detail('SUCCEEDED') }
    })
    expect(last.title).toBe('Trendyol’a Aktarıldı')
  })
})

describe('the colour cards of one model are one product in the result', () => {
  const colours = ['Siyah', 'Bordo', 'Lacivert']
  const cards = (platform: string): FollowedJob[] => colours.map((card, index) => ({ jobId: `${platform}${index}`, platformName: platform, what: 'ürün', card }))
  const job = (status: string, summary: string | null = null): FollowedJobDetail => ({ job: { id: 'x', status, lastErrorCode: null, lastErrorSummary: summary } })
  const feedback = (jobs: FollowedJob[], statuses: Array<[string, string?]>) =>
    jobOutcomeFeedback(jobs.map((item, index) => jobOutcome(item, job(statuses[index][0], statuses[index][1] ?? null))), outcomeTarget(jobs), jobs)

  it('says the product went through once when every colour did', () => {
    expect(feedback(cards('Shopify'), [['SUCCEEDED'], ['SUCCEEDED'], ['SUCCEEDED']]))
      .toMatchObject({ title: 'Shopify’a Aktarıldı', kind: 'success', lines: ['Ürün Shopify’a 3 renk ile aktarıldı.'] })
  })

  it('names only the failed colours when some went through', () => {
    expect(feedback(cards('Shopify'), [['SUCCEEDED'], ['BLOCKED', 'Kategori eksik.'], ['BLOCKED', 'Kategori eksik.']]))
      .toMatchObject({ title: 'Shopify’a Kısmen Aktarıldı', kind: 'warning', lines: ['Bordo ve Lacivert aktarılamadı: Kategori eksik.'] })
  })

  it('says the reason once when every colour failed', () => {
    expect(feedback(cards('Trendyol'), [['BLOCKED', 'Marka yok.'], ['BLOCKED', 'Marka yok.'], ['BLOCKED', 'Marka yok.']]))
      .toMatchObject({ title: 'Trendyol’a Aktarılamadı', kind: 'error', lines: ['Ürün Trendyol’a aktarılamadı: Marka yok.'] })
  })

  it('keeps the platform name on a colour line when several marketplaces are followed', () => {
    const jobs = [...cards('Shopify'), ...cards('n11')]
    const result = feedback(jobs, [['SUCCEEDED'], ['SUCCEEDED'], ['SUCCEEDED'], ['SUCCEEDED'], ['BLOCKED', 'Desi eksik.'], ['SUCCEEDED']])
    expect(result.lines).toEqual(['Ürün Shopify’a 3 renk ile aktarıldı.', 'n11: Bordo aktarılamadı: Desi eksik.'])
  })

  it('says a running model once', () => {
    expect(feedback(cards('Shopify'), [['LEASED'], ['LEASED'], ['SUCCEEDED']]).lines).toEqual(['Shopify: ürün aktarımı sürüyor; sonuç gelince bildirilecek.'])
  })
})

describe('the colour cards of one model in an update', () => {
  const jobs: FollowedJob[] = ['Siyah', 'Bordo'].map((card, index) => ({ jobId: `u${index}`, platformName: 'Trendyol', what: 'ürün bilgisi', card, update: true }))
  const run = (statuses: Array<[
    string,
    string | null
  ]>) => jobOutcomeFeedback(
    jobs.map((item, index) => jobOutcome(item, { job: { id: 'x', status: statuses[index][0], lastErrorCode: null, lastErrorSummary: statuses[index][1] } })),
    outcomeTarget(jobs),
    jobs
  )

  it('says the product was updated once, names only the failed colours, or the reason once', () => {
    expect(run([['SUCCEEDED', null], ['SUCCEEDED', null]]).lines).toEqual(['Ürün Trendyol’da 2 renk ile güncellendi.'])
    expect(run([['SUCCEEDED', null], ['BLOCKED', 'Desi eksik.']])).toMatchObject({ kind: 'warning', lines: ['Bordo güncellenemedi: Desi eksik.'] })
    expect(run([['BLOCKED', 'Kota doldu.'], ['BLOCKED', 'Kota doldu.']])).toMatchObject({ kind: 'error', lines: ['Ürün Trendyol’da güncellenemedi: Kota doldu.'] })
  })

  it('reads the locative of each marketplace name', () => {
    expect(['Trendyol', 'N11', 'Hepsiburada', 'Pazarama', 'PttAVM', 'Shopify'].map(locative)).toEqual(['Trendyol’da', 'N11’de', 'Hepsiburada’da', 'Pazarama’da', 'PttAVM’de', 'Shopify’da'])
  })
})

describe('titles of an update press', () => {
  const upd: FollowedJob[] = [{ jobId: 'a', platformName: 'Trendyol', what: 'ürün bilgisi', update: true }]
  const pub: FollowedJob[] = [{ jobId: 'a', platformName: 'Trendyol', what: 'ürün' }]
  const titleOf = (jobs: FollowedJob[], status: string) => jobOutcomeFeedback(jobs.map(item => jobOutcome(item, { job: { id: 'x', status, lastErrorCode: null, lastErrorSummary: 'Neden.' } })), outcomeTarget(jobs), jobs)

  it('says güncellendi for updates and keeps the publish titles', () => {
    expect(titleOf(upd, 'SUCCEEDED').title).toBe('Güncellendi')
    expect(titleOf(upd, 'BLOCKED')).toMatchObject({ title: 'Trendyol’da Güncellenemedi', kind: 'error' })
    expect(titleOf(pub, 'SUCCEEDED').title).toBe('Trendyol’a Aktarıldı')
    expect(titleOf(pub, 'BLOCKED').title).toBe('Trendyol’a Aktarılamadı')
  })

  it('says kısmen güncellendi when some colours went through', () => {
    const jobs: FollowedJob[] = [{ ...upd[0], card: 'Siyah' }, { ...upd[0], jobId: 'b', card: 'Bordo' }]
    const result = jobOutcomeFeedback(
      [jobOutcome(jobs[0], { job: { id: 'x', status: 'SUCCEEDED', lastErrorCode: null, lastErrorSummary: null } }), jobOutcome(jobs[1], { job: { id: 'y', status: 'BLOCKED', lastErrorCode: null, lastErrorSummary: 'Neden.' } })],
      outcomeTarget(jobs),
      jobs
    )
    expect(result).toMatchObject({ title: 'Trendyol’da Kısmen Güncellendi', kind: 'warning' })
  })
})

describe('an update replaced by a newer one', () => {
  const jobs: FollowedJob[] = ['Siyah', 'Bordo'].map((card, index) => ({ jobId: `r${index}`, platformName: 'Trendyol', what: 'ürün adı', card, update: true }))
  const replacedJob = { id: 'x', status: 'BLOCKED', lastErrorCode: 'PRODUCT_UPDATE_SUPERSEDED', lastErrorSummary: 'Bu ürün için daha yeni bir güncelleme başlatıldığı için bu eski güncelleme gönderilmedi; geçerli olan yenisidir.' }
  const ok = { id: 'y', status: 'SUCCEEDED', lastErrorCode: null, lastErrorSummary: null }

  it('is a quiet info note, not an error', () => {
    const result = jobOutcomeFeedback(jobs.map(item => jobOutcome(item, { job: replacedJob })), outcomeTarget(jobs), jobs)
    expect(result).toMatchObject({ kind: 'info', settled: true, lines: ['Daha yeni güncelleme bunun yerine gönderildi; sonuç onunla bildirilecek.'] })
  })

  it('does not count against cards that went through', () => {
    const result = jobOutcomeFeedback([jobOutcome(jobs[0], { job: ok }), jobOutcome(jobs[1], { job: replacedJob })], outcomeTarget(jobs), jobs)
    expect(result).toMatchObject({ kind: 'success', lines: ['Ürün Trendyol’da güncellendi.'] })
  })

  it('says a running update as güncellemesi, not aktarımı', () => {
    expect(jobOutcome(jobs[0], { job: { id: 'z', status: 'LEASED', lastErrorCode: null, lastErrorSummary: null } }).line).toBe('Trendyol: ürün adı güncellemesi sürüyor; sonuç gelince bildirilecek.')
  })
})

// 13 Dec 2026 (SLR007): Hepsiburada answered MEDIA REJECTED for an update it applied. The server reads the answer again
// and leads the job's text with "Hepsiburada ret bildirdi"; the toast says that, never "Güncellenemedi".
describe('a refusal Hepsiburada reported and the panel reads again', () => {
  const pending = "Hepsiburada ret bildirdi (tüm varyantlar); sonuç +15 dk ve +1 sa'te yeniden okunacak. Reddedilen: SLR007-1 (MEDIA: 3. görsel)"
  const unchanged = 'Hepsiburada ret bildirdi (tüm varyantlar); yeniden okumalarda değişmedi. Reddedilen: SLR007-1 (MEDIA: 3. görsel)'
  const blocked = (summary: string): FollowedJobDetail => ({ job: { id: 'x', status: 'BLOCKED', lastErrorCode: 'PRODUCT_UPDATE_REJECTED', lastErrorSummary: summary } })
  const job: FollowedJob = { jobId: 'x', platformName: 'Hepsiburada', what: 'ürün bilgisi', update: true }

  it('reads the sub-line from the job text, and nothing from any other text', () => {
    expect(reportedRefusal(pending)).toEqual({ note: "Sonuç +15 dk ve +1 sa'te yeniden okunacak" })
    expect(reportedRefusal(unchanged)).toEqual({ note: 'Hepsiburada ret bildirdi; yeniden okumalarda değişmedi' })
    expect(reportedRefusal('Hepsiburada ret bildirdi (tüm varyantlar); Hepsiburada hâlâ inceliyor; yeniden okumalarda sonuçlanmadı. Reddedilen: S (MEDIA)'))
      .toEqual({ note: 'Hepsiburada ret bildirdi; Hepsiburada hâlâ inceliyor; yeniden okumalarda sonuçlanmadı' })
    expect(reportedRefusal('Hepsiburada ret bildirdi (bazı varyantlar); 1 varyantı sonradan onayladı (ret 14 Aralık 10:00, onay okundu 14 Aralık 11:00). Reddedilen: B (DISPATCH)'))
      .toEqual({ note: 'Hepsiburada ret bildirdi; 1 varyantı sonradan onayladı (ret 14 Aralık 10:00, onay okundu 14 Aralık 11:00)' })
    expect(reportedRefusal('Hepsiburada ürün güncellemesindeki tüm varyantlar reddedildi.')).toBeUndefined()
    expect(reportedRefusal(null)).toBeUndefined()
  })

  it('is titled as Hepsiburada\'s report, a warning, while it is read again', () => {
    const outcome = jobOutcome(job, blocked(pending))
    expect(outcome.line).toBe("Hepsiburada: ret bildirdi — Reddedilen: SLR007-1 (MEDIA: 3. görsel). Sonuç +15 dk ve +1 sa'te yeniden okunacak.")
    const feedback = jobOutcomeFeedback([outcome], 'Hepsiburada’ya', [job])
    expect(feedback).toMatchObject({ title: 'Hepsiburada Ret Bildirdi', kind: 'warning', settled: true })
  })

  it('keeps the plain failure for any other refusal', () => {
    const feedback = jobOutcomeFeedback([jobOutcome(job, blocked('Hepsiburada ürün güncellemesindeki tüm varyantlar reddedildi.'))], 'Hepsiburada’ya', [job])
    expect(feedback).toMatchObject({ title: 'Hepsiburada’da Güncellenemedi', kind: 'error' })
  })

  it('names the colour cards with Hepsiburada\'s report and the sub-line', () => {
    const cards = ['Bej', 'Siyah'].map(name => ({ ...job, jobId: name, card: name, colours: 2 }))
    const feedback = jobOutcomeFeedback(cards.map(card => jobOutcome(card, blocked(unchanged))), 'Hepsiburada’ya', cards)
    expect(feedback.title).toBe('Hepsiburada Ret Bildirdi')
    expect(feedback.lines[0]).toMatch(/^Hepsiburada ret bildirdi: .+\. Hepsiburada ret bildirdi; yeniden okumalarda değişmedi\.$/u)
  })
})

describe('a job that ended without learning its result (L92-1)', () => {
  const unknown = (code: string, items: Parameters<typeof detail>[2] = []) => jobOutcome({ ...trendyol, what: 'ürün' }, detail('SUCCEEDED', { lastErrorCode: code }, items))

  it('is said as sent with an unknown result, never as transferred, a waiting variant included', () => {
    for (const code of [incompleteResultCode, `PAZARAMA${saleStatusUnconfirmedSuffix}`]) {
      const outcome = unknown(code, [variant('A', 'SENT'), variant('B', 'PENDING')])
      expect(outcome).toEqual({ state: 'unconfirmed', line: 'Trendyol: ürün gönderildi ama sonucu bilinmiyor.' })
      const feedback = jobOutcomeFeedback([outcome], 'Trendyol’a', [trendyol])
      expect(feedback).toMatchObject({ title: 'Aktarım Sonucu Bilinmiyor', kind: 'info', settled: true, unconfirmed: true })
      // Kept in the history and named to the server, so the bell does not tell it a second time.
      expect(jobOutcomeNotification(feedback, false, [trendyol])).toMatchObject({ record: true, settledJobIds: ['j1'] })
    }
  })

  it('leaves a refusal what it is, and reads partly done next to a job that did go', () => {
    expect(unknown(incompleteResultCode, [variant('A', 'SENT'), variant('B', 'REJECTED', 'desi eksik')]).state).toBe('partial')
    const jobs = [trendyol, { ...trendyol, jobId: 'j2' }]
    const feedback = jobOutcomeFeedback([jobOutcome(jobs[0], detail('SUCCEEDED')), unknown(incompleteResultCode)], 'Trendyol’a', jobs)
    expect(feedback).toMatchObject({ title: 'Trendyol’a Kısmen Aktarıldı', kind: 'warning' })
    expect(groupedOutcomeFeedback(jobs, [unknown(incompleteResultCode), unknown(incompleteResultCode)], 'Trendyol’a').lines).toEqual(['Trendyol: 2 ürün gönderildi ama sonucu bilinmiyor.'])
    const cards = jobs.map(job => ({ ...job, card: job.jobId, update: true }))
    expect(jobOutcomeFeedback([jobOutcome(cards[0], detail('SUCCEEDED')), unknown(incompleteResultCode)], '', cards).lines)
      .toEqual(['1 renk güncellendi.', 'Trendyol: ürün gönderildi ama sonucu bilinmiyor.'])
  })

  // The server's rule and words (the bell), read from their source so the two cannot drift apart.
  it('uses the server’s codes and words', () => {
    const source = (name: string) => fs.readFileSync(new URL(`../../../MarketplaceHub.Application/${name}.cs`, testFileUrl), 'utf8')
    const notice = source('RunningSendNoticeText')
    expect(source('ProductBatchResultPolicy')).toContain(`IncompleteResultCode = "${incompleteResultCode}"`)
    expect(notice).toContain(`SaleStatusUnconfirmedSuffix = "${saleStatusUnconfirmedSuffix}"`)
    expect(notice).toContain(`UnknownWords = "${unknownResultWords}"`)
    expect(notice).toContain('code == ProductBatchResultPolicy.IncompleteResultCode || code.EndsWith(SaleStatusUnconfirmedSuffix')
  })
})
