import { describe, expect, it } from 'vitest'
import { groupsOf, runPool } from './work-pool.mjs'

const tick = () => new Promise(resolve => setTimeout(resolve, 1))

describe('runPool', () => {
  it('runs every job once, the added ones too, with no more than the given number at a time', async () => {
    const done = []
    let running = 0, most = 0
    await runPool(['a', 'b', 'c'], 3, async (job, add) => {
      running += 1; most = Math.max(most, running)
      await tick()
      if (job.length === 1) add([1, 2, 3, 4].map(part => job + part))
      await tick()
      running -= 1
      done.push(job)
    })
    expect(done.sort()).toEqual(['a', 'b', 'c'].flatMap(job => [job, ...[1, 2, 3, 4].map(part => job + part)]))
    expect(most).toBe(3)
  })

  it('keeps idle workers for jobs that are added late', async () => {
    let running = 0, most = 0
    await runPool(['long route'], 4, async (job, add) => {
      if (job === 'long route') { await tick(); add([1, 2, 3, 4]); return }
      running += 1; most = Math.max(most, running); await tick(); await tick(); running -= 1
    })
    expect(most).toBe(4)
  })

  it('ends without jobs and passes an error on', async () => {
    await runPool([], 2, async () => undefined)
    await expect(runPool([1], 2, async () => { throw new Error('broken') })).rejects.toThrow('broken')
  })
})

describe('groupsOf', () => {
  it('cuts a list in order and loses nothing', () => {
    expect(groupsOf([1, 2, 3, 4, 5], 2)).toEqual([[1, 2], [3, 4], [5]])
    expect(groupsOf([], 2)).toEqual([])
  })
})
