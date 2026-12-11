import { describe, expect, it } from 'vitest'
import { jobOutcome, type FollowedJob, type FollowedJobDetail } from './job-outcome'
import { jobOutcomeReport } from './job-outcome-report'

const ok: FollowedJobDetail = { job: { id: 'x', status: 'SUCCEEDED', lastErrorCode: null, lastErrorSummary: null } }
const dead = (reason: string): FollowedJobDetail => ({ job: { id: 'x', status: 'DEAD', lastErrorCode: null, lastErrorSummary: reason } })
const card = (platformName: string, name: string, colours: number, update = false): FollowedJob => ({ jobId: name, platformName, what: 'ürün bilgisi', update, card: name, colours })
const report = (jobs: FollowedJob[], details: FollowedJobDetail[]) => jobOutcomeReport(jobs.map((job, index) => jobOutcome(job, details[index])), jobs)

describe('job outcome report', () => {
  it('says "tamamı" when every colour of the product went, and only then', () => {
    const jobs = [card('Trendyol', 'Bej', 3), card('Trendyol', 'Siyah', 3), card('Trendyol', 'Gri', 3)]
    expect(report(jobs, [ok, ok, ok]).blocks).toEqual([{ name: 'Trendyol', status: 'done', rows: [{ text: '3 rengin tamamı aktarıldı' }] }])
    expect(report(jobs.slice(0, 2).map(job => ({ ...job, colours: 7 })), [ok, ok]).blocks[0].rows).toEqual([{ text: '2 renk aktarıldı' }])
  })

  it('names the colours that failed behind a toggle and the reason inline when short', () => {
    const jobs = [card('N11', 'Bej', 2, true), card('N11', 'Siyah', 2, true)]
    const [block] = report(jobs, [ok, dead('Barkod eksik')]).blocks
    expect(block.status).toBe('partial')
    expect(block.rows).toEqual([{ text: '1 renk güncellendi' }, { text: '1 renk güncellenemedi: Barkod eksik', items: ['Siyah'], itemsLabel: 'Renkleri' }])
  })

  it('writes nothing about colours for a single job and keeps a long reason behind the toggle', () => {
    const long = 'Pazaryeri bu kategori için zorunlu özelliklerin tamamını bekliyor ve bunlar eksik'
    const jobs: FollowedJob[] = [{ jobId: 'a', platformName: 'Trendyol', what: 'ürün' }]
    const [block] = report(jobs, [dead(long)]).blocks
    expect(block).toEqual({ name: 'Trendyol', status: 'not-sent', rows: [{ text: 'Aktarılamadı', detail: long }] })
  })
})
