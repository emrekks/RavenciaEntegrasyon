import { act, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { describe, expect, it, vi } from 'vitest'
import { selectionSaveKey, selectionSaveSettled, useSavedSelection } from './CommissionTariffsPanel'

// Leaving a tariff tab sends the waiting picks as the plan unmounts; coming straight back reads the picks again. That read
// must wait for the save, or it brings back the picks from before the last change.
describe('commission tariff selection save', () => {
  it('lets the next read of a tariff wait for the save its plan sent while leaving', async () => {
    ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
    let finish = () => undefined as void
    const save = vi.fn(() => new Promise<void>(resolve => { finish = resolve }))
    let pick: (value: string) => void = () => undefined
    function Plan() {
      const [serialized, setSerialized] = useState('{"picks":[]}')
      pick = setSerialized
      useSavedSelection(save, serialized, selectionSaveKey('c1', 't1'))
      return null
    }
    const container = document.createElement('div')
    const root = createRoot(container)
    act(() => root.render(<Plan />))
    act(() => pick('{"picks":["row-1"]}'))
    // The tab changes before the 600 ms wait is over: the plan unmounts and sends what was waiting.
    act(() => root.unmount())
    await act(async () => { await Promise.resolve(); await Promise.resolve() })
    expect(save).toHaveBeenCalledWith('{"picks":["row-1"]}')

    let read = false
    const reading = selectionSaveSettled(selectionSaveKey('c1', 't1')).then(() => { read = true })
    await act(async () => { await Promise.resolve() })
    expect(read).toBe(false)
    await act(async () => { finish(); await reading })
    expect(read).toBe(true)
    // Another tariff never waited.
    await expect(selectionSaveSettled(selectionSaveKey('c1', 't2'))).resolves.toBeUndefined()
  })

  // L48-09: a pick taken back while the save of it was on its way left "Kaydediliyor…" on the screen and the pick on the server.
  function mount(save: (body: string) => Promise<unknown>) {
    const plan = { pick: (_value: string) => undefined as void, status: '' }
    function Plan() {
      const [serialized, setSerialized] = useState('A')
      plan.pick = setSerialized
      plan.status = useSavedSelection(save, serialized, null).status
      return null
    }
    const root = createRoot(document.createElement('div'))
    act(() => root.render(<Plan />))
    return { plan, root }
  }
  const wait = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms) })

  it('sends the picks again when they go back to the saved ones during a save, and ends as saved', async () => {
    vi.useFakeTimers()
    const finish: Array<() => void> = []
    const save = vi.fn((_body: string) => new Promise<void>(resolve => { finish.push(resolve) }))
    const { plan, root } = mount(save)
    act(() => plan.pick('B'))
    await wait(600)
    expect(plan.status).toBe('saving')
    act(() => plan.pick('A'))
    await act(async () => { finish[0]() })
    await wait(600)
    expect(save.mock.calls.map(call => call[0])).toEqual(['B', 'A'])
    await act(async () => { finish[1]() })
    expect(plan.status).toBe('saved')
    act(() => root.unmount())
    vi.useRealTimers()
  })

  it('ends as saved when a pick made during a save is taken back before it was sent', async () => {
    vi.useFakeTimers()
    let finish = () => undefined as void
    const save = vi.fn((_body: string) => new Promise<void>(resolve => { finish = resolve }))
    const { plan, root } = mount(save)
    act(() => plan.pick('B'))
    await wait(600)
    act(() => plan.pick('C'))
    await act(async () => { finish() })
    act(() => plan.pick('B'))
    await wait(600)
    expect(save).toHaveBeenCalledTimes(1)
    expect(plan.status).toBe('saved')
    act(() => root.unmount())
    vi.useRealTimers()
  })
})
