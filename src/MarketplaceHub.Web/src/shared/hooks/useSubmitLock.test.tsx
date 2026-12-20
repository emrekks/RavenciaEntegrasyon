import { act, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { describe, expect, it, vi } from 'vitest'
import { createSubmitLock, useSubmitLock, type SubmitLock } from './useSubmitLock'

describe('createSubmitLock', () => {
  it('runs one write at a time: a second run while the first is going runs nothing', async () => {
    const lock = createSubmitLock()
    let finish!: (value: string) => void
    const action = vi.fn(() => new Promise<string>(resolve => { finish = resolve }))
    const first = lock.run(action)
    const second = lock.run(action)
    expect(lock.held).toBe(true)
    expect(await second).toBeUndefined()
    finish('saved')
    expect(await first).toBe('saved')
    expect(action).toHaveBeenCalledTimes(1)
    expect(lock.held).toBe(false)
  })

  it('lets the lock go when the write fails, and the next run goes', async () => {
    const lock = createSubmitLock()
    await expect(lock.run(async () => { throw new Error('Sunucuya ulaşılamadı.') })).rejects.toThrow('Sunucuya ulaşılamadı.')
    expect(lock.held).toBe(false)
    expect(await lock.run(async () => 'again')).toBe('again')
  })

  it('takes and lets go by hand for a write that spans more than one function', () => {
    const lock = createSubmitLock()
    expect(lock.take()).toBe(true)
    expect(lock.take()).toBe(false)
    expect(lock.held).toBe(true)
    lock.release()
    expect(lock.take()).toBe(true)
  })
})

describe('useSubmitLock', () => {
  it('is the same lock on every render, so a click handler of an earlier render sees it held', async () => {
    const seen: SubmitLock[] = []
    let rerender!: () => void
    function Probe() {
      const lock = useSubmitLock()
      const [, setTick] = useState(0)
      rerender = () => setTick(tick => tick + 1)
      seen.push(lock)
      return null
    }
    const container = document.createElement('div')
    const root = createRoot(container)
    await act(async () => { root.render(<Probe />) })
    seen[0].take()
    await act(async () => { rerender() })
    expect(seen.length).toBeGreaterThan(1)
    expect(new Set(seen).size).toBe(1)
    expect(seen.at(-1)!.held).toBe(true)
    act(() => root.unmount())
  })
})
