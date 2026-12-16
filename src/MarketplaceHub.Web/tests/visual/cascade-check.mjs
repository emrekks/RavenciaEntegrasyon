// Proves a stylesheet change keeps every cascade outcome it did not mean to change: compares the CSS of a git revision
// (--base, default HEAD) with the working tree (or --head <revision>) using the model in cascade.mjs, sorted by
// cascade-report.mjs. Exit code 1 only when two declarations that can match one element changed winner (an order, a
// layer or a specificity moved, or a new rule now beats an old one). Declarations that appeared or disappeared are
// listed for review; on a new hook (a class no source mentioned before), moved to another selector or never matching
// they cannot change a rendering and are only counted. --strict also fails on a rule that restyles an existing one
// and on a removal that is not moved, dominated or dead.
//
//   node tests/visual/cascade-check.mjs [--base origin/main] [--head <revision>] [--limit 40] [--strict] [--print-keys] [--print-rules]
//
// cascade-allow.json approves pairs that the static model cannot tell apart from a real conflict but that were checked on
// the rendered screens (a style snapshot before and after, tests/visual/style-snapshot.mjs, 0 differences). It holds
// RULES, one per verified layer move (the declarations of one stylesheet that went from one layer into another, pinned by
// their number and fingerprint), and a short list of single pairs; cascade-allow.mjs says exactly what a rule approves.
// A rule that matches more pairs than it records fails the check. After moving rules of a stylesheet into a layer and
// comparing the style snapshots, --print-rules writes the rule to add (with what, why, verified and the commit);
// --print-keys writes the keys of the reported pairs, for the rare single entry.
import { execFileSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, workingTree } from './cascade.mjs'
import { applyAllow, pairKey, readAllow } from './cascade-allow.mjs'
import { analyse } from './cascade-report.mjs'

const argument = (name, fallback) => { const at = process.argv.indexOf(`--${name}`); return at > 0 ? process.argv[at + 1] : fallback }
const base = argument('base', 'HEAD')
const head = argument('head', '')
const limit = Number(argument('limit', 40))
const strict = process.argv.includes('--strict')
const web = resolve(import.meta.dirname, '../..')
const git = (...args) => execFileSync('git', args, { cwd: web, encoding: 'utf8', maxBuffer: 256 * 1024 * 1024 })
const prefix = git('rev-parse', '--show-prefix').trim()
// A revision's sources, read in one `git cat-file --batch` on first use (one `git show` per file took minutes on Windows).
const revision = rev => {
  const paths = git('ls-tree', '-r', '--name-only', '--full-name', rev, '--', 'src').split('\n').filter(file => /\.(tsx?|css)$/.test(file))
  let blobs = null
  const load = () => {
    const output = execFileSync('git', ['cat-file', '--batch'], { cwd: web, input: paths.map(file => `${rev}:${file}\n`).join(''), maxBuffer: 1024 * 1024 * 1024 })
    blobs = new Map()
    let at = 0
    for (const file of paths) {
      const end = output.indexOf(10, at)
      const [, kind, size] = output.toString('utf8', at, end).split(' ')
      if (kind !== 'blob') { at = end + 1; continue }
      blobs.set(file.slice(prefix.length), output.toString('utf8', end + 1, end + 1 + Number(size)))
      at = end + 1 + Number(size) + 1
    }
  }
  return {
    read: file => { if (!blobs) load(); return blobs.get(file) ?? git('show', `${rev}:${prefix}${file}`) },
    list: () => paths.filter(file => /\.tsx?$/.test(file)).map(file => file.slice(prefix.length)),
  }
}

const started = Date.now()
const report = analyse(revision(base), head ? revision(head) : workingTree(web), { indexHtml: readFileSync(resolve(web, 'index.html'), 'utf8') })
const { added, removed } = report
const { reported: problems, approved, rules, overflow } = applyAllow(report.problems, report.moves, readAllow())
if (process.argv.includes('--print-keys')) { console.log(JSON.stringify([...new Set(problems.map(pairKey))].sort(), null, 2)); process.exit(0) }
if (process.argv.includes('--print-rules')) {
  // Each layer move of this change as the rule that would describe it; `pairs` counts the pairs it alone explains.
  const drafts = [...report.moves.values()].map(move => ({ id: '', commit: '', file: move.file, from: move.from, to: move.to, declarations: move.declarations, fingerprint: move.fingerprint, pairs: 1, what: '', why: '', verified: '' }))
  const counted = applyAllow(report.problems, report.moves, { rules: drafts.map((draft, at) => ({ ...draft, id: String(at), pairs: Infinity })), entries: [] })
  console.log(JSON.stringify(drafts.map((draft, at) => ({ ...draft, pairs: counted.rules[at].pairs })), null, 2))
  process.exit(0)
}
const approvedBy = new Map()
for (const { by } of approved) approvedBy.set(by, (approvedBy.get(by) ?? 0) + 1)
const approvedNote = approved.length ? ` (and ${approved.length} more approved by cascade-allow.json: ${[...approvedBy].map(([by, count]) => `${by === 'entry' ? 'single entries' : `rule ${by}`} ${count}`).join(', ')})` : ''
const addedCount = Object.values(added).reduce((sum, list) => sum + list.length, 0)
const removedCount = removed.dominated + removed.dead.length + removed.moved.length + removed.changed.length
console.log(`${report.declarationsBefore} -> ${report.declarationsAfter} declarations; ${report.changed} identities moved or changed; ${addedCount} added (${added.onNewHook.length} on new hooks, ${added.dead.length} that cannot match, ${added.restyles.length} restyle an existing rule, ${added.plain.length} plain), ${removedCount} removed (${removed.dominated} always lost on their own selector, ${removed.dead.length} on selectors that cannot match, ${removed.moved.length} set again on another selector, ${removed.changed.length} changed), ${problems.length} competing pairs changed winner${approvedNote} (${Math.round((Date.now() - started) / 1000)} s)`)
for (const { declaration, beaten } of added.restyles.slice(0, limit)) console.log(`  + ${describe(declaration)}\n      now beats ${describe(beaten)}`)
for (const { declaration } of added.plain.slice(0, limit)) console.log(`  + ${describe(declaration)}`)
for (const declaration of removed.changed.slice(0, limit)) console.log(`  - ${describe(declaration)}`)
for (const problem of problems.slice(0, limit)) console.log(`  ! ${describe(problem.declaration)}\n      vs ${describe(problem.other)}\n      winner ${problem.before} -> ${problem.after}`)
for (const rule of rules.filter(row => row.state === 'stands aside')) console.log(`  rule ${rule.id} stands aside: this change moves ${rule.moved} declarations between its layers, the rule records ${rule.recorded} others (fingerprint ${rule.fingerprint}); nothing is approved by it`)
for (const rule of overflow) console.log(`  ! rule ${rule.id} matched ${rule.pairs} pairs and records ${rule.limit}: the move now flips pairs nobody looked at; check them on the screens, then raise "pairs" in cascade-allow.json with the evidence in "verified"`)
process.exitCode = problems.length || overflow.length || (strict && (added.restyles.length || removed.changed.length)) ? 1 : 0
