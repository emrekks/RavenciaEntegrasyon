import { describe, expect, it } from 'vitest'
import { jobsMainTab, readJobsViewState, withJobsMainTab, writeJobsViewState, jobsLogView, standingRefusals, withJobsLogView, withoutStandingRefusals, problemsStart } from './jobs-url-state'

describe('İşlem Takibi address state (W16)', () => {
  it('reads the defaults from an empty address', () => {
    expect(readJobsViewState(new URLSearchParams())).toEqual({ category: 'ALL', direction: '', chips: [], status: '', timeRange: '24h', search: '', hideSeen: false, page: 1, pageSize: 20 })
  })

  it('reads every filter and the page back', () => {
    const state = readJobsViewState(new URLSearchParams('kategori=siparis&durum=hata,bekliyor&statu=dead&aralik=7g&ara=corr-1&sayfa=3&adet=50&platform=trendyol'))
    expect(state).toEqual({ category: 'ORDERS', direction: '', chips: ['error', 'waiting'], status: 'DEAD', timeRange: '7d', search: 'corr-1', hideSeen: false, page: 3, pageSize: 50 })
  })

  it('keeps the overview link ?durum=hata working', () => {
    expect(readJobsViewState(new URLSearchParams('durum=hata')).chips).toEqual(['error'])
  })

  it('opens the overview matrix link on its 7 days of failed jobs', () => {
    const state = readJobsViewState(new URLSearchParams('durum=hata&aralik=7g&platform=trendyol'))
    expect(state.chips).toEqual(['error'])
    expect(state.timeRange).toBe('7d')
  })

  it('reads every category slug, Sistem and the new groups included', () => {
    for (const [slug, key] of [['sistem', 'SYSTEM'], ['liste', 'LISTS'], ['soru', 'QUESTIONS'], ['finans', 'FINANCE']] as const) expect(readJobsViewState(new URLSearchParams('kategori=' + slug)).category).toBe(key)
  })

  // "Görülenleri Gizle" (owner, 21 Dec 2026): remembered in the address like the other filters, off by default.
  it('keeps Görülenleri Gizle in the address', () => {
    expect(readJobsViewState(new URLSearchParams('gorulen=gizle')).hideSeen).toBe(true)
    expect(writeJobsViewState(new URLSearchParams(), { hideSeen: true }).toString()).toBe('gorulen=gizle')
    expect(writeJobsViewState(new URLSearchParams('gorulen=gizle&sayfa=2'), { hideSeen: false }).toString()).toBe('')
  })

  it('ignores values it does not know', () => {
    const state = readJobsViewState(new URLSearchParams('kategori=x&durum=y&statu=Z&aralik=1y&sayfa=-2&adet=7'))
    expect(state).toEqual({ category: 'ALL', direction: '', chips: [], status: '', timeRange: '24h', search: '', hideSeen: false, page: 1, pageSize: 20 })
  })

  it('writes only what differs from the default, keeps the platform and goes back to page 1 on a filter change', () => {
    const current = new URLSearchParams('platform=n11&sayfa=4')
    expect(writeJobsViewState(current, { category: 'INVOICES' }).toString()).toBe('platform=n11&kategori=fatura')
    expect(writeJobsViewState(current, { page: 5 }).toString()).toBe('platform=n11&sayfa=5')
    expect(writeJobsViewState(new URLSearchParams('kategori=fatura'), { category: 'ALL', pageSize: 100 }).toString()).toBe('adet=100')
  })

  it('opens and closes the Loglar tab without touching the job filters', () => {
    const opened = withJobsMainTab(new URLSearchParams('kategori=fatura&platform=n11'), 'logs')
    expect(opened.toString()).toBe('kategori=fatura&platform=n11&sekme=loglar')
    expect(jobsMainTab(opened)).toBe('logs')
    expect(readJobsViewState(opened).category).toBe('INVOICES')
    const closed = withJobsMainTab(opened, 'jobs')
    expect(closed.toString()).toBe('kategori=fatura&platform=n11')
    expect(jobsMainTab(closed)).toBe('jobs')
  })

  it('reads and writes the three main tabs, an unknown one opening the job list', () => {
    const current = new URLSearchParams('kategori=fatura')
    expect(withJobsMainTab(current, 'health').toString()).toBe('kategori=fatura&sekme=api-saglik')
    expect(jobsMainTab(withJobsMainTab(current, 'health'))).toBe('health')
    expect(jobsMainTab(withJobsMainTab(current, 'logs'))).toBe('logs')
    expect(withJobsMainTab(new URLSearchParams('kategori=fatura&sekme=api-saglik'), 'jobs').toString()).toBe('kategori=fatura')
    expect(jobsMainTab(new URLSearchParams('sekme=x'))).toBe('jobs')
  })
})

describe('job direction in the address', () => {
  it('reads and writes ?yon', () => {
    const params = writeJobsViewState(new URLSearchParams(), { direction: 'Yazma' })
    expect(params.get('yon')).toBe('yazma')
    expect(readJobsViewState(params).direction).toBe('Yazma')
    expect(readJobsViewState(new URLSearchParams('yon=bilinmeyen')).direction).toBe('')
    expect(writeJobsViewState(params, { direction: '' }).get('yon')).toBeNull()
  })
})

// ?ret=: the send log holding only the refusals a problem line counts; it goes with the view.
it('keeps the refusals of a problem line only while its send log is open', () => {
  const store = '0192f0aa-1111-7000-8000-000000000001', opened = new URLSearchParams(`sekme=loglar&kayit=gonderimler&ret=STOCK_REJECTED&magaza=${store}`)
  expect([jobsLogView(opened), standingRefusals(opened)]).toEqual(['sends', { kind: 'STOCK_REJECTED', connectionId: store }])
  expect(standingRefusals(new URLSearchParams('ret=STOCK_REJECTED'))).toBeNull()
  expect(withoutStandingRefusals(opened).toString()).toBe('sekme=loglar&kayit=gonderimler')
  expect(withJobsLogView(opened, 'activity').toString()).toBe('sekme=loglar')
  expect(withJobsMainTab(opened, 'jobs').toString()).toBe('')
})

it('opens Sorunlar on the unmatched listings of the store the bell names, until another tab is chosen', () => {
  const opened = new URLSearchParams('sekme=sorunlar&tur=eslesmeyen&pazaryeri=N11')
  expect([jobsMainTab(opened), problemsStart(opened)]).toEqual(['problems', { kind: 'UNMATCHED_LISTING', platform: 'N11' }])
  expect(problemsStart(new URLSearchParams('tur=baska&pazaryeri=N11'))).toBeUndefined()
  expect(withJobsMainTab(opened, 'jobs').toString()).toBe('')
})
