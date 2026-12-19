// The allow list of the cascade check (cascade-allow.json): which pairs of competing declarations may change winner
// without failing cascade-check.mjs. Two kinds of approval, both only ever consulted for a pair the compared change
// reports:
//
//   rules     one VERIFIED LAYER MOVE each: the declarations of one stylesheet that went, otherwise unchanged, from one
//             layer state into another in one change that was checked on the rendered screens as a whole (a style
//             snapshot before and after, 0 differences). A rule names the file, the layer before (`from`, null =
//             unlayered) and after (`to`), how many declarations moved (`declarations`), the sha1 of exactly those
//             declarations (`fingerprint`) and the most pairs the move may flip (`pairs`). It applies to a comparison
//             only when that comparison moves exactly the recorded declarations: a further move in the same file, or
//             the recorded one with a declaration edited, changes the fingerprint and the rule stands aside. It then
//             approves a pair only when (a) every cascade fact of both sides is unchanged except the layer of the
//             side(s) a rule in force moved (file, chunk, !important, specificity, number of occurrences), and (b)
//             the layer order between the two sides is what changed. So an `!important` flip, a specificity change,
//             a reorder, a move into another layer or of another declaration is reported, never approved; a new or
//             edited declaration is not a pair at all (it is listed with the added declarations).
//   entries   single pairs (the key cascade-check.mjs --print-keys writes) with their own reason. Only for a pair no
//             rule can describe; their number may only go down (cascade-allow-baseline.json).
//
// The rule ceiling (cascade-allow-baseline.json `rules`) counts only OPEN rules, the ones a change brings that main does not
// hold yet. A rule is SETTLED once main holds both the rule itself (the same id, file, layers, declarations, fingerprint and
// pairs in main's cascade-allow.json) and its move (its `commit` is in main): every later comparison starts from a merge base
// that already has the move, so the rule is idle for good. Counting settled rules made the ceiling fill up with them (six
// of seven on 19 Dec 2026) and stopped small, verified moves; their number is held by the file-size limit instead.
//
// cascade-allow.test.mjs keeps the file honest: the shape of every rule and entry, the ceilings of the baseline, and
// the behaviour above on in-memory stylesheets. `node tests/visual/cascade-check.mjs --print-rules` prints the rule
// skeleton (file, from, to, declarations, fingerprint, pairs) of every layer move of the compared change.
import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { basename, dirname, resolve } from 'node:path'
import { declaredLayers } from './cascade.mjs'

export const allowFile = resolve(import.meta.dirname, 'cascade-allow.json')
export const baselineFile = resolve(import.meta.dirname, 'cascade-allow-baseline.json')
export const readAllow = (file = allowFile) => JSON.parse(readFileSync(file, 'utf8'))

/** The key of one reported pair: property, then both sides as file, media, selector (80 characters and a hash of all of it). */
export const pairKey = problem => {
  const side = declaration => `${declaration.file} ${declaration.media ? `[${declaration.media}] ` : ''}${declaration.selector.replace(/\s+/g, ' ').slice(0, 80)}#${createHash('sha1').update(declaration.selector).digest('hex').slice(0, 8)}`
  return `${problem.declaration.property}: ${side(problem.declaration)} | ${side(problem.other)}`
}

const layerName = layer => layer ?? null
const moveKey = (file, from, to) => `${file}\u0000${layerName(from) ?? ''}\u0000${layerName(to) ?? ''}`
const identityOf = declaration => declaration.identity ?? `${declaration.media}|${declaration.selector}|${declaration.property}|${declaration.value}`
// Everything that ranks a declaration except its layer and its place in the file.
const rankFacts = declaration => `${declaration.file}|${declaration.group}|${declaration.important}|${declaration.specificity.join(',')}`
const layerIndex = layer => {
  if (layer === null) return 1000
  const index = declaredLayers.indexOf(layer.split('.')[0])
  return index >= 0 ? index : declaredLayers.length + 1
}

