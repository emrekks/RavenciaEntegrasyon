import { describe, expect, it } from 'vitest'
import { pagerPages } from './Pager'

const text = (page: number, total: number) => pagerPages(page, total).map(value => value ?? '…').join(' ')

describe('pagerPages', () => {
  it('shows every page up to 7 pages', () => {
    expect(text(1, 1)).toBe('1')
    expect(text(1, 2)).toBe('1 2')
    expect(text(2, 2)).toBe('1 2')
    expect(text(4, 7)).toBe('1 2 3 4 5 6 7')
  })

  it('always keeps the first and the last page, with 7 constant slots from 8 pages on', () => {
    expect(text(1, 12)).toBe('1 2 3 4 5 … 12')
    expect(text(3, 12)).toBe('1 2 3 4 5 … 12')
    expect(text(4, 12)).toBe('1 2 3 4 5 … 12')
    expect(text(5, 12)).toBe('1 … 4 5 6 … 12')
    expect(text(6, 12)).toBe('1 … 5 6 7 … 12')
    expect(text(8, 12)).toBe('1 … 7 8 9 … 12')
    expect(text(9, 12)).toBe('1 … 8 9 10 11 12')
    expect(text(10, 12)).toBe('1 … 8 9 10 11 12')
    expect(text(12, 12)).toBe('1 … 8 9 10 11 12')
  })

  it('handles 8 pages and never hides a single page behind a gap', () => {
    expect(text(1, 8)).toBe('1 2 3 4 5 … 8')
    expect(text(4, 8)).toBe('1 2 3 4 5 … 8')
    expect(text(5, 8)).toBe('1 … 4 5 6 7 8')
    expect(text(8, 8)).toBe('1 … 4 5 6 7 8')
    for (const total of [8, 9, 10, 25, 100]) for (let page = 1; page <= total; page += 1) {
      const items = pagerPages(page, total)
      expect(items).toHaveLength(7)
      expect(items[0]).toBe(1)
      expect(items.at(-1)).toBe(total)
      expect(items).toContain(page)
      items.forEach((value, index) => { if (value === null) expect((items[index + 1] as number) - (items[index - 1] as number)).toBeGreaterThan(2) })
    }
  })

  it('clamps an out-of-range page', () => {
    expect(text(99, 12)).toBe('1 … 8 9 10 11 12')
    expect(text(0, 12)).toBe('1 2 3 4 5 … 12')
  })
})
