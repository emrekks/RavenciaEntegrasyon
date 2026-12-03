import { describe, expect, it } from 'vitest'
import { pagerPages } from './Pager'

const text = (page: number, total: number, neighbours?: number) => pagerPages(page, total, neighbours).map(value => value ?? '…').join(' ')

describe('pagerPages', () => {
  it('phone (1 neighbour): first, last, current and its neighbours', () => {
    expect(text(1, 1, 1)).toBe('1')
    expect(text(1, 3, 1)).toBe('1 2 3')
    expect(text(1, 12, 1)).toBe('1 2 … 12')
    expect(text(6, 12, 1)).toBe('1 … 5 6 7 … 12')
    expect(text(12, 12, 1)).toBe('1 … 11 12')
    expect(text(3, 12, 1)).toBe('1 2 3 4 … 12')
  })

  it('tablet and desktop (2 neighbours)', () => {
    expect(text(1, 5)).toBe('1 2 3 4 5')
    expect(text(1, 12)).toBe('1 2 3 … 12')
    expect(text(6, 12)).toBe('1 … 4 5 6 7 8 … 12')
    expect(text(12, 12)).toBe('1 … 10 11 12')
  })

  it('never hides a single page behind a gap', () => {
    for (const neighbours of [1, 2]) for (const total of [1, 2, 3, 5, 8, 12, 25, 100]) for (let page = 1; page <= total; page += 1) {
      const items = pagerPages(page, total, neighbours)
      expect(items[0]).toBe(1)
      expect(items.at(-1)).toBe(total)
      expect(items).toContain(page)
      items.forEach((value, index) => { if (value === null) expect((items[index + 1] as number) - (items[index - 1] as number)).toBeGreaterThan(2) })
    }
  })

  it('clamps an out-of-range page', () => {
    expect(text(99, 12, 1)).toBe('1 … 11 12')
    expect(text(0, 12, 1)).toBe('1 2 … 12')
  })
})