/**
 * What an edit did to one identity (the occurrences of one media + selector + property + value before and after; a
 * selector repeated in a file is one identity with several occurrences): 'same' when no ranking fact and no layer
 * changed, a move `{ file, from, to, moved }` when `moved` occurrences of one file went from one layer into one other
 * and nothing else changed, 'changed' for anything else.
 */
export function layerChange(beforeList, afterList) {
  if (!beforeList?.length || beforeList.length !== afterList?.length) return 'changed'
  // Occurrences that rank alike (same file, chunk, importance, specificity) differ only by layer: compare the layers
  // of each such set before and after, whatever their order in the file.
  const sets = new Map()
  for (const [list, at] of [[beforeList, 0], [afterList, 1]]) for (const declaration of list) {
    const set = sets.get(rankFacts(declaration)) ?? { file: declaration.file, layers: [[], []] }
    set.layers[at].push(declaration.layer ?? '')
    sets.set(rankFacts(declaration), set)
  }
  let move = null
  for (const { file, layers: [before, after] } of sets.values()) {
    if (before.length !== after.length) return 'changed'
    const left = [...after]
    const gone = before.filter(layer => { const at = left.indexOf(layer); if (at < 0) return true; left.splice(at, 1); return false })
    if (!gone.length) continue
    if (move || new Set(gone).size !== 1 || new Set(left).size !== 1) return 'changed'
    move = { file, from: gone[0] || null, to: left[0] || null, moved: gone.length }
  }
  return move ?? 'same'
}

/** Every layer move between two collections (cascade.mjs `collect`), grouped by file, layer before and layer after. */
export function layerMoves(before, after) {
  const group = declarations => { const map = new Map(); for (const declaration of declarations) { const key = identityOf(declaration); const list = map.get(key); if (list) list.push(declaration); else map.set(key, [declaration]) } return map }
  const was = group(before.declarations)
  const moves = new Map()
  for (const [identity, list] of group(after.declarations)) {
    const change = layerChange(was.get(identity), list)
    if (typeof change !== 'object') continue
    const key = moveKey(change.file, change.from, change.to)
    const move = moves.get(key) ?? { file: change.file, from: change.from, to: change.to, identities: [] }
    for (let count = 0; count < change.moved; count += 1) move.identities.push(identity)
    moves.set(key, move)
  }
  for (const move of moves.values()) {
    move.identities.sort()
    move.declarations = move.identities.length
    move.fingerprint = createHash('sha1').update(move.identities.join('\n')).digest('hex')
  }
  return moves
}

/**
 * Sorts the reported pairs into approved and still reported.
 *   problems  from cascade-report.mjs `analyse` (each with `sides`)
 *   moves     from `layerMoves`
 *   allow     the parsed cascade-allow.json
 * Returns { reported, approved: [{ problem, by }], rules: [{ id, state, moved, pairs }], overflow } where a rule's state
 * is 'idle' (the change moves no layer in its file), 'applied', or 'stands aside' (the change moves other declarations
 * than the recorded ones); `overflow` lists the rules that matched more pairs than they record, which fails the check.
 */
export function applyAllow(problems, moves, allow) {
  const entries = new Map((allow.entries ?? []).map(entry => [entry.pair, entry]))
  const inForce = new Map()
  const rules = (allow.rules ?? []).map(rule => {
    const move = moves.get(moveKey(rule.file, rule.from, rule.to))
    const state = !move ? 'idle' : move.declarations === rule.declarations && move.fingerprint === rule.fingerprint ? 'applied' : 'stands aside'
    const row = { id: rule.id, state, moved: move?.declarations ?? 0, recorded: rule.declarations, fingerprint: move?.fingerprint ?? null, pairs: 0, limit: rule.pairs }
    if (state === 'applied') inForce.set(moveKey(rule.file, rule.from, rule.to), row)
    return row
  })
  const reported = []
  const approved = []
  for (const problem of problems) {
    const rule = ruleFor(problem, inForce)
    if (rule) { rule.pairs += 1; approved.push({ problem, by: rule.id }); continue }
    const entry = entries.get(pairKey(problem))
    if (entry) approved.push({ problem, by: 'entry' })
    else reported.push(problem)
  }
  return { reported, approved, rules, overflow: rules.filter(rule => rule.pairs > rule.limit) }
}

