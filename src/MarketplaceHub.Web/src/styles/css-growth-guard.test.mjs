import { readdirSync, readFileSync } from 'node:fs'
import { join, relative, resolve } from 'node:path'
import { describe, expect, it } from 'vitest'
import { compare, declarationsAndSelectors, frozenSheets, importedIntoLayers, lowerBaseline, measureAll, raises, unlayeredRules } from '../../scripts/css-growth-lib.mjs'

// ARC-015 / UX-007 (O4): new CSS is written inside an @layer and the old global stylesheets are frozen. This file tests the barrier
// itself (scripts/check-css-growth.mjs runs the same comparison in CI): a frozen sheet that grows, a new stylesheet with an
// unlayered rule and a baseline that would rise must all be caught, and a layered new file must pass. The check, the baseline
// writer and Validate's raise gate read the baseline with the same rules (scripts/css-growth-rules.mjs).
const web = resolve(import.meta.dirname, '../..')
const baseline = JSON.parse(readFileSync(join(web, 'scripts', 'css-growth-baseline.json'), 'utf8'))

function cssFiles(directory) {
  return readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
    const full = join(directory, entry.name)
    if (entry.isDirectory()) return cssFiles(full)
    return entry.name.endsWith('.css') ? [full] : []
  })
}
const files = Object.fromEntries(cssFiles(join(web, 'src')).map(file => [relative(web, file).replace(/\\/g, '/'), readFileSync(file, 'utf8')]))
const layered = importedIntoLayers(files['src/app.css'])
const measure = changed => measureAll({ ...files, ...changed }, layered)

describe('unlayered rule counter', () => {
  it('counts the style rules outside every @layer, also inside media, supports and container blocks', () => {
    expect(unlayeredRules('.a { color: red; } @media (min-width: 1px) { .b { color: red; } .c { color: red; } } @container x (min-width: 1px) { .d { color: red; } }')).toBe(4)
  })
  it('counts nothing inside a layer block, a layer inside a media block, or a layer statement', () => {
    expect(unlayeredRules('@layer features { .a { color: red; } @media (min-width: 1px) { .b { color: red; } } }')).toBe(0)
    expect(unlayeredRules('@media (min-width: 1px) { @layer features { .a { color: red; } } }')).toBe(0)
    expect(unlayeredRules('@layer reset, base; @import "x.css" layer(x);')).toBe(0)
  })
  it('counts a frozen sheet\'s declarations and selectors, not its comments', () => {
    expect(declarationsAndSelectors('/* why */\n.a, .b { color: red; margin: 0; }\n@media (min-width: 1px) { .c { color: blue; } }')).toEqual({ declarations: 3, selectors: 3 })
  })
  it('does not count keyframes, font faces and properties (nothing to layer)', () => {
    expect(unlayeredRules('@keyframes spin { from { opacity: 0; } to { opacity: 1; } } @font-face { font-family: x; } @property --a { syntax: "*"; inherits: false; }')).toBe(0)
  })
  it('knows which stylesheets src/app.css imports into a layer', () => {
    expect([...layered].sort()).toEqual(['src/styles/cargo-logos.css', 'src/styles/motion.css', 'src/styles/tokens.css'])
  })
})

