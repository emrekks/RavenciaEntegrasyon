// Proves a stylesheet change keeps every cascade outcome it did not mean to change: compares the CSS of a git revision
// (--base, default HEAD) with the working tree (or --head <revision>) using the model in cascade.mjs, sorted by
// cascade-report.mjs. Exit code 1 only when two declarations that can match one element changed winner (an order, a
// layer or a specificity moved, or a new rule now beats an old one). Declarations that appeared or disappeared are
// listed for review; on a new hook (a class no source mentioned before), moved to another selector or never matching
// they cannot change a rendering and are only counted. --strict also fails on a rule that restyles an existing one
// and on a removal that is not moved, dominated or dead.
//
//   node tests/visual/cascade-check.mjs [--base origin/main] [--head <revision>] [--limit 40] [--strict] [--print-keys]
//
// cascade-allow.json lists pairs that the static model cannot tell apart from a real conflict but that were checked on the
// rendered screens (a style snapshot before and after, tests/visual/style-snapshot.mjs, 0 differences) and in the markup (no
// element carries both sides' classes). Each entry has the pair's key (--print-keys writes them), the reason and the date; an
// entry is only consulted when its pair appears in the compared change, so the list never needs pruning to stay quiet.
import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, workingTree } from './cascade.mjs'
import { analyse } from './cascade-report.mjs'

const argument = (name, fallback) => { const at = process.argv.indexOf(`--${name}`); return at > 0 ? process.argv[at + 1] : fallback }
const base = argument('base', 'HEAD')
const head = argument('head', '')
const limit = Number(argument('limit', 40))
const strict = process.argv.includes('--strict')
const web = resolve(import.meta.dirname, '../..')
const git = (...args) => execFileSync('git', args, { cwd: web, encoding: 'utf8', maxBuffer: 256 * 1024 * 1024 })
const prefix = git('rev-parse', '--show-prefix').trim()
const revision = rev => ({
  read: file => git('show', `${rev}:${prefix}${file}`),
  list: () => git('ls-tree', '-r', '--name-only', '--full-name', rev, '--', 'src').split('\n').filter(file => /\.tsx?$/.test(file)).map(file => file.slice(prefix.length)),
})

const started = Date.now()
const report = analyse(revision(base), head ? revision(head) : workingTree(web), { indexHtml: readFileSync(resolve(web, 'index.html'), 'utf8') })
const pairKey = problem => {
  const side = declaration => `${declaration.file} ${declaration.media ? `[${declaration.media}] ` : ''}${declaration.selector.replace(/\s+/g, ' ').slice(0, 80)}#${createHash('sha1').update(declaration.selector).digest('hex').slice(0, 8)}`
  return `${problem.declaration.property}: ${side(problem.declaration)} | ${side(problem.other)}`
}
const allowed = new Map(JSON.parse(readFileSync(resolve(import.meta.dirname, 'cascade-allow.json'), 'utf8')).map(entry => [entry.pair, entry]))
const { added, removed } = report
const problems = report.problems.filter(problem => !allowed.has(pairKey(problem)))
const allowedCount = report.problems.length - problems.length
if (process.argv.includes('--print-keys')) { console.log(JSON.stringify([...new Set(report.problems.map(pairKey))].sort(), null, 2)); process.exit(0) }
const addedCount = Object.values(added).reduce((sum, list) => sum + list.length, 0)
const removedCount = removed.dominated + removed.dead.length + removed.moved.length + removed.changed.length
console.log(`${report.declarationsBefore} -> ${report.declarationsAfter} declarations; ${report.changed} identities moved or changed; ${addedCount} added (${added.onNewHook.length} on new hooks, ${added.dead.length} that cannot match, ${added.restyles.length} restyle an existing rule, ${added.plain.length} plain), ${removedCount} removed (${removed.dominated} always lost on their own selector, ${removed.dead.length} on selectors that cannot match, ${removed.moved.length} set again on another selector, ${removed.changed.length} changed), ${problems.length} competing pairs changed winner${allowedCount ? ` (and ${allowedCount} more in cascade-allow.json, checked on the screens)` : ''} (${Math.round((Date.now() - started) / 1000)} s)`)
for (const { declaration, beaten } of added.restyles.slice(0, limit)) console.log(`  + ${describe(declaration)}\n      now beats ${describe(beaten)}`)
for (const { declaration } of added.plain.slice(0, limit)) console.log(`  + ${describe(declaration)}`)
for (const declaration of removed.changed.slice(0, limit)) console.log(`  - ${describe(declaration)}`)
for (const problem of problems.slice(0, limit)) console.log(`  ! ${describe(problem.declaration)}\n      vs ${describe(problem.other)}\n      winner ${problem.before} -> ${problem.after}`)
process.exitCode = problems.length || (strict && (added.restyles.length || removed.changed.length)) ? 1 : 0
