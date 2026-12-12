import { describe, expect, it } from 'vitest'
import { routes } from './routes.mjs'
import { shardRoutes } from './route-shard.mjs'

describe('route slices of the ui-design jobs', () => {
  const all = routes.map(([name]) => name)
  for (const count of [1, 2, 3, 4, 5, 6, 8]) {
    it(`${count} slices together hold every route exactly once and none is empty`, () => {
      const slices = Array.from({ length: count }, (_, index) => shardRoutes(index, count))
      expect(slices.every(slice => slice.length > 0)).toBe(true)
      expect(slices.flat().sort()).toEqual([...all].sort())
      expect(new Set(slices.flat()).size).toBe(all.length)
    })
  }
  it('refuses a slice outside the count', () => {
    expect(() => shardRoutes(5, 5)).toThrow()
    expect(() => shardRoutes(0, 0)).toThrow()
  })
  it('route names are unique (a name stands for one route in --only)', () => {
    expect(new Set(all).size).toBe(all.length)
  })
})