describe('the frozen global stylesheets', () => {
  it('are the old unlayered sheets: every one exists, holds unlayered rules, has recorded declaration and selector ceilings and none is a layered import', () => {
    for (const sheet of frozenSheets) {
      expect(files[sheet], sheet).toBeDefined()
      expect(layered.has(sheet), sheet).toBe(false)
      expect(baseline[sheet]?.declarations, sheet).toBeGreaterThan(0)
      expect(baseline[sheet]?.selectors, sheet).toBeGreaterThan(0)
      expect(baseline[sheet]?.unlayered, sheet).toBeGreaterThan(0)
    }
  })

  it('the baseline is in the current format: no line counts, no unlayered record for a file that is not frozen (a legacy mark instead)', () => {
    for (const [file, entry] of Object.entries(baseline)) {
      expect(entry.lines, file).toBeUndefined()
      if (frozenSheets.includes(file)) expect(entry.legacy, file).toBeUndefined()
      else expect(entry.unlayered, file).toBeUndefined()
      if (entry.legacy !== undefined) expect(entry.legacy, file).toBe(true)
    }
  })

  it('stay at or under their recorded line ceiling and rule count today', () => {
    const { failures } = compare(measure({}), baseline)
    expect(failures).toEqual([])
  })

  it('fail the check when one gains a rule (seeded: a patch appended to design-system.css)', () => {
    const grown = measure({ 'src/styles/design-system.css': `${files['src/styles/design-system.css']}\n.rr-new-fix { color: red; }\n` })
    const { failures } = compare(grown, baseline)
    expect(failures.some(message => message.startsWith('src/styles/design-system.css: bildirim'))).toBe(true)
    expect(failures.some(message => message.startsWith('src/styles/design-system.css: seçici'))).toBe(true)
    expect(failures.some(message => message.startsWith('src/styles/design-system.css: katmansız kural'))).toBe(true)
  })

  it('fail the check when an existing rule gains a declaration or a selector (no new rule, no new line)', () => {
    const text = files['src/styles/segments.css']
    const firstRule = /^([^{}@/][^{}]*)\{/m
    const withDeclaration = text.replace(firstRule, (rule, selector) => `${selector}{ outline: 0; `)
    expect(compare(measure({ 'src/styles/segments.css': withDeclaration }), baseline).failures.map(message => message.replace(/ \d.*/, ''))).toEqual(['src/styles/segments.css: bildirim'])
    const withSelector = text.replace(firstRule, (rule, selector) => `${selector.trimEnd()}, .rr-new-hook {`)
    expect(compare(measure({ 'src/styles/segments.css': withSelector }), baseline).failures.map(message => message.replace(/ \d.*/, ''))).toEqual(['src/styles/segments.css: seçici'])
  })

  it('pass when one only gains a comment (the line count used to fail it)', () => {
    const commented = `/* Bu kural neden burada: sekmeler tek satırda kalsın. */\n${files['src/styles/segments.css']}\n/* son */\n`
    expect(compare(measure({ 'src/styles/segments.css': commented }), baseline).failures).toEqual([])
  })

  it('fail the check when a rule is added inside an existing line count (seeded: a rule on a line freed by joining two)', () => {
    const text = files['src/styles/menus.css']
    const joined = text.replace(/\n/, ' ').concat('.rr-new-fix { color: red; }')
    const { failures } = compare(measure({ 'src/styles/menus.css': joined }), baseline)
    expect(failures.some(message => message.includes('katmansız kural'))).toBe(true)
  })

  it('may shrink: a sheet with a rule removed passes and the lowered baseline is reported', () => {
    const smaller = files['src/styles/segments.css'].split('\n').slice(0, -10).join('\n')
    const { failures, lowered } = compare(measure({ 'src/styles/segments.css': smaller }), baseline)
    expect(failures).toEqual([])
    expect(lowered.some(message => message.startsWith('src/styles/segments.css'))).toBe(true)
  })

  it('cannot be written back higher: --write-baseline keeps the old ceiling of a grown sheet, and the check still fails', () => {
    const grown = measure({ 'src/styles/responsive.css': `${files['src/styles/responsive.css']}\n.a { color: red; }\n` })
    const written = lowerBaseline(grown, baseline)
    expect(written['src/styles/responsive.css']).toEqual(baseline['src/styles/responsive.css'])
    expect(raises(baseline, written)).toEqual([])
    expect(compare(grown, written).failures.some(message => message.startsWith('src/styles/responsive.css'))).toBe(true)
  })

  it('a hand-raised ceiling is what the raise gate demands a reason for', () => {
    const raised = { ...baseline, 'src/styles/responsive.css': { ...baseline['src/styles/responsive.css'], declarations: baseline['src/styles/responsive.css'].declarations + 1 } }
    expect(raises(baseline, raised)).toEqual([{ file: 'src/styles/responsive.css', metric: 'declarations', from: baseline['src/styles/responsive.css'].declarations, to: baseline['src/styles/responsive.css'].declarations + 1 }])
    expect(raises(baseline, baseline)).toEqual([])
  })
})

describe('new stylesheets', () => {
  it('fail when they hold a rule outside an @layer (seeded: a new feature file written the old way)', () => {
    const { failures } = compare(measure({ 'src/features/new/new-screen.css': '.rr-new { color: red; }\n' }), baseline)
    expect(failures).toEqual([expect.stringContaining('src/features/new/new-screen.css: katmansız kural 1 > taban 0')])
  })

  it('pass when every rule sits inside an @layer, media blocks included', () => {
    const text = '@layer features {\n  .rr-new { color: red; }\n  @media (min-width: 1px) { .rr-new { color: blue; } }\n}\n@media (min-width: 1px) { @layer pages { .rr-new { color: green; } } }\n'
    expect(compare(measure({ 'src/features/new/new-screen.css': text }), baseline).failures).toEqual([])
  })

  it('still carry the !important, :root and repeated-class limits of every stylesheet', () => {
    const { failures } = compare(measure({ 'src/features/new/new-screen.css': '@layer features { .rr-new.rr-new { color: red !important; } }\n' }), baseline)
    expect(failures.map(message => message.replace(/ \(.*/, ''))).toEqual([
      'src/features/new/new-screen.css: !important 1 > taban 0',
      'src/features/new/new-screen.css: sınıf tekrarı 1 > taban 0',
    ])
  })

  it('are not held to a line ceiling (only the frozen sheets are)', () => {
    const text = `@layer features {\n${'  .rr-new { color: red; }\n'.repeat(500)}}\n`
    expect(compare(measure({ 'src/features/new/new-screen.css': text }), baseline).failures).toEqual([])
  })
})

describe('the older feature stylesheets', () => {
  const name = 'src/features/marketplace/orders-sade.css'

  it('are marked legacy and keep no count of their unlayered rules: adding a rule to one is not held (the next step of O4, per feature)', () => {
    expect(baseline[name]).toMatchObject({ legacy: true })
    expect(baseline[name].unlayered).toBeUndefined()
    const { failures } = compare(measure({ [name]: `${files[name]}\n.rr-new-fix { color: red; }\n` }), baseline)
    expect(failures).toEqual([])
  })

  it('do not make --write-baseline raise anything after other work grew them (the four false alarms of 12-19 Dec 2026)', () => {
    // Another branch grew a legacy file; this one lowers a frozen sheet and writes the baseline.
    const lowered = files['src/styles/segments.css'].split('\n').slice(0, -10).join('\n')
    const current = measure({ [name]: `${files[name]}\n${'.rr-other-branch { color: red; }\n'.repeat(20)}`, 'src/styles/segments.css': lowered })
    const written = lowerBaseline(current, baseline)
    expect(raises(baseline, written)).toEqual([])
    expect(written[name]).toEqual(baseline[name])
    expect(written['src/styles/segments.css'].declarations).toBeLessThan(baseline['src/styles/segments.css'].declarations)
  })

  it('lose the legacy mark once fully layered, and are then held at 0 like a new file', () => {
    const layeredText = `@layer features {\n${files[name]}\n}\n`
    const written = lowerBaseline(measure({ [name]: layeredText }), baseline)
    expect(written[name]?.legacy).toBeUndefined()
    expect(compare(measure({ [name]: `${layeredText}.rr-back { color: red; }\n` }), written).failures).toEqual([expect.stringContaining(`${name}: katmansız kural 1 > taban 0`)])
  })

  it('are never added by --write-baseline: a new file stays held to @layer', () => {
    const current = measure({ 'src/features/new/new-screen.css': '.rr-new { color: red; }\n' })
    expect(lowerBaseline(current, baseline)['src/features/new/new-screen.css']).toBeUndefined()
  })
})

describe('the cascade layer order', () => {
  it('is declared in src/styles/layer-order.css, the first import of main.tsx, before any layered file relies on it', () => {
    expect(files['src/styles/layer-order.css']).toMatch(/@layer reset, tokens, base, components, layouts, features, utilities, reference-typography, legacy, pages, responsive;/)
    expect(files['src/app.css']).not.toMatch(/@layer reset/)
    expect(readFileSync(join(web, 'src', 'main.tsx'), 'utf8').split(/\r?\n/)[0]).toBe("import './styles/layer-order.css'")
  })

  it('is written into index.html with the same names, as the first style of <head> and ahead of every stylesheet link', () => {
    const html = readFileSync(join(web, 'index.html'), 'utf8')
    const names = text => /@layer\s+([^;{]+);/.exec(text)[1].split(',').map(name => name.trim())
    const inline = /<style data-layer-order>([^<]*)<\/style>/.exec(html)
    expect(names(inline[1])).toEqual(names(files['src/styles/layer-order.css']))
    expect(html.match(/<style\b/g)).toHaveLength(1)
    expect(inline.index).toBeLessThan(html.search(/<link[^>]*rel="stylesheet"/))
    expect(inline.index).toBeLessThan(html.indexOf('<script'))
  })

  it('names every layer any stylesheet uses: an undeclared layer would be appended above all the others', () => {
    const declared = /@layer\s+([^;{]+);/.exec(files['src/styles/layer-order.css'])[1].split(',').map(name => name.trim())
    expect(new Set(declared).size).toBe(declared.length)
    const used = []
    for (const [name, text] of Object.entries(files)) {
      const code = text.replace(/\/\*[\s\S]*?\*\//g, '')
      // An anonymous layer (`@layer { … }`, `@import … layer;`) is read as '' and fails as well: it has no place in the order either.
      for (const match of code.matchAll(/@layer\b([^;{]*)[;{]/g)) for (const layer of match[1].split(',')) used.push([name, layer.trim()])
      for (const match of code.matchAll(/@import\s[^;]*\slayer\b(?:\(([^)]*)\))?/g)) used.push([name, (match[1] ?? '').trim()])
    }
    expect(used.length).toBeGreaterThan(0)
    expect(used.filter(([, layer]) => !declared.includes(layer))).toEqual([])
  })

  it('holds no rule yet in the layers kept for the old stylesheets and for the rules that must beat them', () => {
    // P0 only declares them: `pages` and `responsive` moved above `utilities` and `reference-typography`, which changes nothing
    // while they are empty. A rule put into one of them is a deliberate later step, taken with its own proof.
    // The first deliberate step (ARC-015, 21 Dec 2026): the shared rr-components.css puts its plain rules into `legacy`, the layer above
    // every layer they already beat, with a computed-style proof (tests/visual/cascade-allow.json, rule layer-rr-components). Nothing else may.
    const legacyAllowed = new Set(['src/styles/components/rr-components.css'])
    for (const [name, text] of Object.entries(files)) {
      const code = text.replace(/\/\*[\s\S]*?\*\//g, '')
      expect(code, name).not.toMatch(/@layer\s+(pages|responsive)\b[^;{]*\{|\slayer\((pages|responsive)\b/)
      if (!legacyAllowed.has(name)) expect(code, name).not.toMatch(/@layer\s+legacy\b[^;{]*\{|\slayer\(legacy\b/)
    }
  })
})
