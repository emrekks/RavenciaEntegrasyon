// A layered rule that a plain (unlayered) rule of the same property beats although the two would be decided the other way
// were both unlayered: the trap of moving a stylesheet into @layer (an unlayered rule wins over every layered one, whatever the
// specificity). 19 Dec 2026: reports.css went into @layer features with its base rule `.reports-hover-tip { opacity: 0 }` left
// unlayered, so the rules that open the explanation (`:hover`, `:focus-visible`) lost and no explanation ever opened on the
// live panel; the cascade check approved the pairs in bulk (cascade-allow.json), and a style snapshot of the default states saw nothing.
//
//   node tests/visual/layer-states.mjs [--wide] [--all] [--limit 60]
//
// Lists, from the sources as they are (not a diff), every pair "layered rule L, unlayered rule U" where both can match one element,
// the values differ, U wins now and L would win with the layer taken off. By default only pairs that matter for a state are
// listed: L's selector asks for a state (:hover, :focus*, :active, :checked, :has(), [attribute], .is-*, .open ...) or U's does not.
// Only a plain rule that is the base of the layered one counts (its classes are among the layered rule's last compound; --all lists every pair). Scope: the unlayered rule is in the layered rule's own stylesheet or in a shared sheet that screens style through (the rr-* components,
// the filter-bar design step, the value picker); --wide lists every file pair (hundreds, nearly all rules of screens that never meet).
// A pair that is meant (the unlayered rule is a deliberate reset) goes into layer-states-allow.json with its reason; exit 1 on the rest.
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { collect, competes, describe, loadGroups, wins, workingTree } from './cascade.mjs'

const web = resolve(import.meta.dirname, '../..')
const argument = (name, fallback) => { const at = process.argv.indexOf(`--${name}`); return at > 0 ? process.argv[at + 1] : fallback }
const limit = Number(argument('limit', 60))
const all = process.argv.includes('--all')
const wide = process.argv.includes('--wide')
const sharedSheets = /^src\/styles\/(components\/rr-components|design-step\d)|value-picker\.css$/

const source = workingTree(web)
const { declarations } = collect(source, { groups: loadGroups(source), indexHtml: readFileSync(resolve(web, 'index.html'), 'utf8') })
const stateful = selector => /:(hover|focus|focus-visible|focus-within|active|checked|disabled|target|open|has|not|is|where)\b|\[[^\]]+\]|\.(is|has|on|open|active|selected|current|expanded|show|visible)[-\w]*/.test(selector)
// The classes of a selector's last compound (what the rule styles), pseudo-class arguments left out: `a .b:hover:not(.c)` -> {b}.
const subjectClasses = selector => {
  let flat = selector
  for (let before = ''; before !== flat;) { before = flat; flat = flat.replace(/:[\w-]+\([^()]*\)/g, '') }
  const last = flat.split(/\s*[>+~]\s*|\s+/).filter(Boolean).at(-1) ?? ''
  return new Set(last.match(/\.[\w-]+/g) ?? [])
}
// The plain rule is the base of the layered one: it styles the same element (its classes are among the layered rule's), the layered one adds what it needs.
const isBaseOf = (plain, layered) => { const base = subjectClasses(plain.selector), top = subjectClasses(layered.selector); return base.size > 0 && [...base].every(name => top.has(name)) }
const bucket = property => property.replace(/^-+/, '').split('-')[0]

const unlayered = new Map()
for (const declaration of declarations) {
  if (declaration.layer !== null || declaration.important || declaration.property.startsWith('--')) continue
  const key = bucket(declaration.property)
  if (!unlayered.has(key)) unlayered.set(key, [])
  unlayered.get(key).push(declaration)
}

const found = []
for (const layered of declarations) {
  if (layered.layer === null || layered.important || layered.property.startsWith('--')) continue
  const asPlain = { ...layered, layer: null }
  for (const plain of unlayered.get(bucket(layered.property)) ?? []) {
    if (plain.value === layered.value) continue
    if (!wide && plain.file !== layered.file && !sharedSheets.test(plain.file)) continue
    if (!all && !isBaseOf(plain, layered)) continue
    if (!competes(layered, plain)) continue
    // The plain rule wins now (or the order is unknown), the layered one would win without its layer.
    if (wins(layered, plain) === 1 || wins(asPlain, plain) !== 1) continue
    if (!all && !stateful(layered.selector) && !stateful(plain.selector)) continue
    found.push({ layered, plain })
  }
}

let allowed = []
try { allowed = JSON.parse(readFileSync(resolve(import.meta.dirname, 'layer-states-allow.json'), 'utf8')).entries } catch { /* none yet */ }
const key = ({ layered, plain }) => `${layered.file} ${layered.selector} {${layered.property}} | ${plain.file} ${plain.selector} {${plain.property}}`
const allowedKeys = new Set(allowed.map(entry => entry.pair))
const unexplained = found.filter(pair => !allowedKeys.has(key(pair)))
if (process.argv.includes('--print-keys')) { console.log(JSON.stringify([...new Set(unexplained.map(key))].sort(), null, 2)); process.exit(0) }
const byFile = new Map()
for (const { layered } of unexplained) byFile.set(layered.file, (byFile.get(layered.file) ?? 0) + 1)
console.log(`${found.length} layered rules lose to an unlayered one of the same property (${unexplained.length} not explained in layer-states-allow.json)${[...byFile].map(([file, count]) => `\n  ${count}  ${file}`).join('')}`)
for (const { layered, plain } of unexplained.slice(0, limit)) console.log(`  ! ${describe(layered)}\n      loses to ${describe(plain)}`)
if (unexplained.length > limit) console.log(`  ... ${unexplained.length - limit} more (--limit)`)
process.exitCode = unexplained.length ? 1 : 0
