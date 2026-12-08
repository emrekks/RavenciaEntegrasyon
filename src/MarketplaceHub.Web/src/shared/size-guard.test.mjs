import { describe, expect, it } from 'vitest'
import { compare, isGenerated, limits, measureAll, measureFile } from '../../scripts/size-lib.mjs'

// The size ratchet (scripts/check-size.mjs runs the same comparison in CI): this file tests the barrier itself.
const body = count => Array.from({ length: count }, (_, index) => `  const v${index} = ${index}`).join('\n')

describe('size measures', () => {
  it('counts lines over the length limit, with LF and CRLF alike', () => {
    const text = `${'x'.repeat(limits.lineLength)}\n${'x'.repeat(limits.lineLength + 1)}\r\nshort\r\n`
    expect(measureFile('src/a.ts', text)).toMatchObject({ fileLines: 3, longLines: 1 })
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
  it('skips the generated api-types file', () => {
    expect(isGenerated('src/shared/api-types.ts')).toBe(true)
    expect(measureAll({ 'src/shared/api-types.ts': `${'x\n'.repeat(limits.fileLines + 1)}` })).toEqual({ files: {}, longLines: {}, functions: {} })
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
