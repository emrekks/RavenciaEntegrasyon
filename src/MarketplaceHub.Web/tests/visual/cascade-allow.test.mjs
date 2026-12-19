import { createHash } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it } from 'vitest'
import { collect, workingTree } from './cascade.mjs'
import { allowDefects, applyAllow, baselineFile, pairKey, readAllow, readSettled, settledRules } from './cascade-allow.mjs'
import { analyse } from './cascade-report.mjs'

// The guard of cascade-allow.json: the file stays a short list of reviewed rules (it was 1,745 single pairs, 1,363 of
// them under one sentence, on 16 Dec 2026), and a rule approves the verified layer move it records and nothing else.
const web = resolve(import.meta.dirname, '../..')
const allow = readAllow()
const baseline = JSON.parse(readFileSync(baselineFile, 'utf8'))
// The rules main already holds with their move; only the others count against the rule ceiling.
const settled = readSettled(allow)

// An in-memory source: src/app.css imports the listed sheets unlayered; a sheet layers its own rules with @layer blocks.
const source = (sheets, tsx = { 'View.tsx': 'export const View = () => <div className="page"><h2 className="title note">x</h2><p className="hint">y</p></div>' }) => {
  const files = { 'src/app.css': Object.keys(sheets).map(name => `@import './${name}';`).join('\n'), ...Object.fromEntries(Object.entries(sheets).map(([name, css]) => [`src/${name}`, css])), ...Object.fromEntries(Object.entries(tsx).map(([name, text]) => [`src/${name}`, text])) }
  return { read: file => files[file] ?? '', list: () => Object.keys(files).filter(file => /\.tsx?$/.test(file)) }
}
// The rule a reviewer would record for the layer moves of one change (what cascade-check.mjs --print-rules writes).
const rulesOf = (report, pairs = 99) => [...report.moves.values()].map((move, at) => ({ id: `rule-${at}`, file: move.file, from: move.from, to: move.to, declarations: move.declarations, fingerprint: move.fingerprint, pairs }))
const check = (before, after, rules, entries = []) => { const report = analyse(source(before), source(after)); return { report, ...applyAllow(report.problems, report.moves, { rules: rules ?? rulesOf(report), entries }) } }

// A feature sheet that stays unlayered, and a shared sheet after it whose .title rules move into @layer features:
// unlayered they beat .note (same specificity, later), layered they lose to it.
const shared = '.title { color: red; margin: 4px; }'
const layered = '@layer features { .title { color: red; margin: 4px; } }'
const feature = '.note { color: blue; }'
const recorded = () => rulesOf(analyse(source({ 'feature.css': feature, 'shared.css': shared }), source({ 'feature.css': feature, 'shared.css': layered })))

describe('cascade-allow.json', () => {
  it('is sound: every rule and entry complete, no wildcard, no duplicate, within the baseline', () => {
    expect(allowDefects(allow, baseline, settled)).toEqual([])
  })

  it('stays small: open rules and single entries are counted by the baseline and the file is a fraction of the 1.6 MB it was', () => {
    expect(allow.rules.filter(rule => !settled.has(rule.id)).length).toBeLessThanOrEqual(baseline.rules)
    expect(allow.entries.length).toBeLessThanOrEqual(baseline.entries)
    expect(baseline.rules).toBeLessThanOrEqual(50)
    expect(readFileSync(resolve(import.meta.dirname, 'cascade-allow.json'), 'utf8').length).toBeLessThan(100_000)
  })

  it('names only what exists: a rule\'s stylesheet still holds declarations in its layer, an entry\'s two selectors still set the property', () => {
    const { declarations } = collect(workingTree(web), { indexHtml: readFileSync(resolve(web, 'index.html'), 'utf8') })
    const dead = []
    for (const rule of allow.rules) if (!declarations.some(declaration => declaration.file === rule.file && (declaration.layer?.split('.')[0] ?? null) === rule.to)) dead.push(`rule ${rule.id}: ${rule.file} has nothing in @layer ${rule.to} any more; remove the rule`)
    const sides = new Set(declarations.map(declaration => `${declaration.file} ${declaration.media ? `[${declaration.media}] ` : ''}${declaration.selector.slice(0, 80)}#${createHash('sha1').update(declaration.selector).digest('hex').slice(0, 8)}`))
    for (const entry of allow.entries) for (const side of entry.pair.slice(entry.pair.indexOf(': ') + 2).split(' | ')) if (!sides.has(side)) dead.push(`entry ${entry.pair}: "${side}" is gone; remove the entry`)
    expect(dead).toEqual([])
  }, 120_000)

  it('refuses the shapes that made the old list unreadable and unreviewable', () => {
    const rule = { id: 'a', commit: 'abc1234', file: 'src/a.css', from: null, to: 'features', declarations: 2, fingerprint: 'a'.repeat(40), pairs: 3, what: 'w', why: 'y', verified: 'v' }
    const entry = { pair: 'color: src/a.css .a#12345678 | src/b.css .b#87654321', reason: 'r', verified: 'v' }
    const limits = { rules: 1, entries: 1 }
    expect(allowDefects({ rules: [rule], entries: [entry] }, limits)).toEqual([])
    // The old format: a bare list of pairs.
    expect(allowDefects([entry], limits)).not.toEqual([])
    // One more single pair, or one more rule, than the baseline holds.
    expect(allowDefects({ rules: [rule], entries: [entry, { ...entry, pair: entry.pair.replace('.a#', '.c#') }] }, limits).join()).toMatch(/single pairs only go down/)
    expect(allowDefects({ rules: [rule, { ...rule, id: 'b', file: 'src/b.css' }], entries: [] }, limits).join()).toMatch(/2 open rules .*, the baseline allows 1/)
    // A rule without its evidence, its commit, its counts or its fingerprint; a wildcard; two rules for one move.
    for (const field of ['what', 'why', 'verified', 'commit', 'fingerprint', 'declarations', 'pairs']) expect(allowDefects({ rules: [{ ...rule, [field]: undefined }], entries: [] }, limits)).not.toEqual([])
    expect(allowDefects({ rules: [{ ...rule, file: 'src/features/*.css' }], entries: [] }, limits).join()).toMatch(/wildcard/)
    expect(allowDefects({ rules: [rule, { ...rule, id: 'b' }], entries: [] }, { rules: 2, entries: 0 }).join()).toMatch(/one move, one rule/)
    expect(allowDefects({ rules: [], entries: [entry, entry] }, { rules: 0, entries: 2 }).join()).toMatch(/listed twice/)
    expect(allowDefects({ rules: [], entries: [{ ...entry, reason: ' ' }] }, limits)).not.toEqual([])
  })
})

