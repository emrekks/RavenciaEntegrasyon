import { describe, expect, it } from 'vitest'

// node:fs without @types/node, the way bottom-nav.test.ts read files.
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
const read = (name: string) => fs.readFileSync(new URL(name, import.meta.url), 'utf8')

// UX-004 and UX-005: keyboard focus is one ring colour at 3:1 or more, and the small marks have a hit area beyond their look.
describe('keyboard focus ring', () => {
  const tokens = read('./tokens.css')
  const base = read('./design-system.css')

  it('has one token in both themes, built from the theme\'s own primary text colour (lighter in dark, darker in light)', () => {
    expect(tokens.match(/--rv-focus-ring: var\(--rv-color-primary-text\);/g)).toHaveLength(2)
  })

  it('draws every link, button, field and summary with a full-strength 2 px ring of that token, not the old 48 % mix', () => {
    expect(base).toContain(':where(a, button, input, select, textarea, summary):focus-visible { outline: 2px solid var(--rv-focus-ring); outline-offset: 2px; }')
    expect(base).not.toMatch(/focus-visible \{ outline: 3px solid color-mix\(in srgb, var\(--rv-color-primary\) 48%/)
  })

  it('gives the info marks and the Genel Bakış cards a ring instead of a bare fill or a tone of border', () => {
    const marks = read('./info-hover.css')
    expect(marks).not.toMatch(/:focus-visible \{ outline: 0; \}/)
    expect(marks).toContain('button:is(.title-hint, .field-help):focus-visible { outline: 2px solid var(--rv-focus-ring)')
    expect(read('../features/dashboard/dashboard-sade.css')).toContain('.rr-opcard:focus-visible { outline: 2px solid var(--rv-focus-ring)')
  })
})

describe('hit areas of the small marks', () => {
  const css = read('./phone-spacing.css')
  it('are 24 px with a mouse and 36 px on a touch screen, drawn by an invisible ::before, on tablets and computers too', () => {
    expect(css).toContain('@media (min-width: 761px) {\n  :where(main :is(.title-hint, .field-help, .rr-cb')
    expect(css).toContain('width: max(100%, 24px); height: max(100%, 24px)')
    expect(css).toContain('@media (min-width: 761px) and (pointer: coarse)')
    expect(css).toContain('width: max(100%, 36px); height: max(100%, 36px)')
  })
})
