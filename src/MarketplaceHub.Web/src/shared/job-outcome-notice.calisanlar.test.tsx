import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { FollowedJob, JobOutcomeFeedback } from './job-outcome'
import { isRunningNote, listInCalisanlar, useJobOutcomeNotice } from './job-outcome-notice'
import { startedSendIds, startedSendsEvent } from './started-sends'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

// Each followed job reports a "still running" note first, then its result (as followJobOutcomes does after its short wait).
const running: JobOutcomeFeedback = { title: 'Aktarım Sürüyor', kind: 'info', lines: ['Trendyol: 1 ürün sürüyor.'], settled: false }
const done: JobOutcomeFeedback = { title: "Trendyol'da Güncellendi", kind: 'success', lines: ['Trendyol: 1 ürün güncellendi.'], settled: true }
vi.mock('./job-outcome', async importOriginal => ({
  ...await importOriginal<typeof import('./job-outcome')>(),
  followJobOutcomes: vi.fn(async (_jobs: unknown, _target: string, onUpdate: (feedback: JobOutcomeFeedback, interim: boolean) => void) => {
    onUpdate(running, true)
    onUpdate(done, false)
    return done
  })
}))
const shown = vi.fn()
vi.mock('./components/toast-stack-context', () => ({ useToastStack: () => ({ show: shown }) }))

const jobs: FollowedJob[] = [{ jobId: 'job-1', platformName: 'Trendyol', what: 'fiyat-stok' }]

// Owner, 19 Dec 2026: "çalışanlarda olduğu için bunlar gereksiz oldu artık" (the "Aktarım Sürüyor" toast of a send Çalışanlar lists).
describe('a send Çalışanlar lists', () => {
  afterEach(() => { localStorage.clear(); shown.mockClear() })

  it('is a running note only while nothing has ended: a result that comes meanwhile is shown', () => {
    expect(isRunningNote(running, true)).toBe(true)
    expect(isRunningNote({ ...running, title: 'Aktarım Sırada' }, true)).toBe(true)
    expect(isRunningNote({ ...running, title: 'Satışa Kapatma Sürüyor' }, true)).toBe(true)
    expect(isRunningNote({ title: "Trendyol'a Kısmen Aktarıldı", kind: 'warning', lines: [], settled: false }, true)).toBe(false)
    expect(isRunningNote({ title: "Trendyol'a Aktarılamadı", kind: 'error', lines: [], settled: false }, true)).toBe(false)
    expect(isRunningNote({ title: 'Aktarım Durduruldu', kind: 'info', lines: [], settled: true }, false)).toBe(false)
    expect(isRunningNote(done, false)).toBe(false)
  })

  it('is listed in Çalışanlar at once, so its count goes up as the send starts', () => {
    const heard = vi.fn()
    window.addEventListener(startedSendsEvent, heard)
    listInCalisanlar(jobs)
    window.removeEventListener(startedSendsEvent, heard)
    expect(heard).toHaveBeenCalledTimes(1)
    expect(startedSendIds()).toEqual(['job-1'])
  })

  function follow(options?: { listedInCalisanlar?: boolean }) {
    let start: ReturnType<typeof useJobOutcomeNotice> | undefined
    function Probe() { start = useJobOutcomeNotice(); return null }
    const host = document.createElement('div')
    const root = createRoot(host)
    act(() => root.render(<Probe />))
    act(() => start!(jobs, {}, options))
    act(() => root.unmount())
    return shown.mock.calls.map(([toast]) => (toast as { title: string }).title)
  }

  it('shows only its result, while a job Çalışanlar does not list (an invoice) still says it runs', () => {
    expect(follow({ listedInCalisanlar: true })).toEqual(["Trendyol'da Güncellendi"])
    shown.mockClear()
    expect(follow()).toEqual(['Aktarım Sürüyor', "Trendyol'da Güncellendi"])
  })
})