// The rule in force that explains a pair, or null: nothing but recorded layer moves happened to its two sides, and the
// layer order between them is what changed.
function ruleFor(problem, inForce) {
  if (!problem.sides || !inForce.size) return null
  const own = layerChange(problem.sides.own.before, problem.sides.own.after)
  const other = layerChange(problem.sides.other.before, problem.sides.other.after)
  if (own === 'changed' || other === 'changed' || (own === 'same' && other === 'same')) return null
  const ruleOf = change => change === 'same' ? null : inForce.get(moveKey(change.file, change.from, change.to))
  if ((own !== 'same' && !ruleOf(own)) || (other !== 'same' && !ruleOf(other))) return null
  // The layer order of the two sides, over every occurrence of each: unchanged means the layers did not decide the flip.
  const order = (ownList, otherList) => ownList.flatMap(mine => otherList.map(theirs => Math.sign(layerIndex(mine.layer) - layerIndex(theirs.layer)))).sort().join()
  if (order(problem.sides.own.before, problem.sides.other.before) === order(problem.sides.own.after, problem.sides.other.after)) return null
  return ruleOf(own) ?? ruleOf(other)
}

const ruleIdentity = rule => JSON.stringify([rule?.id, rule?.file, rule?.from ?? null, rule?.to, rule?.declarations, rule?.fingerprint, rule?.pairs])

/**
 * The ids of the settled rules: main's allow file (`mainAllow`, parsed; null when unknown) holds the same rule and its commit
 * is in main (`inMain(commit)`). Every other rule is open.
 */
export function settledRules(allow, { mainAllow, inMain }) {
  const onMain = new Set((Array.isArray(mainAllow?.rules) ? mainAllow.rules : []).map(ruleIdentity))
  return new Set((allow?.rules ?? []).filter(rule => onMain.has(ruleIdentity(rule)) && typeof rule.commit === 'string' && inMain(rule.commit)).map(rule => rule.id))
}

/**
 * The settled rules of the working tree's allow file, read from git: main is the merge base of HEAD with origin/main (a
 * branch is judged against what it would add to main; on main itself every rule it holds is settled). Without that history
 * (no origin/main, a shallow clone) no rule is settled and every rule counts, as before.
 */
