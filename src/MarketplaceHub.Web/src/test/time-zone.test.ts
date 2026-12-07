import { describe, expect, it } from 'vitest'

// vitest.config.ts pins the test time zone (UTC, or VITEST_TZ): a test that reads the clock sees the same zone on every machine.
describe('test time zone', () => {
  it('is the pinned zone, not the machine one', () => {
    const expected = process.env.VITEST_TZ || 'UTC'
    expect(Intl.DateTimeFormat().resolvedOptions().timeZone).toBe(expected)
    if (expected === 'UTC') expect(new Date('2026-07-01T00:00:00Z').getTimezoneOffset()).toBe(0)
    if (expected === 'Europe/Istanbul') expect(new Date('2026-07-01T00:00:00Z').getTimezoneOffset()).toBe(-180)
  })
})
