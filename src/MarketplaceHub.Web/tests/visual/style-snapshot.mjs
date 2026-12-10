// The computed-style snapshot of screens, for changing CSS without being able to look at the live panel: renders the built
// panel (dist/) on the mocked API (frozen clock, no motion, nothing leaves the machine; no sign-in to anything) and writes,
// for every scenario of style-scenarios.mjs and every width, a sorted flat file of EVERY element's computed properties
// (`path TAB property TAB value`, ::before/::after where they draw; style-flat.mjs). style-compare.mjs lists what differs.
//
//   node tests/visual/style-snapshot.mjs --out <folder> [--dist dist] [--only settings,orders] [--widths 1440,1024,390] [--workers 4]
//   node tests/visual/style-snapshot.mjs --list                      the scenario names (--only takes a name or a name prefix)
//   node tests/visual/style-snapshot.mjs --stability [--only ...]    two runs of the same build into <out>/run1 and run2; the difference must be 0
//
// Flow of a CSS change: build and snapshot BEFORE (`--out before`), change the CSS, build and snapshot AFTER (`--out after`),
// `node tests/visual/style-compare.mjs before after` must print "0 differences". Compare only snapshots made with the same browser.
import { mkdir, writeFile } from 'node:fs/promises'
import { join, resolve } from 'node:path'
import { launchChromium } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { openScenario, snapshot } from './capture-lib.mjs'
import { flatten, writeFlat } from './style-flat.mjs'
import { compareFolders } from './style-compare-lib.mjs'
import { styleScenarios, styleWidths } from './style-scenarios.mjs'

const args = Object.fromEntries(process.argv.slice(2).reduce((pairs, value, index, all) => {
  if (value.startsWith('--')) pairs.push([value.slice(2), all[index + 1] && !all[index + 1].startsWith('--') ? all[index + 1] : 'true'])
  return pairs
}, []))
const root = resolve(import.meta.dirname, '../..')
const only = args.only ? args.only.split(',') : null
const widths = args.widths ? args.widths.split(',').map(Number) : styleWidths
const workers = Number(args.workers ?? 4)
const selected = styleScenarios.filter(scenario => !only || only.some(name => scenario.name === name || scenario.name.startsWith(`${name}-`)))

if (args.list) {
  for (const scenario of styleScenarios) console.log(scenario.name)
  process.exit(0)
}
if (!args.out) { console.error('usage: node tests/visual/style-snapshot.mjs --out <folder> [--only a,b] [--widths 1440,1024,390] [--stability] | --list'); process.exit(2) }
if (!selected.length) { console.error(`no scenario matches --only ${args.only}`); process.exit(2) }

async function snapshotOnce(browser, server, out, unhandled) {
  await mkdir(out, { recursive: true })
  const failures = []
  const queue = selected.flatMap(scenario => widths.map(width => [scenario, width]))
  const started = Date.now()
  await Promise.all(Array.from({ length: Math.max(1, workers) }, async () => {
    for (let job = queue.shift(); job; job = queue.shift()) {
      const [scenario, width] = job
      const name = `${scenario.name}@${width}`
      // A step that opens a window can miss on a busy machine: two more tries before the snapshot counts as failed.
      for (let attempt = 1; ; attempt += 1) {
        try {
          const { context, page, errors } = await openScenario(browser, server, scenario, width, unhandled)
          try {
            const lines = flatten(await page.evaluate(snapshot))
            writeFlat(join(out, `${name}.styles.gz`), lines)
            if (errors.length) failures.push(`${name}: ${errors.join(' | ')}`)
            console.log(`snapshot ${name} (${lines.length} lines)`)
          } finally {
            await context.close()
          }
          break
        } catch (error) {
          if (attempt >= 3) { failures.push(`${name}: ${error.message.split('\n')[0]}`); break }
        }
      }
    }
  }))
  await writeFile(join(out, '_meta.json'), JSON.stringify({ scenarios: selected.map(scenario => scenario.name), widths, failures, seconds: Math.round((Date.now() - started) / 1000) }, null, 2))
  return failures
}

const browser = await launchChromium({ args: ['--disable-skia-runtime-opts', '--force-color-profile=srgb', '--disable-gpu', '--disable-partial-raster', '--disable-lcd-text'] })
const server = await startStaticServer(resolve(root, args.dist ?? 'dist'))
const unhandled = new Set()
let failures = []
let differences = 0
try {
  const out = resolve(root, args.out)
  if (args.stability) {
    failures = [...await snapshotOnce(browser, server, join(out, 'run1'), unhandled), ...await snapshotOnce(browser, server, join(out, 'run2'), unhandled)]
    const result = compareFolders(join(out, 'run1'), join(out, 'run2'))
    differences = result.total
    console.log(`stability: ${selected.length} scenarios x ${widths.length} widths, two runs of the same build: ${result.total} differences`)
    for (const line of result.report.slice(0, 40)) console.log(line)
  } else failures = await snapshotOnce(browser, server, out, unhandled)
} finally {
  await browser.close()
  await server.close()
}
if (unhandled.size) console.log(`API requests answered by the empty default:\n  ${[...unhandled].sort().join('\n  ')}`)
if (failures.length) console.log(`Failures:\n  ${failures.join('\n  ')}`)
process.exitCode = failures.length || differences ? 1 : 0
