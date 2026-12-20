// Local tool (not in CI): which rules of the built stylesheets no scenario ever matched. Chromium CSS coverage over the style
// scenarios (style-scenarios.mjs) at 1440, 768 and 375 px, with their hover, focus, theme and open-window states.
//
//   npm run build && npm run check:css-coverage
//   npm run build && node tests/visual/css-coverage.mjs [--out <file.md>] [--dist dist] [--chunks '^(MappingPages|shared)-'] [--only '^map-'] [--widths 1440,768,375]
//
// The report goes to tests/visual/.out/css-coverage.md (git-ignored) unless --out names another file.
//
// A rule that is listed matched no element in any run (or sits in a media query that never applied). That is a CANDIDATE, not a
// proof: a state without a scenario (an error window, a rare field) hides live rules. To delete one needs three proofs: no scenario
// matches it, its class is mentioned by no source file (remove-dead-rules.mjs / dead-selectors.mjs: also built names), and no test.
import { createRequire } from 'node:module'
import { mkdirSync, writeFileSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { launchChromium } from './browser.mjs'
import { startStaticServer } from './server.mjs'
import { openScenario } from './capture-lib.mjs'
import { styleScenarios } from './style-scenarios.mjs'

const require = createRequire(import.meta.url)
const postcss = require('postcss')
const args = Object.fromEntries(process.argv.slice(2).reduce((pairs, value, index, all) => {
  if (value.startsWith('--')) pairs.push([value.slice(2), all[index + 1] && !all[index + 1].startsWith('--') ? all[index + 1] : 'true'])
  return pairs
}, []))
const out = resolve(args.out ?? resolve(import.meta.dirname, '.out/css-coverage.md'))
const chunks = new RegExp(args.chunks ?? '^(MappingPages|shared)-')
const only = args.only ? new RegExp(args.only) : null
const widths = (args.widths ?? '1440,768,375').split(',').map(Number)
const browser = await launchChromium()
const server = await startStaticServer(resolve(args.dist ?? 'dist'))
const files = new Map()
const list = styleScenarios.filter(scenario => !only || only.test(scenario.name))
console.log(`${list.length} scenarios x ${widths.length} widths`)
for (const scenario of list) for (const width of widths) {
  const wrapped = { ...scenario, before: async page => { await page.coverage.startCSSCoverage(); await scenario.before?.(page) } }
  try {
    const { context, page } = await openScenario(browser, server, wrapped, width, new Set())
    for (const entry of await page.coverage.stopCSSCoverage()) {
      const name = entry.url.replace(/^.*\/assets\//, '')
      if (!/\.css$/.test(name) || !chunks.test(name)) continue
      const file = files.get(name) ?? { text: entry.text, ranges: [] }
      file.ranges.push(...entry.ranges.map(range => [range.start, range.end]))
      files.set(name, file)
    }
    await context.close()
  } catch (error) { console.log(`skip ${scenario.name}@${width}: ${String(error.message).split('\n')[0].slice(0, 80)}`) }
}
const lines = []
for (const [name, file] of [...files].sort()) {
  const merged = []
  for (const range of file.ranges.sort((a, b) => a[0] - b[0])) { const last = merged[merged.length - 1]; if (last && range[0] <= last[1]) last[1] = Math.max(last[1], range[1]); else merged.push([...range]) }
  const used = offset => merged.some(range => offset >= range[0] && offset < range[1])
  const dead = []
  let total = 0, deadBytes = 0
  postcss.parse(file.text).walkRules(rule => {
    if (rule.parent?.type === 'atrule' && /keyframes/.test(rule.parent.name)) return
    total += 1
    const start = rule.source.start.offset
    if (used(start)) return
    const bytes = rule.source.end.offset - start
    deadBytes += bytes
    dead.push(`- ${rule.parent?.type === 'atrule' ? `[@${rule.parent.name} ${rule.parent.params}] `.slice(0, 66) : ''}${rule.selector.replace(/\s+/g, ' ').slice(0, 170)} (${bytes} B)`)
  })
  lines.push(`## ${name}: ${file.text.length} bytes, ${total} rules, ${dead.length} never matched (${deadBytes} bytes, ${Math.round(deadBytes / file.text.length * 100)}%)`, ...dead, '')
  console.log(`${name}: ${file.text.length} B, ${total} rules, ${dead.length} never matched`)
}
mkdirSync(dirname(out), { recursive: true })
writeFileSync(out, lines.join('\n'))
console.log(`Report: ${out}`)
await browser.close(); await server.close()
