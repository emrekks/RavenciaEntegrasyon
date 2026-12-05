import { describe, expect, it } from 'vitest'

// node:fs without @types/node; the url goes through a plain variable (Vite rewrites new URL(.., import.meta.url)).
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
const testFileUrl = import.meta.url
const css = fs.readFileSync(new URL('./rr-components.css', testFileUrl), 'utf8')
const block = css.slice(css.lastIndexOf('5 Dec: the Siparişler table keeps every column'))
const number = (pattern: RegExp) => Number(pattern.exec(block)?.[1])

// Siparişler: seven columns need 940 px of content plus 14 paddings (8 px at the least = 1052 px); below that the Birim Fiyat column
// gives way and the unit price moves into each product line, so a 980 px content area (1262 px window, menu open) does not scroll.
describe('Siparişler desktop table width', () => {
  const sevenContent = number(/var\(--rr-cols, (\d+)px\)/)
  const sevenCount = number(/var\(--rr-ncols, (\d+)\)/)
  const minPadding = number(/clamp\((\d+)px,/)

  it('keeps at least 8 px of cell padding and sizes min-width from the columns', () => {
    expect(minPadding).toBeGreaterThanOrEqual(8)
    const columns = [...block.matchAll(/col\.rr-c-(?:order|buyer|price|cargo|inv|act) \{ width: calc\((\d+)px \+ 2/g)].map(match => Number(match[1]))
    expect(columns).toHaveLength(6)
    expect(columns.reduce((sum, width) => sum + width, 0) + 235).toBe(sevenContent)
    expect(sevenCount).toBe(14)
  })

  it('switches to six columns with the price in the product line when the table room is below the seven-column minimum', () => {
    const switchWidth = number(/@container ordtbl \(max-width: (\d+)px\)/) + 1
    expect(switchWidth).toBe(sevenContent + sevenCount * minPadding)
    const compact = block.slice(block.indexOf('@container ordtbl'))
    const sixContent = number(/--rr-cols: (\d+)px; --rr-ncols: 12/)
    expect(sixContent).toBe(sevenContent - 71)
    expect(sixContent + 12 * 8).toBeLessThanOrEqual(980)
    expect(compact).toContain('--rr-op-fit: 8px')
    expect(compact).toContain('col.rr-c-price')
    expect(compact).toContain('.rr-pline .rr-card-only { display: block; }')
    expect(compact).toContain('.rr-pline .rr-desk-qty { display: inline;')
  })

  it('shows the quantity note only in the compact table (the phone cards show the price row alone)', () => {
    expect(css).toContain('.rr-pline .rr-desk-qty { display: none; }')
  })
})
