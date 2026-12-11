// Names the rules behind a difference of two style snapshots: for every differing element and property, the rules of a stylesheet
// (its text BEFORE the change) that match that element in the page of the BEFORE build and declare that property. Those are the
// rules whose old specificity, order or `!important` the difference depends on: the ones to leave as they were.
//
//   node tests/visual/style-culprits.mjs --before <snapshots> --after <snapshots> --dist <before build> --css <old stylesheet>[,<another>] [--only ops-health] [--width 1440]
//
// The stylesheets are the files' text from git, several comma separated, each rule reported as `<file name>:<line>` (`git show HEAD:<path> > old.css`). A property that no rule of it declares (a size
// that follows from another change, a box) is listed as "no rule" and is a consequence, not a cause. Only the first width
// of --width (default: every width of the differing snapshots) is opened.
import { readFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { basename, join, resolve } from 'node:path'
import { launchChromium } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { openScenario } from './capture-lib.mjs'
import { compareLines, readFlat } from './style-flat.mjs'
import { styleScenarios } from './style-scenarios.mjs'
import { readdirSync } from 'node:fs'

const postcss = createRequire(import.meta.url)('postcss')
const args = Object.fromEntries(process.argv.slice(2).reduce((pairs, value, index, all) => {
  if (value.startsWith('--')) pairs.push([value.slice(2), all[index + 1] && !all[index + 1].startsWith('--') ? all[index + 1] : 'true'])
  return pairs
}, []))
for (const name of ['before', 'after', 'dist', 'css']) if (!args[name]) { console.error('usage: style-culprits.mjs --before <dir> --after <dir> --dist <dir> --css <file> [--only a,b] [--width 1440]'); process.exit(2) }
const only = args.only ? args.only.split(',') : null

// The rules of the stylesheet: selector text, declared properties, media conditions, line.
const rules = []
for (const cssFile of args.css.split(',')) postcss.parse(readFileSync(cssFile, 'utf8')).walkRules(rule => {
  if (rule.parent?.type === 'atrule' && /keyframes/.test(rule.parent.name)) return
  const media = []
  for (let parent = rule.parent; parent && parent.type !== 'root'; parent = parent.parent) if (parent.type === 'atrule' && parent.name === 'media') media.push(parent.params)
  const properties = []
  rule.walkDecls(declaration => properties.push(declaration.prop))
  rules.push({ key: `${basename(cssFile)}:${rule.source.start.line}`, selector: rule.selector, properties, media })
})

// A declared property explains a differing one when it is the same, its shorthand, or its logical twin.
const twins = { width: 'inline-size', height: 'block-size', 'min-width': 'min-inline-size', 'min-height': 'min-block-size', 'max-width': 'max-inline-size', 'max-height': 'max-block-size' }
// Sides and logical directions are dropped from both names (border-color explains border-bottom-color, padding explains padding-inline-start).
const plain = name => name.replace(/-(top|right|bottom|left|block|inline|start|end)(?=-|$)/g, '')
const explains = (declared, differing) => plain(declared) === plain(differing) || plain(differing).startsWith(`${plain(declared)}-`) || declared === differing || differing.startsWith(`${declared}-`) || twins[declared] === differing || (declared === 'gap' && /^(row|column)-gap$/.test(differing)) || (declared === 'font' && differing.startsWith('font-')) || (declared === 'background' && differing.startsWith('background-'))
const derived = new Set(['@box', '@scroll', 'perspective-origin', 'transform-origin'])

const browser = await launchChromium()
const server = await startStaticServer(resolve(args.dist))
const found = new Map()
const unexplained = new Map()
const names = readdirSync(args.before).filter(name => name.endsWith('.styles.gz') && readdirSync(args.after).includes(name))
// --sample N looks at every k-th snapshot only (k = names / N): a big change names its causes within a few screens, the next round finds the rest.
const step = args.sample ? Math.max(1, Math.floor(names.filter(name => !only || only.some(prefix => name.startsWith(`${prefix}-`) || name.startsWith(`${prefix}@`))).length / Number(args.sample))) : 1
let seen = -1
for (const file of names) {
  const label = file.replace(/\.styles\.gz$/, '')
  const [scenarioName, width] = label.split('@')
  if (only && !only.some(prefix => scenarioName === prefix || scenarioName.startsWith(`${prefix}-`))) continue
  if (args.width && !args.width.split(',').includes(width)) continue
  seen += 1
  if (seen % step) continue
  const changes = compareLines(readFlat(join(args.before, file)), readFlat(join(args.after, file))).filter(change => !derived.has(change.property) && ((change.before !== null && change.after !== null) || (/::(before|after)$/.test(change.path) && change.property === 'content')))
  if (!changes.length) continue
  const scenario = styleScenarios.find(item => item.name === scenarioName)
  const { context, page } = await openScenario(browser, server, scenario, Number(width), new Set())
  try {
    const answers = await page.evaluate(({ changes, rules }) => {
      const pick = path => {
        let element = document.documentElement
        for (const part of path.replace(/::(before|after)$/, '').split('>').slice(1)) {
          const [, tag, index] = /^([a-z0-9-]+)(?:\[(\d+)\])?$/.exec(part)
          let seen = -1
          element = [...element.children].find(child => child.tagName.toLowerCase() === tag && ++seen === Number(index ?? 0))
          if (!element) return null
        }
        return element
      }
      return changes.map(change => {
        const element = pick(change.path)
        if (!element) return { change, missing: true, hits: [] }
        const pseudo = /::(before|after)$/.test(change.path)
        const hits = rules.filter(rule => rule.media.every(query => matchMedia(query).matches)).filter(rule => {
          let selector = rule.selector
          if (pseudo) { if (!/::(before|after)/.test(selector)) return false; selector = selector.replace(/::(before|after)/g, '') } else if (/::(before|after)|::[a-z-]+/.test(selector)) return false
          try { return element.matches(selector) } catch { return false }
        })
        return { change, hits: hits.map(rule => ({ key: rule.key, properties: rule.properties })) }
      })
    }, { changes, rules })
    for (const { change, hits, missing } of answers) {
      const causes = hits.filter(hit => hit.properties.some(declared => explains(declared, change.property)))
      if (missing || !causes.length) { unexplained.set(change.property, (unexplained.get(change.property) ?? 0) + 1); continue }
      for (const cause of causes) {
        const entry = found.get(cause.key) ?? { count: 0, properties: new Set(), snapshots: new Set() }
        entry.count += 1; entry.properties.add(change.property); entry.snapshots.add(label)
        found.set(cause.key, entry)
      }
    }
  } finally {
    await context.close()
  }
}
await browser.close()
await server.close()
const byLine = new Map(rules.map(rule => [rule.key, rule]))
for (const [line, entry] of [...found].sort((a, b) => (a[0] < b[0] ? -1 : 1))) {
  console.log(`line ${line}: ${entry.count} differing values (${[...entry.properties].slice(0, 6).join(', ')}), e.g. ${[...entry.snapshots][0]}\n    ${byLine.get(line).selector.replace(/\s+/g, ' ').slice(0, 150)}`)
}
console.log(`${found.size} rules named; ${[...unexplained.values()].reduce((sum, count) => sum + count, 0)} differing values no rule of the file declares (consequences, or another file): ${[...unexplained].slice(0, 12).map(([property, count]) => `${property} x${count}`).join(', ')}`)