export function readSettled(allow, file = allowFile) {
  const git = (...args) => execFileSync('git', args, { cwd: dirname(file), encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim()
  let base
  try { base = git('merge-base', 'HEAD', 'origin/main') } catch { return new Set() }
  let mainAllow = null
  try { mainAllow = JSON.parse(git('show', `${base}:./${basename(file)}`)) } catch { return new Set() }
  const inMain = commit => { try { git('merge-base', '--is-ancestor', commit, base); return true } catch { return false } }
  return settledRules(allow, { mainAllow, inMain })
}

const text = value => typeof value === 'string' && value.trim().length > 0
/**
 * Every defect of an allow file and of its baseline, as sentences; empty when it is sound. `settled`: the ids of the rules
 * main already holds with their move (readSettled); only the others count against the rule ceiling.
 */
export function allowDefects(allow, baseline, settled = new Set()) {
  const defects = []
  if (!allow || Array.isArray(allow) || typeof allow !== 'object') return ['cascade-allow.json must be an object { rules, entries }']
  for (const key of Object.keys(allow)) if (!['rules', 'entries'].includes(key)) defects.push(`unknown key "${key}"`)
  const rules = Array.isArray(allow.rules) ? allow.rules : (defects.push('"rules" must be a list'), [])
  const entries = Array.isArray(allow.entries) ? allow.entries : (defects.push('"entries" must be a list'), [])
  const ruleFields = ['id', 'file', 'from', 'to', 'declarations', 'fingerprint', 'pairs', 'what', 'why', 'verified', 'commit']
  const ids = new Set()
  const scopes = new Set()
  for (const [at, rule] of rules.entries()) {
    const name = `rule #${at + 1}${text(rule?.id) ? ` (${rule.id})` : ''}`
    for (const key of Object.keys(rule ?? {})) if (!ruleFields.includes(key)) defects.push(`${name}: unknown field "${key}"`)
    for (const field of ['id', 'file', 'what', 'why', 'verified', 'commit']) if (!text(rule?.[field])) defects.push(`${name}: "${field}" is missing`)
    if (!(rule?.from === null || text(rule?.from))) defects.push(`${name}: "from" must be a layer name or null (unlayered)`)
    if (!(rule?.to === null || text(rule?.to))) defects.push(`${name}: "to" must be a layer name or null (back to unlayered)`)
    if (rule?.from === rule?.to) defects.push(`${name}: "from" and "to" are the same layer`)
    for (const field of ['file', 'from', 'to']) if (typeof rule?.[field] === 'string' && /[*?]/.test(rule[field])) defects.push(`${name}: "${field}" holds a wildcard`)
    if (typeof rule?.file === 'string' && !/^src\/.+\.css$/.test(rule.file)) defects.push(`${name}: "file" must be one stylesheet under src/`)
    for (const field of ['declarations', 'pairs']) if (!Number.isInteger(rule?.[field]) || rule[field] < 1) defects.push(`${name}: "${field}" must be a whole number above 0`)
    if (!/^[0-9a-f]{40}$/.test(rule?.fingerprint ?? '')) defects.push(`${name}: "fingerprint" must be the sha1 --print-rules writes`)
    if (ids.has(rule?.id)) defects.push(`${name}: the id is used twice`)
    ids.add(rule?.id)
    const scope = moveKey(rule?.file, rule?.from, rule?.to)
    if (scopes.has(scope)) defects.push(`${name}: a second rule for the same file and layers (one move, one rule)`)
    scopes.add(scope)
  }
  const pairs = new Set()
  for (const [at, entry] of entries.entries()) {
    const name = `entry #${at + 1}`
    for (const key of Object.keys(entry ?? {})) if (!['pair', 'reason', 'verified'].includes(key)) defects.push(`${name}: unknown field "${key}"`)
    for (const field of ['pair', 'reason', 'verified']) if (!text(entry?.[field])) defects.push(`${name}: "${field}" is missing`)
    if (text(entry?.pair) && !/^[\w-]+: src\/\S+\.css .+#[0-9a-f]{8} \| src\/\S+\.css .+#[0-9a-f]{8}$/.test(entry.pair)) defects.push(`${name}: "pair" is not a key --print-keys writes`)
    if (pairs.has(entry?.pair)) defects.push(`${name}: the pair is listed twice`)
    pairs.add(entry?.pair)
  }
  if (!baseline || !Number.isInteger(baseline.entries) || !Number.isInteger(baseline.rules)) return [...defects, 'cascade-allow-baseline.json must hold { entries, rules }']
  if (entries.length > baseline.entries) defects.push(`${entries.length} single entries, the baseline allows ${baseline.entries}: single pairs only go down; describe a verified change as a rule`)
  const open = rules.filter(rule => !settled.has(rule?.id)).length
  if (open > baseline.rules) defects.push(`${open} open rules (not on main yet with their move), the baseline allows ${baseline.rules}: split the layer moves over more changes, or raise "rules" in cascade-allow-baseline.json with the snapshot evidence of each rule in "verified"`)
  return defects
}
