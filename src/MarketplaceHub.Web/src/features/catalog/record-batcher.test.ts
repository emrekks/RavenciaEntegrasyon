import { describe, expect, it } from 'vitest'
import { recordBatcher } from './record-batcher'

describe('a stopped batcher', () => {
  it('aborts the requests on their way, sends nothing more and answers nobody', async () => {
    const signals: AbortSignal[] = []
    const answers: Array<() => void> = []
    const batcher = recordBatcher<string>((ids, signal) => { signals.push(signal); return new Promise(resolve => answers.push(() => resolve(id => id + ids.length))) }, 2, 2)
    const asked = Promise.allSettled(['1', '2', '3', '4', '5'].map(batcher.ask))
    await new Promise(resolve => setTimeout(resolve, 5))
    expect(signals).toHaveLength(2)
    expect(signals.every(signal => !signal.aborted)).toBe(true)

    batcher.stop()
    expect(signals.every(signal => signal.aborted)).toBe(true)
    // An answer that was already on its way is none either.
    answers.forEach(answer => answer())
    expect((await asked).map(answer => answer.status)).toEqual(Array(5).fill('rejected'))
    await expect(batcher.ask('6')).rejects.toThrow('Okuma durduruldu.')
    expect(signals).toHaveLength(2)
  })
})