describe('the rule ceiling counts only open rules', () => {
  const rule = (id, commit = `${id}0000`) => ({ id, commit, file: `src/${id}.css`, from: null, to: 'features', declarations: 2, fingerprint: 'a'.repeat(40), pairs: 3, what: 'w', why: 'y', verified: 'v' })
  const onMain = ['m1', 'm2', 'm3', 'm4', 'm5', 'm6', 'm7'].map(id => rule(id))
  const mainCommits = new Set(onMain.map(entry => entry.commit))
  const inMain = commit => mainCommits.has(commit)

  it('settles a rule main holds unchanged whose move is in main, and nothing else', () => {
    const changed = { ...rule('m2'), pairs: 4 }
    const recordedEarly = rule('early', 'notinmain')
    const all = [rule('m1'), changed, recordedEarly, rule('new', 'branch1')]
    expect([...settledRules({ rules: all }, { mainAllow: { rules: [...onMain, recordedEarly] }, inMain })]).toEqual(['m1'])
    expect([...settledRules({ rules: all }, { mainAllow: null, inMain })]).toEqual([])
  })

  it('lets a branch add verified moves while the rules already on main sit idle (19 Dec 2026: three leaf moves were undone at 7 of 7)', () => {
    const branch = { rules: [...onMain, rule('leaf-a', 'b1'), rule('leaf-b', 'b2'), rule('leaf-c', 'b3')], entries: [] }
    const settledNow = settledRules(branch, { mainAllow: { rules: onMain }, inMain })
    expect(settledNow.size).toBe(7)
    expect(allowDefects(branch, { rules: 7, entries: 0 }, settledNow)).toEqual([])
    // Counted the old way (every rule), the same branch fails.
    expect(allowDefects(branch, { rules: 7, entries: 0 }).join()).toMatch(/10 open rules/)
  })

  it('still stops a change that brings more new rules than the ceiling', () => {
    const many = { rules: [...onMain, ...Array.from({ length: 8 }, (_, at) => rule(`new-${at}`, `c${at}`))], entries: [] }
    const settledNow = settledRules(many, { mainAllow: { rules: onMain }, inMain })
    expect(allowDefects(many, { rules: 7, entries: 0 }, settledNow).join()).toMatch(/8 open rules \(not on main yet with their move\), the baseline allows 7/)
  })

  it('on this repository: every rule is either settled or counted, and the open ones fit the ceiling', () => {
    const open = allow.rules.filter(entry => !settled.has(entry.id))
    expect(settled.size + open.length).toBe(allow.rules.length)
    expect(open.length).toBeLessThanOrEqual(baseline.rules)
  })
})

