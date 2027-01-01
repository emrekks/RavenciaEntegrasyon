import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { FullStockFlowRow } from './FullStockFlowRow'
import type { FullStockFlowState } from './full-stock-flow'
import { fullStockFlow } from './full-stock-reconcile'

// Made-up store; nothing reaches a marketplace. The row's switch saves the same schedule the panel under the row saves.
const item = {
  connectionId: 'c1', platformCode: 'PTTAVM', displayName: 'PttAVM Mağazam', automaticWritesOpen: true, run: null, lastCompletedAt: null, lastNightly: null, gate: null, openDiffProblem: 0,
  schedule: { frequency: 'DAILY', hour: 2, minute: 10, dayOfWeek: 1, lastStartedAt: null, version: 1, lastSkippedAt: null, lastSkipReason: null, mode: 'FULL', cycleMode: null, closedFrequency: null, closedCycleMode: null }
}

describe('FullStockFlowRow', () => {
  let container: HTMLDivElement
  let root: Root
  beforeEach(() => { container = document.createElement('div'); document.body.appendChild(container); root = createRoot(container) })
  afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = '' })

  it('summarises the closed row, switches the schedule without toggling the row, and toggles on a row click', async () => {
    const setEnabled = vi.fn(() => Promise.resolve())
    const onToggle = vi.fn()
    const state: FullStockFlowState = { item, flow: fullStockFlow(item), saving: false, setEnabled }
    const render = (open: boolean) => root.render(<FullStockFlowRow state={state} open={open} onToggle={onToggle} onFeedback={() => undefined}><i className="inner" /></FullStockFlowRow>)
    await act(async () => { render(false) })
    expect(container.textContent).toContain('Stok ve Fiyat Kontrolü')
    expect(container.textContent).toContain('Her gün 02:10')
    expect(container.textContent).toContain('İlk Çalışma Bekleniyor')
    expect(container.querySelector('.inner')).toBeNull()
    expect(container.querySelector('.cs-fname')!.getAttribute('aria-expanded')).toBe('false')
    // Structure: name and schedule are siblings inside one column wrapper; no chevron (the row opens a window).
    const column = container.querySelector('.cs-fname > .cs-fcol')!
    const title = column.querySelector('.cs-ftitle')!
    expect(title.textContent).toBe('Stok ve Fiyat Kontrolü')
    expect(title.nextElementSibling!.classList.contains('cs-fsub')).toBe(true)
    expect(title.nextElementSibling!.textContent).toBe('Her gün 02:10')
    expect(container.querySelector('.cs-fchev')).toBeNull()
    const toggle = container.querySelector<HTMLInputElement>('input[role=switch]')!
    expect(toggle.checked).toBe(true)
    await act(async () => { toggle.click() })
    expect(setEnabled).toHaveBeenCalledWith(false)
    expect(onToggle).not.toHaveBeenCalled()
    await act(async () => { container.querySelector<HTMLButtonElement>('.cs-fname')!.click() })
    expect(onToggle).toHaveBeenCalledTimes(1)
    await act(async () => { render(true) })
    expect(container.querySelector('.inner')).not.toBeNull()
  })

  it('keeps the last round in the closed row\'s sub-line once there is one (it moved here from Pazaryerine Yazma)', async () => {
    const done = { ...item, run: { id: 'r1', status: 'COMPLETED', createdAt: '2030-01-02T11:05:00Z', completedAt: '2030-01-02T11:05:00Z', sent: 4800, applied: 4788, mode: 'FULL', trigger: 'SCHEDULED', nightly: null } }
    const state = { item: done, flow: fullStockFlow(done as never), saving: false, setEnabled: () => Promise.resolve() } as unknown as FullStockFlowState
    await act(async () => { root.render(<FullStockFlowRow state={state} open={false} onToggle={() => undefined} onFeedback={() => undefined} />) })
    expect(container.querySelector('.cs-fsub')!.textContent).toMatch(/^Her gün 02:10, Son Tur: .*, 4\.800 gönderildi, 4\.788 uygulandı$/)
  })
  it('asks first where it is told to, only when it is switched on', async () => {
    const setEnabled = vi.fn(() => Promise.resolve())
    const beforeOn = vi.fn(async () => false)
    const draw = async (enabled: boolean) => {
      const now = { ...item, schedule: { ...item.schedule, frequency: enabled ? 'DAILY' : 'OFF' } }
      const state = { item: now, flow: fullStockFlow(now as never), saving: false, setEnabled } as unknown as FullStockFlowState
      await act(async () => { root.render(<FullStockFlowRow state={state} open={false} onToggle={() => undefined} onFeedback={() => undefined} beforeOn={beforeOn} />) })
      await act(async () => { container.querySelector<HTMLInputElement>('input[role=switch]')!.click() })
    }
    await draw(false)
    expect(beforeOn).toHaveBeenCalledOnce()
    expect(setEnabled).not.toHaveBeenCalled()
    beforeOn.mockResolvedValue(true)
    await draw(false)
    expect(setEnabled).toHaveBeenCalledExactlyOnceWith(true)
    await draw(true)
    expect(beforeOn).toHaveBeenCalledTimes(2)
    expect(setEnabled).toHaveBeenLastCalledWith(false)
  })
})
