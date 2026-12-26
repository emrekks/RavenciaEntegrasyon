import { describe, expect, it } from 'vitest'
import { routes } from './routes.mjs'
import { ROUTE_SECONDS, routeSeconds, shardRoutes } from './route-shard.mjs'

describe('route slices of the ui-design jobs', () => {
  const all = routes.map(([name]) => name)
  for (const count of [1, 2, 3, 4, 5, 6, 8, 10]) {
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
  it('every route in the time table is a route of routes.mjs (a renamed route keeps its measured time)', () => {
    expect(Object.keys(ROUTE_SECONDS).filter(name => !all.includes(name))).toEqual([])
  })
  it('the ten slices of CI differ by less than the heaviest route', () => {
    const totals = Array.from({ length: 10 }, (_, index) => shardRoutes(index, 10).reduce((sum, name) => sum + routeSeconds(name), index === 0 ? 30 : 0))
    expect(Math.max(...totals) - Math.min(...totals)).toBeLessThan(Math.max(...all.map(routeSeconds)))
  })
  it('route names are unique (a name stands for one route in --only)', () => {
    expect(new Set(all).size).toBe(all.length)
  })
})
