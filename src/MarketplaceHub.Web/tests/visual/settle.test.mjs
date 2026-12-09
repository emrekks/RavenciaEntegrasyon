import { describe, expect, it } from 'vitest'
import { appFontProblem, measureArgs } from './settle.mjs'

describe('font guard of the measuring tools', () => {
  it('accepts a page whose Inter face loaded (the latin-ext face may stay unloaded) and a page that declares none', () => {
    expect(appFontProblem([{ status: 'loaded' }, { status: 'unloaded' }])).toBe('')
    expect(appFontProblem([])).toBe('')
  })

  it('refuses a page that declares Inter but loaded none of it, or lost a face: it would be measured in a fallback font', () => {
    expect(appFontProblem([{ status: 'unloaded' }, { status: 'unloaded' }])).toMatch(/did not load/)
    expect(appFontProblem([{ status: 'loaded' }, { status: 'error' }])).toMatch(/failed to load/)
  })

  it('launches every measuring browser without glyph hinting, the same on every platform', () => {
    expect(measureArgs).toContain('--font-render-hinting=none')
  })
})
