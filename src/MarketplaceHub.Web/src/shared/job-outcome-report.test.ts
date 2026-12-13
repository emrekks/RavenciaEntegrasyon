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

  // 7 colours x 6 sizes, every variant refused alike (13 Dec 2026): the reason is said once with its variant count.
  describe('a refusal of every variant of seven colours', () => {
    const reason = 'MEDIA: 3. görsel için verilen linkte geçerli bir görsel yer almalıdır.'
    const colours = ['Yeşil', 'Siyah', 'Bordo', 'Lacivert', 'Gri', 'Bej', 'Ekru']
    const jobs = colours.map(name => card('Hepsiburada', name, 7, true))
    const refused = (index: number): FollowedJobDetail => ({
      job: { id: `j${index}`, status: 'BLOCKED', lastErrorCode: 'PRODUCT_UPDATE_REJECTED', lastErrorSummary: `Hepsiburada ürün güncellemesindeki tüm varyantlar reddedildi. Reddedilen: SLR007VCD${index}1 (${reason})` },
      variantResults: { source: 'RECORDED', items: Array.from({ length: 6 }, (_, size) => ({ barcode: null, stockCode: `SLR007VCD${index}${size}`, status: 'REJECTED', reason })) }
    })

    it('is one row per reason with the number of variants, their codes behind the toggle and a hint for the image place', () => {
      const [block] = report(jobs, colours.map((_, index) => refused(index))).blocks
      expect(block.status).toBe('not-sent')
      expect(block.rows).toHaveLength(2)
      expect(block.rows[0]).toMatchObject({ text: '7 rengin tamamı güncellenemedi', items: colours, itemsLabel: 'Renkleri' })
      expect(block.rows[1].text).toBe(`42 varyant: ${reason.replace(/\.$/u, '')}`)
      expect(block.rows[1].items).toHaveLength(42)
      expect(block.rows[1].itemsLabel).toBe('Varyantları')
      expect(block.rows[1].hint).toContain('3. görsel')
      expect(JSON.stringify(block).length).toBeLessThan(1500)
    })

    // The server reads Hepsiburada's answer again at +15 min and +1 h (ProductJobService.HepsiburadaLateRead): the block
    // says what Hepsiburada reported, not that nothing was updated or sent.
    const reportedRefusal = (index: number, state: string): FollowedJobDetail => {
      const base = refused(index)
      return { ...base, job: { ...base.job, lastErrorSummary: `Hepsiburada ret bildirdi (tüm varyantlar); ${state}. Reddedilen: SLR007VCD${index}1 (${reason})` } }
    }

    it('says Hepsiburada reported the refusal while it is read again', () => {
      const [block] = report(jobs, colours.map((_, index) => reportedRefusal(index, "sonuç +15 dk ve +1 sa'te yeniden okunacak"))).blocks
      expect(block.status).toBe('reported')
      expect(block.rows[0]).toMatchObject({ text: '7 rengin tamamı için Hepsiburada ret bildirdi', hint: "Sonuç +15 dk ve +1 sa'te yeniden okunacak", items: colours })
      expect(block.rows[1].text).toBe(`42 varyant: ${reason.replace(/\.$/u, '')}`)
      expect(JSON.stringify(block)).not.toMatch(/güncellenemedi|Gönderilmedi/u)
    })

    it('says the reads did not change it once they are over', () => {
      const [block] = report(jobs, colours.map((_, index) => reportedRefusal(index, 'yeniden okumalarda değişmedi'))).blocks
      expect(block.status).toBe('reported')
      expect(block.rows[0]).toMatchObject({ text: '7 rengin tamamı için Hepsiburada ret bildirdi', hint: 'Hepsiburada ret bildirdi; yeniden okumalarda değişmedi' })
    })

    it('keeps different reasons on rows of their own', () => {
      const other = { ...refused(1), variantResults: { source: 'RECORDED', items: [{ barcode: null, stockCode: 'X1', status: 'REJECTED', reason: 'DESC: Açıklama eksik.' }] } }
      const [block] = report(jobs.slice(0, 2), [refused(0), other]).blocks
      expect(block.rows.slice(1).map(row => row.text)).toEqual([`6 varyant: ${reason.replace(/\.$/u, '')}`, '1 varyant: DESC: Açıklama eksik'])
    })

    it('shortens a text-only refusal (no per-variant answers) to each reason once, cut at a word', () => {
      const text = `Hepsiburada ürün güncellemesindeki tüm varyantlar reddedildi. Reddedilen: ${'SLR007VCD16 (MEDIA: uzun neden); '.repeat(40)}SLR007VC`
      const [block] = report(jobs.slice(0, 2), [dead(text), dead(text)]).blocks
      const detail = block.rows[0].detail ?? ''
      expect(detail.length).toBeLessThan(300)
      expect(detail).not.toMatch(/SLR007VC$/u)
    })
  })
})
