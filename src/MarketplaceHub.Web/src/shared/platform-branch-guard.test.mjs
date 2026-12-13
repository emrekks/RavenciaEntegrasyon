import { readdirSync, readFileSync } from 'node:fs'
import { join, relative } from 'node:path'
import { describe, expect, it } from 'vitest'
import { compare, isScanned, measureAll, scan } from '../../scripts/platform-branch-lib.mjs'

// The platform-branch ratchet (scripts/check-platform-branches.mjs runs the same comparison): this file tests the barrier itself
// and holds the repository to the recorded baseline, so `npm test` in CI fails when a comparison against a marketplace code is added.
const forms = code => scan('src/a.ts', code).map(hit => hit.form)

describe('platform branch measure', () => {
  it.each([
    ["if (code === 'N11' || 'PTTAVM' !== other) a()", ['comparison', 'comparison']],
    ["const a = x.trim().toUpperCase() === 'SHOPIFY'", ['comparison']],
    ["switch (c) { case 'TRENDYOL': case 'HEPSIBURADA': return 1 }", ['case', 'case']],
    ["const a = name.includes('PTTAVM'); const b = set.has('N11')", ['membership', 'membership']],
    ["const a = ['PTTAVM', 'SHOPIFY'].includes(code)", ['list']],
    ["const s = new Set(['SHOPIFY', 'PTTAVM'])", ['list']],
    ["const a = (code as string) === 'TRENDYOL_EFATURAM'", ['comparison']]
  ])('counts %s', (code, expected) => expect(forms(code)).toEqual(expected))

  it.each([
    ["const names = { TRENDYOL: 'Trendyol', N11: 'N11' }; run('N11'); return 'PTTAVM'"],
    ["// x === 'N11'\nconst s = \"x === 'N11'\"; const t = `${a} === 'N11'`"],
    ["const a = x === 'n11' || x === 'OTHER'; const b = ['A', 'B'].includes(x)"]
  ])('does not count a value, a comment or text: %s', code => expect(forms(code)).toEqual([]))

  it('scans product code only', () => {
    expect(isScanned('src/features/a.tsx')).toBe(true)
    for (const path of ['src/features/a.test.tsx', 'src/shared/size-guard.test.mjs', 'src/test/setup.ts', 'src/shared/platform-names.ts', 'src/shared/api-types.ts', 'scripts/x.ts', 'src/a.d.ts'])
      expect(isScanned(path)).toBe(false)
  })
})

describe('platform branch comparison', () => {
  const baseline = { 'src/a.ts': 2 }
  it('passes when nothing grew and reports what fell', () => {
    expect(compare({ 'src/a.ts': 1 }, baseline)).toEqual({ failures: [], lowered: ['src/a.ts: 1 < 2'] })
    expect(compare({}, baseline).lowered).toHaveLength(1)
  })
  it('fails for growth and for a new file with a branch', () => {
    expect(compare({ 'src/a.ts': 3, 'src/b.ts': 1 }, baseline).failures).toHaveLength(2)
  })
  it('fails on an added comparison (self-test)', () => {
    const before = { 'src/a.ts': "if (code === 'N11') a()\n" }
    const recorded = measureAll(before)
    expect(compare(measureAll(before), recorded).failures).toEqual([])
    const added = { 'src/a.ts': "if (code === 'N11') a()\nif (code === 'SHOPIFY') b()\n" }
    expect(compare(measureAll(added), recorded).failures).toHaveLength(1)
    expect(compare(measureAll({ ...before, 'src/new.tsx': "const x = y !== 'PTTAVM'" }), recorded).failures).toHaveLength(1)
  })
})

describe('platform branches in the repository', () => {
  const root = join(import.meta.dirname, '..', '..')
  const walk = directory => readdirSync(directory, { withFileTypes: true }).flatMap(entry => entry.isDirectory() ? (entry.name === 'node_modules' ? [] : walk(join(directory, entry.name))) : [join(directory, entry.name)])
  it('no file gained a branch against scripts/platform-branch-baseline.json (lower the baseline when a count fell: node scripts/check-platform-branches.mjs --write-baseline)', () => {
    const sources = Object.fromEntries(walk(join(root, 'src')).map(file => relative(root, file).replace(/\\/g, '/')).filter(isScanned).map(path => [path, readFileSync(join(root, path), 'utf8')]))
    const baseline = JSON.parse(readFileSync(join(root, 'scripts', 'platform-branch-baseline.json'), 'utf8')).files
    const { failures, lowered } = compare(measureAll(sources), baseline)
    expect(failures).toEqual([])
    if (lowered.length) console.log(`${lowered.length} file(s) fell below the baseline: lower it (node scripts/check-platform-branches.mjs --write-baseline).`)
  })
})
