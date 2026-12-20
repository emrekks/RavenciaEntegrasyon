import { describe, expect, it } from 'vitest'

// The owner's rule (17 Dec 2026): screen text never uses " · " between parts; a comma, a line of its own, a badge or a
// label and its value instead. These files were cleaned of it (20 Dec 2026) and stay so; their comments may still quote
// the old wording. A file cleaned later joins the list.
// node:fs without @types/node, the way validate-editor.test.ts reads files; the URL is built from a variable so the
// bundler does not turn it into an asset address.
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as { readFileSync(path: URL, encoding: 'utf8'): string }
const here = import.meta.url

const cleaned = [
  '../app/BottomDock.tsx',
  '../app/NotificationDetail.tsx',
  '../features/marketplace/MappingConflictsPanel.tsx',
  '../features/marketplace/mappings/MappingPages.tsx',
  '../features/marketplace/mappings/mapping-pages/CategoryAttributeWorkspace.tsx',
  '../features/marketplace/mappings/mapping-pages/ValueMappingEditors.tsx',
  '../features/marketplace/orders/ManualResendDialog.tsx',
  '../features/marketplace/orders/OrderMetricCards.tsx',
  '../features/marketplace/orders/ShipmentPages.tsx',
  './ui/metric-store-tip.tsx'
]

// The code of a file without its comments: block comments, and line comments that start a line or follow a space
// (a "//" inside a URL string has no space before it).
function codeOf(source: string) {
  return source.replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|\s)\/\/.*$/gm, '$1')
}

describe('no middle dot between parts of screen text', () => {
  it('reads code, not comments', () => {
    expect(codeOf('const a = 1 // "17 paket · 20 adet"\n/* x · y */ const b = `${a}, 2`')).not.toContain('·')
    expect(codeOf("const text = `${a} · ${b}`")).toContain(' · ')
  })

  it.each(cleaned)('%s has none', file => {
    const lines = codeOf(fs.readFileSync(new URL(file, here), 'utf8')).split('\n')
    expect(lines.filter(line => line.includes('·')).map(line => line.trim().slice(0, 160))).toEqual([])
  })
})
