import { describe, expect, it } from 'vitest'
import { jobActionNotice } from './job-action-notice'

describe('job action notice', () => {
  it('says a stop was asked for when a running job is stopped, not that it was cancelled', () => {
    const notice = jobActionNotice({ verb: 'cancel', wasRunning: true, status: 'CANCELLED', title: 'Trendyol Sipariş Çekimi' })
    expect(notice.title).toBe('Durdurma İstendi')
    expect(notice.message).not.toMatch(/iptal edildi/)
  })

  it('says a stop was asked for while the answer still shows the job running', () => {
    expect(jobActionNotice({ verb: 'cancel', wasRunning: false, status: 'LEASED', title: 'İş' }).title).toBe('Durdurma İstendi')
  })

  it('says a waiting job was cancelled', () => {
    const notice = jobActionNotice({ verb: 'cancel', wasRunning: false, status: 'CANCELLED', title: 'İş' })
    expect(notice).toEqual({ title: 'İşlem İptal Edildi', message: 'İş iptal edildi.', tone: 'success' })
  })

  it('says a retry was queued', () => {
    expect(jobActionNotice({ verb: 'retry', wasRunning: false, status: 'PENDING', title: 'İş' })).toEqual({ title: 'İşlem Yeniden Denenecek', message: 'İş yeniden kuyruğa alındı.', tone: 'info' })
  })
})