describe('a rule approves the recorded layer move and nothing else', () => {
  it('approves the pairs of exactly the recorded move', () => {
    const { report, reported, approved, rules, overflow } = check({ 'feature.css': feature, 'shared.css': shared }, { 'feature.css': feature, 'shared.css': layered })
    expect(report.problems.length).toBeGreaterThan(0)
    expect(reported).toEqual([])
    expect(approved).toHaveLength(report.problems.length)
    expect(rules[0]).toMatchObject({ state: 'applied', moved: 2 })
    expect(overflow).toEqual([])
    // Without the rule the same pairs fail the check.
    expect(check({ 'feature.css': feature, 'shared.css': shared }, { 'feature.css': feature, 'shared.css': layered }, []).reported).toHaveLength(report.problems.length)
  })

  it('stands aside when the change layers one more declaration than the rule records', () => {
    const { report, reported, rules } = check({ 'feature.css': `${feature}\np { color: black; }`, 'shared.css': `${shared}\n.hint { color: green; }` }, { 'feature.css': `${feature}\np { color: black; }`, 'shared.css': `${layered}\n@layer features { .hint { color: green; } }` }, recorded())
    expect(rules[0]).toMatchObject({ state: 'stands aside', moved: 3, recorded: 2 })
    expect(reported).toHaveLength(report.problems.length)
    expect(reported.length).toBeGreaterThan(0)
  })

  it('stands aside when a declaration of the recorded move has another value', () => {
    const { reported, rules, report } = check({ 'feature.css': `${feature}\n.note { margin: 0; }`, 'shared.css': shared.replace('4px', '6px') }, { 'feature.css': `${feature}\n.note { margin: 0; }`, 'shared.css': layered.replace('4px', '6px') }, recorded())
    expect(rules[0].state).toBe('stands aside')
    expect(reported).toHaveLength(report.problems.length)
    expect(reported.length).toBeGreaterThan(0)
  })

  it('is idle, and approves nothing, when the change moves no layer: an !important flip of a pair the move once flipped is reported', () => {
    const { reported, rules } = check({ 'feature.css': '.note { color: blue !important; }', 'shared.css': layered }, { 'feature.css': '.note { color: blue !important; }', 'shared.css': layered.replace('red;', 'red !important;') }, recorded())
    expect(rules[0].state).toBe('idle')
    expect(reported.length).toBeGreaterThan(0)
  })

  it('reports a pair whose other side changed importance in the same change as the recorded move', () => {
    // .title { color } moves into the layer as recorded and loses to .note, but .note also became !important in the
    // same change: that is not the move the snapshot proved, so the colour pair is reported; the margin pair is the rule's.
    const before = { 'feature.css': `${feature}\n.note { margin: 0; }`, 'shared.css': shared }
    const after = { 'feature.css': '.note { color: blue !important; }\n.note { margin: 0; }', 'shared.css': layered }
    const { reported, approved, rules } = check(before, after, recorded())
    expect(rules[0].state).toBe('applied')
    expect(approved.map(({ problem }) => problem.declaration.property)).toEqual(['margin'])
    expect(reported.map(problem => problem.declaration.property)).toEqual(['color'])
  })

  it('reports a reorder inside the layer: two rules that both moved keep their layer order, so the layer explains nothing', () => {
    // Both rules move into the layer and swap places: the layer order between them is the same before and after.
    const before = { 'shared.css': '.title { color: red; }\n.note { color: blue; }' }
    const after = { 'shared.css': '@layer features { .note { color: blue; }\n.title { color: red; } }' }
    const { report, reported, approved, rules } = check(before, after)
    expect(rules[0].state).toBe('applied')
    expect(report.problems).toHaveLength(1)
    expect(approved).toEqual([])
    expect(reported).toHaveLength(1)
  })

  it('fails a rule that matches more pairs than it records', () => {
    const { overflow, rules } = check({ 'feature.css': `${feature}\n.note { margin: 0; }`, 'shared.css': shared }, { 'feature.css': `${feature}\n.note { margin: 0; }`, 'shared.css': layered }, recorded().map(rule => ({ ...rule, pairs: 1 })))
    expect(rules[0]).toMatchObject({ state: 'applied', pairs: 2, limit: 1 })
    expect(overflow).toHaveLength(1)
  })

  it('a single entry approves its own pair only', () => {
    const before = { 'shared.css': '.title { color: red; }\n.note { color: blue; }\n.title { margin: 4px; }\n.note { margin: 0; }' }
    const after = { 'shared.css': '.note { color: blue; }\n.title { color: red; }\n.note { margin: 0; }\n.title { margin: 4px; }' }
    const all = check(before, after, [])
    expect(all.reported).toHaveLength(2)
    const key = pairKey(all.reported.find(problem => problem.declaration.property === 'color'))
    const { reported, approved } = check(before, after, [], [{ pair: key, reason: 'r', verified: 'v' }])
    expect(approved).toHaveLength(1)
    expect(reported.map(problem => problem.declaration.property)).toEqual(['margin'])
  })
})
