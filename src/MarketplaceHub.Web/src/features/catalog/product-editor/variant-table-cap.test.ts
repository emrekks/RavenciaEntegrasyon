import { describe, expect, it } from 'vitest'

// Owner, 29 Nov 2026: on a computer the variant table has no scroll of its own up to 50 variants (the page scrolls); only
// beyond 50 rows it scrolls inside, its box 50 rows high. jsdom has no layout, so the rule is read from the sheet and the
// box worked out from it; the browser check (33 rows: scrollHeight = clientHeight; 60 rows: 50 rows shown) is by hand.
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
// Through a variable: Vite rewrites new URL('…', import.meta.url) into an asset address.
const testFileUrl = import.meta.url
const css = fs.readFileSync(new URL('../../../styles/audit-products.css', testFileUrl), 'utf8')

describe('the variant table box on a computer', () => {
  const block = css.match(/@media \(min-width: 1025px\) \{\n\s*:root:root:root body \.variant-table-editor \{ max-height: calc\((\d+)px \+ (\d+)px \+ (\d+) \* (\d+)px\); overflow: auto; \}/)
  it('is capped in rows (50), on computers only', () => {
    expect(block).not.toBeNull()
    const [, border, head, rows, row] = block!.map(Number)
    expect({ border, head, rows, row }).toEqual({ border: 2, head: 46, rows: 50, row: 62 })
    // No other rule caps the table's height.
    expect(css.match(/\.variant-table-editor \{[^}]*max-height/g)).toHaveLength(1)
  })

  it('scrolls inside only above 50 rows', () => {
    const [, border, head, rows, row] = block!.map(Number)
    const cap = border + head + rows * row
    const content = (count: number) => border + head + count * row
    expect(content(33)).toBeLessThan(cap)
    expect(content(50)).toBe(cap)
    expect(content(60)).toBeGreaterThan(cap)
  })
})
