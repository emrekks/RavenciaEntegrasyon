import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import { describe, expect, it } from 'vitest'
import { compare, isGenerated, isTestFile, limits, measureAll, measureFile } from '../../scripts/size-lib.mjs'

// The size ratchet (scripts/check-size.mjs runs the same comparison in CI): this file tests the barrier itself.
const body = count => Array.from({ length: count }, (_, index) => `  const v${index} = ${index}`).join('\n')

describe('size measures', () => {
  it('counts lines over the length limit, with LF and CRLF alike', () => {
    const text = `${'x'.repeat(limits.lineLength)}\n${'x'.repeat(limits.lineLength + 1)}\r\nshort\r\n`
    expect(measureFile('src/a.ts', text)).toMatchObject({ fileLines: 3, longLines: 1, longLineChars: 1 })
    expect(measureFile('src/a.ts', text.replace(/\r\n/g, '\n'))).toMatchObject({ fileLines: 3, longLines: 1 })
  })
  it('measures a function over the limit by name, a component and an arrow assigned to a const alike', () => {
    const text = `export function Big() {\n${body(limits.functionLines)}\n}\nexport const Arrow = () => {\n${body(limits.functionLines + 5)}\n}\nfunction small() {\n${body(10)}\n}\n`
    const { functions } = measureFile('src/a.tsx', text)
    expect(functions.Big).toBe(limits.functionLines + 2)
    expect(functions.Arrow).toBe(limits.functionLines + 7)
    expect(functions.small).toBeUndefined()
  })
  it('names an anonymous callback after the function around it', () => {
    const text = `describe('x', () => {\n${body(limits.functionLines + 1)}\n})\n`
    expect(Object.keys(measureFile('src/a.test.ts', text).functions)).toEqual(['file/<anonymous>'])
  })
  it('measures every function of a repeated name, the longest first, so a second long one is new debt', () => {
    const big = (name, count) => `function ${name}() {\n${body(count)}\n}\n`
    const nested = (outer, count) => `function ${outer}() {\n${big('render', count)}}\n`
    const one = nested('a', limits.functionLines + 20) + nested('b', 10)
    const two = nested('b', limits.functionLines + 5) + nested('a', limits.functionLines + 20)
    const only = text => Object.fromEntries(Object.entries(measureFile('src/a.ts', text).functions).filter(([name]) => name.startsWith('render')))
    expect(only(one)).toEqual({ render: limits.functionLines + 22 })
    expect(only(two)).toEqual({ render: limits.functionLines + 22, 'render (2)': limits.functionLines + 7 })
    expect(compare({ functions: only(two) }, { functions: only(one) }).failures).toHaveLength(1)
  })
  it('counts code lines only: comments, JSX comments and blank lines are free, a string or template that holds "//" is code', () => {
    const comments = `// ${'c'.repeat(300)}\n/**\n * ${'d'.repeat(300)}\n */\n\n`
    // 300 code lines (the limit) plus a long comment and a blank line inside: counted with them the function would be over it.
    const text = `${comments}export function Big() {\n${body(limits.functionLines - 2)}\n  // ${'e'.repeat(300)}\n\n}\n`
    expect(measureFile('src/a.ts', text)).toEqual({ fileLines: limits.functionLines, longLines: 0, longLineChars: 0, functions: {} })
    expect(measureFile('src/a.ts', text.replace('  // e', '  const late = 1 // e')).functions).toEqual({ Big: limits.functionLines + 1 })
    const jsx = "export const A = () => (\n  <p>\n    {/* a comment */}\n    // shown as text\n  </p>\n)\nconst url = 'https://x' // c\nconst t = `a\n// b\n`\n"
    // Ten lines, the JSX comment line alone is free.
    expect(measureFile('src/a.tsx', jsx).fileLines).toBe(9)
  })
  it('holds a long code line in a source file, also one with a long trailing comment, but not a long comment line', () => {
    const long = `  render(<Dialog title="${'x'.repeat(limits.lineLength)}" />)`
    expect(measureFile('src/features/a/A.tsx', `export const f = () => {\n${long}\n}\n`).longLines).toBe(1)
    expect(measureFile('src/a.ts', `const a = 1 // ${'y'.repeat(limits.lineLength)}\n`).longLines).toBe(1)
    expect(measureFile('src/a.ts', `// ${'y'.repeat(limits.lineLength)}\nconst a = 1\n`).longLines).toBe(0)
  })
  it('holds no test file to the line length (the 260-character render line of 19 Dec 2026), but to the function and file limits', () => {
    const long = `  render(<FilterPriceStockWindow open onClose={close} filter={filter} variants={variants} title="${'x'.repeat(200)}" />)`
    const test = `import { it } from 'vitest'\nit('x', () => {\n${long}\n})\n`
    expect(measureFile('src/features/a/A.test.tsx', test).longLines).toBe(0)
    expect(compare(measureAll({ 'src/features/a/A.test.tsx': test }), { files: {}, longLines: {}, functions: {} }).failures).toEqual([])
    expect(compare(measureAll({ 'src/features/a/A.tsx': `export const f = () => {\n${long}\n}\n` }), { files: {}, longLines: {}, functions: {} }).failures).toHaveLength(1)
    expect(measureFile('src/a.test.ts', `describe('x', () => {\n${body(limits.functionLines + 1)}\n})\n`).functions).toEqual({ 'file/<anonymous>': limits.functionLines + 3 })
    for (const path of ['src/a.test.tsx', 'src/a.spec.ts', 'src/test/render.tsx', 'src/a/__tests__/b.ts']) expect(isTestFile(path), path).toBe(true)
    for (const path of ['src/a.tsx', 'src/testing-ground/a.ts', 'src/latest.ts']) expect(isTestFile(path), path).toBe(false)
  })
  it('sees a long line that makes way for a longer one, or grows, while the number of long lines stays', () => {
    const line = extra => `const a = '${'x'.repeat(limits.lineLength + extra)}'\n`
    const of = (...extras) => measureAll({ 'src/a.ts': extras.map(line).join('') })
    const recorded = of(10, 50)
    expect(recorded).toMatchObject({ longLines: { 'src/a.ts': 2 }, longLineChars: { 'src/a.ts': 60 + 2 * "const a = ''".length } })
    for (const grown of [of(10, 51), of(200, 50)]) {
      expect(grown.longLines).toEqual(recorded.longLines)
      expect(compare(grown, recorded).failures).toEqual([expect.stringMatching(/^src\/a\.ts: grew from \d+ to \d+ characters beyond 250 in its long lines\.$/)])
    }
    expect(compare(of(50, 10), recorded)).toEqual({ failures: [], lowered: [] })
    expect(compare(of(50), recorded).failures).toEqual([])
    // One more long line is one failure, not two.
    expect(compare(of(10, 50, 1), recorded).failures).toEqual(['src/a.ts: grew from 2 to 3 lines longer than 250 characters.'])
  })
  it('holds the visual check scripts to every limit, and their fixture data to the function and file limits only', () => {
    const long = `export const rows = [${'1, '.repeat(limits.lineLength)}]\n`
    expect(measureFile('tests/visual/layout.mjs', long).longLines).toBe(1)
    expect(measureFile('tests/visual/fixtures/sales.mjs', long)).toEqual({ fileLines: 1, longLines: 0, longLineChars: 0, functions: {} })
    expect(measureFile('tests/visual/fixtures/sales.mjs', `export function rows() {\n${body(limits.functionLines)}\n}\n`).functions).toEqual({ rows: limits.functionLines + 2 })
    // check:size reads the folder: the baseline holds its recorded debt.
    const recorded = JSON.parse(readFileSync(join(process.cwd(), 'scripts', 'size-baseline.json'), 'utf8'))
    expect(Object.keys(recorded.functions).some(key => key.startsWith('tests/visual/'))).toBe(true)
  })
  it('skips the generated api-types file', () => {
    expect(isGenerated('src/shared/api-types.ts')).toBe(true)
    expect(measureAll({ 'src/shared/api-types.ts': `${'x\n'.repeat(limits.fileLines + 1)}` })).toEqual({ files: {}, longLines: {}, longLineChars: {}, functions: {} })
  })
})

describe('size comparison', () => {
  const baseline = { files: { 'src/a.ts': 900 }, longLines: { 'src/a.ts': 3 }, functions: { 'src/a.ts#big': 350 } }
  it('passes when nothing grew and reports what fell', () => {
    const result = compare({ files: { 'src/a.ts': 850 }, longLines: { 'src/a.ts': 3 }, functions: {} }, baseline)
    expect(result.failures).toEqual([])
    expect(result.lowered).toHaveLength(2)
  })
  it('fails for growth, and for a new file, function or long-line file', () => {
    const result = compare({ files: { 'src/a.ts': 901, 'src/b.ts': 801 }, longLines: { 'src/a.ts': 4, 'src/c.ts': 1 }, functions: { 'src/a.ts#big': 351, 'src/a.ts#other': 301 } }, baseline)
    expect(result.failures).toHaveLength(6)
  })
})
