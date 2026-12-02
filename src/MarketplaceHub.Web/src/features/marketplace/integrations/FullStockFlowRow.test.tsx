import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { FullStockFlowRow } from './FullStockFlowRow'
import type { FullStockFlowState } from './full-stock-flow'
import { fullStockFlow } from './full-stock-reconcile'

// Made-up store; nothing reaches a marketplace. The row's switch saves the same schedule the Pazaryerine Yazma panel saves.
const item = {
  connectionId: 'c1', platformCode: 'PTTAVM', displayName: 'PttAVM Mağazam', automaticWritesOpen: true, run: null, lastCompletedAt: null,
  schedule: { frequency: 'DAILY', hour: 2, minute: 10, dayOfWeek: 1, lastStartedAt: null, version: 1, lastSkippedAt: null, lastSkipReason: null }
}

describe('FullStockFlowRow', () => {
  let container: HTMLDivElement
  let root: Root
  beforeEach(() => { container = document.createElement('div'); document.body.appendChild(container); root = createRoot(container) })
  afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = '' })

  it('switches the schedule off and shows the daily time with the PttAVM price note', async () => {
    const setEnabled = vi.fn(() => Promise.resolve())
    const onOpenPanel = vi.fn()
    const state: FullStockFlowState = { item, flow: fullStockFlow(item), saving: false, setEnabled }
    await act(async () => { root.render(<FullStockFlowRow state={state} onOpenPanel={onOpenPanel} onFeedback={() => undefined} />) })
    expect(container.textContent).toContain('Tam Stok ve Fiyat Uzlaştırma')
    expect(container.textContent).toContain('İlk Çalışma Bekleniyor')
    const toggle = container.querySelector<HTMLInputElement>('input[role=switch]')!
    expect(toggle.checked).toBe(true)
    await act(async () => { toggle.click() })
    expect(setEnabled).toHaveBeenCalledWith(false)
    await act(async () => { container.querySelector<HTMLButtonElement>('.cs-fname')!.click() })
    expect(document.body.textContent).toContain('Her gün 02:10')
    expect(document.body.textContent).toContain('PttAVM’ye fiyat stokla birlikte')
    await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === 'Pazaryerine Yazma’da Aç')!.click() })
    expect(onOpenPanel).toHaveBeenCalled()
  })
})
