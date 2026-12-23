import { describe, expect, it } from 'vitest'

// node:fs without @types/node, the way dashboard-sade-css.test.ts reads files.
const fs = (globalThis as unknown as { process: { getBuiltinModule(name: string): unknown } }).process.getBuiltinModule('node:fs') as {
  readFileSync(path: URL, encoding: 'utf8'): string
  readdirSync(path: URL, options: { recursive: true }): string[]
}
const testFileUrl = import.meta.url
const sourceRoot = new URL('../', testFileUrl)
const sheets = fs.readdirSync(sourceRoot, { recursive: true }).map(file => file.replace(/\\/g, '/')).filter(file => file.endsWith('.css'))
const read = (file: string) => fs.readFileSync(new URL(file, sourceRoot), 'utf8')

// Rules of this kind that are there today, by sheet and selector. Entries are only ever removed (a fixed one may stay
// listed until then: the test fails on one that is not listed).
const universalSiblingRules = [
  'shared/components/card-background-icon.css: .rv-card-bg ~ *'
]

// The selectors whose last part follows + or ~ and names nothing of its own (*, :not(…), :where(…), a bare state).
function universalSiblings(source: string) {
  return [...source.replace(/\/\*[\s\S]*?\*\//g, '').matchAll(/([^{};]+)\{/g)].flatMap(([, prelude]) => {
    // Brackets are emptied, so a comma or a combinator inside :is(…) does not split the selector.
    let depth = 0
    const flat = prelude.replace(/[()]|[^()]+/g, part => part === '(' ? (depth++ ? '' : '(') : part === ')' ? (--depth ? '' : ')') : depth ? '' : part)
    return flat.split(',').map(selector => selector.trim()).filter(selector => /[+~]\s*(?:\*|:(?!is\(|has\())[^\s>+~.#[]*$/.test(selector))
  })
}

describe('stylesheets', () => {
  // ".invoice-workspace-preview-line > * + *" made Chrome restyle ~3 500 elements of Siparişler whenever anything was added to
  // the page: the phone menu opened ~40 % slower (5 333 against 1 879 elements on a 4x slowed CPU).
  it('has no rule ending in a universal sibling beyond the listed ones', () => {
    expect(sheets).toContain('styles/design-system.css')
    expect(sheets.length).toBeGreaterThan(10)
    const found = sheets.flatMap(file => universalSiblings(read(file)).map(selector => `${file}: ${selector}`))
    const allowed = [...universalSiblingRules]
    expect(found.filter(rule => { const at = allowed.indexOf(rule); if (at >= 0) allowed.splice(at, 1); return at < 0 })).toEqual([])
    expect(read('styles/design-system.css')).toContain('.invoice-workspace-preview-line > :where(:not(:first-child)) {')
  })
})
