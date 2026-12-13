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
    const columns = [...block.matchAll(/col\.rr-c-(?:order|buyer|price|cargo|inv|act) \{ width: max\(calc\((?:var\(--rr-ow, )?(\d+)px\)? \+ 2/g)].map(match => Number(match[1]))
    expect(columns).toHaveLength(6)
    expect(columns.reduce((sum, width) => sum + width, 0) + 230).toBe(sevenContent)
    expect(sevenCount).toBe(14)
  })

  it('keeps the order column wide enough for its longest nowrap line (Sipariş Tarihi + checkbox) with 8 px to spare, and gives the buyer what is left', () => {
    expect(number(/col\.rr-c-inv \{ width: max\(calc\((\d+)px/)).toBeGreaterThanOrEqual(125)
    expect(number(/col\.rr-c-order \{ width: max\(calc\(var\(--rr-ow, (\d+)px/)).toBeGreaterThanOrEqual(218)
    expect(number(/col\.rr-c-buyer \{ width: max\(calc\((\d+)px/)).toBeGreaterThanOrEqual(88)
  })

  it('keeps a tracking number of up to 16 characters on one line and lets a longer value break inside its cell', () => {
    expect(block).toContain(':not(.rr-cargo-long)')
    // 9 Dec: "SND2026101300417" measured 128.1 px in the CI browser's wide fallback font (Inter is not bundled), 2.9 px from the cell edge at
    // 1262 and 1336 px; the cargo column holds it inside its content box (the Bilgiler column gives the 5 px back).
    expect(number(/col\.rr-c-cargo \{ width: max\(calc\((\d+)px/)).toBeGreaterThanOrEqual(128)
  })

  it('caps the Bilgiler column and shares the rest of a wide table among the other columns in proportion', () => {
    const cap = number(/--rr-cap: (\d+)px/)
    expect(cap).toBeGreaterThanOrEqual(420)
    expect(cap).toBeLessThanOrEqual(480)
    const fractions = (text: string) => Object.fromEntries([...text.matchAll(/--rr-f-(order|buyer|price|cargo|inv|act): ([\d.]+)/g)].map(match => [match[1], Number(match[2])]))
    const capAt = block.indexOf('--rr-cap:')
    const base = fractions(block.slice(capAt, block.indexOf('}', capAt)))
    const shares = Object.values(base)
    expect(shares).toHaveLength(6)
    expect(shares.reduce((sum, share) => sum + share, 0)).toBeCloseTo(1, 3)
    // From a table box of 1560 px (a 1920 px screen) the Actions column takes a little from the Customer column (owner, 6 Dec): only those two
    // fractions are overridden, the other four stay, and the set still sums to 1 (the table keeps its width).
    expect(number(/@container ordtbl \(min-width: (\d+)px\)/)).toBe(1560)
    const wideAt = block.indexOf('@container ordtbl (min-width:')
    const wide = fractions(block.slice(wideAt, block.indexOf('\n}', wideAt)))
    expect(Object.keys(wide).sort()).toEqual(['act', 'buyer'])
    expect(wide.act).toBeGreaterThan(base.act)
    expect(wide.buyer).toBeLessThan(base.buyer)
    expect(Object.values({ ...base, ...wide }).reduce((sum, share) => sum + share, 0)).toBeCloseTo(1, 3)
    expect(block).toContain('col.rr-c-prod { width: auto; }')
    expect(block.match(/\(100cqw - var\(--rr-cap\)\)/g)).toHaveLength(6)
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

  // 13 Dec: with the buyer folded into the order cell (no Alıcı column, a 1025-1247 px window) the table drops that column's 88 px + 2 paddings, so a 951 px content
  // area (949 px table, 1231 px window) holds it without scrolling; with the column (from 1248 px) the table needs 965 px = a 967 px content area.
  it('sizes the table without the buyer column from its own columns, so it fits a 949 px table', () => {
    const compact = block.slice(block.indexOf('@container ordtbl'))
    const six = number(/--rr-cols: (\d+)px; --rr-ncols: 12/)
    const noBuyer = /rr-no-buyer \{ --rr-cols: (\d+)px; --rr-ncols: (\d+); --rr-ow: (\d+)px; \}/.exec(compact)
    expect(Number(noBuyer?.[1])).toBe(six - 88)
    expect(Number(noBuyer?.[2])).toBe(10)
    // the order column holds "Alıcı: name [tag]" (211 px: label 38 + name 97 + tag 66 + gaps) next to the 26 px checkbox: 242 px of content, the product column gives 24 px back
    expect(Number(noBuyer?.[3])).toBeGreaterThanOrEqual(242)
    expect(Number(noBuyer?.[1]) + Number(noBuyer?.[2]) * 8).toBeLessThanOrEqual(949)
    expect(six + 12 * 8).toBeLessThanOrEqual(1248 - 281 - 2)
    const page = fs.readFileSync(new URL('../../features/marketplace/orders/OrdersPage.tsx', testFileUrl), 'utf8')
    expect(page).toContain('(min-width: 1025px) and (max-width: 1247px)')
  })

  it('keeps Alıcı, name and tag of the order cell on one line: the name shortens, label and tag stay', () => {
    expect(block).toContain('small.rr-buyer-inline.rr-buyer-inline { display: flex; align-items: center; white-space: nowrap;')
    expect(block).toContain('.rr-buyer-name { flex: 0 1 auto; min-width: 0; margin-left: 4px; overflow: hidden; text-overflow: ellipsis; }')
  })

  it('shows the quantity note only in the compact table (the phone cards show the price row alone)', () => {
    expect(css).toContain('.rr-pline .rr-desk-qty { display: none; }')
  })
})
