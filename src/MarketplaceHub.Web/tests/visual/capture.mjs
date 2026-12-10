// Renders the built panel (dist/) in headless Chromium with a mocked API and a signed-in session, and records, for
// every scenario and width, the full computed style and box of every element (and of ::before/::after when they draw)
// plus a screenshot. diff.mjs compares two such captures.
//
//   node tests/visual/capture.mjs --out tests/visual/.out/current [--dist dist] [--only orders,returns] [--widths 375,1280] [--workers 4]
import { mkdir, writeFile } from 'node:fs/promises'
import { join, resolve } from 'node:path'
import { launchChromium } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { openScenario, snapshot } from './capture-lib.mjs'
import { scenarios, widths as defaultWidths } from './scenarios.mjs'

const args = Object.fromEntries(process.argv.slice(2).reduce((pairs, value, index, all) => {
  if (value.startsWith('--')) pairs.push([value.slice(2), all[index + 1] && !all[index + 1].startsWith('--') ? all[index + 1] : 'true'])
  return pairs
}, []))
const root = resolve(import.meta.dirname, '../..')
const out = resolve(root, args.out ?? 'tests/visual/.out/current')
const only = args.only ? new Set(args.only.split(',')) : null
const widths = args.widths ? args.widths.split(',').map(Number) : defaultWidths
const workers = Number(args.workers ?? 4)

async function captureOne(browser, server, scenario, width, unhandled) {
  const { context, page, errors } = await openScenario(browser, server, scenario, width, unhandled)
  try {
    const name = `${scenario.name}@${width}`
    const data = await page.evaluate(snapshot)
    await writeFile(join(out, `${name}.json`), JSON.stringify({ ...data, errors }))
    await page.screenshot({ path: join(out, `${name}.png`), fullPage: true, animations: 'disabled', caret: 'hide' })
    return { name, data, errors }
  } finally {
    await context.close()
  }
}

const browser = await launchChromium({ args: ['--disable-skia-runtime-opts', '--force-color-profile=srgb', '--disable-gpu', '--disable-partial-raster', '--disable-lcd-text'] })
const server = await startStaticServer(resolve(root, args.dist ?? 'dist'))
await mkdir(out, { recursive: true })
const unhandled = new Set()
const failures = []
const started = Date.now()
// A scenario with `skip` (a reason) is listed but not captured: its opener no longer reaches the window; the capture says so.
for (const scenario of scenarios) if (scenario.skip && (!only || only.has(scenario.name))) console.log(`skipped ${scenario.name}: ${scenario.skip}`)
const queue = scenarios.filter(scenario => !scenario.skip && (!only || only.has(scenario.name))).flatMap(scenario => ((args['force-widths'] === 'true' ? widths : scenario.widths) ?? widths).map(width => [scenario, width]))
try {
  await Promise.all(Array.from({ length: Math.max(1, workers) }, async () => {
    for (let job = queue.shift(); job; job = queue.shift()) {
      const [scenario, width] = job
      // A step that opens a window can miss on a busy machine: two more tries before the capture counts as failed.
      for (let attempt = 1; ; attempt += 1) {
        try {
          const { name, data, errors } = await captureOne(browser, server, scenario, width, unhandled)
          if (errors.length) failures.push(`${name}: ${errors.join(' | ')}`)
          console.log(`captured ${name} (${data.elements.length} elements, ${data.vectors.length} styles)`)
          break
        } catch (error) {
          if (attempt >= 3) { failures.push(`${scenario.name}@${width}: ${error.message.split('\n')[0]}`); break }
        }
      }
    }
  }))
} finally {
  await browser.close()
  await server.close()
}
await writeFile(join(out, '_meta.json'), JSON.stringify({ unhandled: [...unhandled].sort(), failures, seconds: Math.round((Date.now() - started) / 1000) }, null, 2))
if (unhandled.size) console.log(`API requests answered by the empty default:\n  ${[...unhandled].sort().join('\n  ')}`)
if (failures.length) console.log(`Failures:\n  ${failures.join('\n  ')}`)
console.log(`capture finished in ${Math.round((Date.now() - started) / 1000)} s -> ${out}`)
process.exitCode = failures.length ? 1 : 0
