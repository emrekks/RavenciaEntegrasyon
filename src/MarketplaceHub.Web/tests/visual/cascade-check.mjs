// Proves a stylesheet change keeps every cascade outcome it did not mean to change: compares the CSS of a git revision
// (--base, default HEAD) with the working tree (or --head <revision>) using the model in cascade.mjs, sorted by
// cascade-report.mjs. Exit code 1 only when two declarations that can match one element changed winner (an order, a
// layer or a specificity moved, or a new rule now beats an old one). Declarations that appeared or disappeared are
// listed for review; on a new hook (a class no source mentioned before), moved to another selector or never matching
// they cannot change a rendering and are only counted. --strict also fails on a rule that restyles an existing one
// and on a removal that is not moved, dominated or dead.
//
//   node tests/visual/cascade-check.mjs [--base origin/main] [--head <revision>] [--limit 40] [--strict]
import { execFileSync } from 'node:child_process'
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
const { added, removed, problems } = report
const addedCount = Object.values(added).reduce((sum, list) => sum + list.length, 0)
const removedCount = removed.dominated + removed.dead.length + removed.moved.length + removed.changed.length
console.log(`${report.declarationsBefore} -> ${report.declarationsAfter} declarations; ${report.changed} identities moved or changed; ${addedCount} added (${added.onNewHook.length} on new hooks, ${added.dead.length} that cannot match, ${added.restyles.length} restyle an existing rule, ${added.plain.length} plain), ${removedCount} removed (${removed.dominated} always lost on their own selector, ${removed.dead.length} on selectors that cannot match, ${removed.moved.length} set again on another selector, ${removed.changed.length} changed), ${problems.length} competing pairs changed winner (${Math.round((Date.now() - started) / 1000)} s)`)
for (const { declaration, beaten } of added.restyles.slice(0, limit)) console.log(`  + ${describe(declaration)}\n      now beats ${describe(beaten)}`)
for (const { declaration } of added.plain.slice(0, limit)) console.log(`  + ${describe(declaration)}`)
for (const declaration of removed.changed.slice(0, limit)) console.log(`  - ${describe(declaration)}`)
for (const problem of problems.slice(0, limit)) console.log(`  ! ${describe(problem.declaration)}\n      vs ${describe(problem.other)}\n      winner ${problem.before} -> ${problem.after}`)
process.exitCode = problems.length || (strict && (added.restyles.length || removed.changed.length)) ? 1 : 0
