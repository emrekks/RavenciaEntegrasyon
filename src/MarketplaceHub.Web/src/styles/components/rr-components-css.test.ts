import { describe, expect, it } from 'vitest'

// node:fs without @types/node, the way orders-sade-css.test.ts reads files.
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
const testFileUrl = import.meta.url
const css = fs.readFileSync(new URL('./rr-components.css', testFileUrl), 'utf8')

// The long barcode / stock code lines of the Siparişler and İadeler product cells (never nowrap, never past the cell) are measured
// in a browser by tests/visual/css-contracts.mjs (orders-table, returns-table); this file keeps the rule that no browser check reaches.
describe('card İşlemler menu', () => {
  it('opens under the trigger on phones: the bottom-sheet rules skip a dropdown anchor', () => {
    const sheet = css.slice(css.indexOf('every menu and popover opens as a sheet from the bottom'))
    expect(sheet).toMatch(/\.rr-anchor:not\(\.rr-dropdown\) > :is\(\.rr-menu, \.rr-pop\):not\(\.rr-static\) \{ position: fixed !important/)
    expect(sheet).not.toMatch(/\.rr-anchor > :is\(\.rr-menu, \.rr-pop\):not\(\.rr-static\) \{ position: fixed/)
    expect(sheet).toMatch(/\.rr-anchor\.rr-dropdown > \.rr-anchor-scrim \{ background: transparent/)
  })
})
