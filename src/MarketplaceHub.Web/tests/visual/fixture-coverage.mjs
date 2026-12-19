// Which GET endpoints the panel calls that the visual tests' mocked API (api-mock.mjs, fixtures.mjs) does not answer, found from
// the source without a browser. A new endpoint without a fixture used to surface only in the browser runs, as "fixture yok" /
// "no fixture" on every route, width and theme of eight visual jobs at once; scripts/check-visual-fixtures.mjs (check:fast and
// Validate's frontend job) now names it once, with the module to add the answer to, and the browser runs leave it to that check.
//   - "Called": a hubApi(...) call in a non-test source file whose path is a string or template literal and whose method is GET (no
//     second argument, or one that sets no other method), matched to a GET path of the API contract (openapi.v1.json).
//   - "Answered": a fixture matches the path the way api-mock.mjs does (GET, the exact path or a "^regex"), tried with sample ids.
//   - Gaps that existed before this check (fixture-gaps.json: endpoints of dialogs no visual scenario opens) are listed and may
//     only shrink; every other called-but-unanswered endpoint fails. A browser run still fails on a missing fixture the check cannot
//     see (a path built at run time, a listed gap a new scenario reaches), once per endpoint.
import { readdirSync, readFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { basename, join, relative, resolve } from 'node:path'
import { pathToFileURL } from 'node:url'

const web = resolve(import.meta.dirname, '../..')
const contractFile = resolve(web, '../../tests/MarketplaceHub.Application.Tests/ApiContract/openapi.v1.json')
export const gapsFile = resolve(import.meta.dirname, 'fixture-gaps.json')
const testPath = /\.(?:test|spec)\.[cm]?[jt]sx?$|\.d\.ts$|(?:^|\/)(?:test|__tests__)\//

const segments = path => path.split('/').slice(1)
const staticCount = template => segments(template).filter(segment => !segment.startsWith('{')).length

/** The contract template a concrete or placeholder path ("/x/{}/y") belongs to: the fitting GET path with the most fixed segments. */
export function templateFor(path, templates) {
  const parts = segments(path)
  let best = null
  for (const template of templates) {
    const own = segments(template)
    if (own.length !== parts.length || !own.every((segment, index) => (segment.startsWith('{') ? parts[index] !== '' : segment === parts[index]))) continue
    if (!best || staticCount(template) > staticCount(best)) best = template
  }
  return best
}

/** The GET paths of the API contract, without the /api/v1 prefix. */
export const contractGets = (contract = JSON.parse(readFileSync(contractFile, 'utf8'))) =>
  Object.entries(contract.paths ?? {}).filter(([, item]) => item.get).map(([path]) => path.replace(/^\/api\/v1(?=\/)/, ''))

/**
 * The GET calls of hubApi in the given sources (src-relative path -> text) whose path is a literal: { file, path } with every
 * ${...} of a template turned into "{}" and the query string left out.
 */
export function panelGetCalls(sources, ts = createRequire(join(web, 'package.json'))('typescript')) {
  const calls = []
  for (const [file, text] of Object.entries(sources)) {
    if (testPath.test(file) || !text.includes('hubApi')) continue
    const source = ts.createSourceFile(file, text, ts.ScriptTarget.Latest, true, file.endsWith('x') ? ts.ScriptKind.TSX : ts.ScriptKind.TS)
    const methodOf = init => {
      if (!init) return 'GET'
      let method = null
      const look = node => {
        if (method) return
        if (ts.isPropertyAssignment(node) && node.name.getText(source) === 'method') { method = ts.isStringLiteralLike(node.initializer) ? node.initializer.text.toUpperCase() : 'UNKNOWN'; return }
        ts.forEachChild(node, look)
      }
      look(init)
      return method ?? (ts.isObjectLiteralExpression(init) || ts.isCallExpression(init) ? 'GET' : 'UNKNOWN')
    }
    const pathOf = argument => {
      if (ts.isStringLiteralLike(argument)) return argument.text
      if (ts.isTemplateExpression(argument)) return argument.head.text + argument.templateSpans.map(span => `{}${span.literal.text}`).join('')
      return null
    }
    const visit = node => {
      if (ts.isCallExpression(node) && ts.isIdentifier(node.expression) && node.expression.text === 'hubApi' && node.arguments.length) {
        const path = pathOf(node.arguments[0])
        if (path?.startsWith('/') && methodOf(node.arguments[1]) === 'GET') calls.push({ file, path: path.split('?')[0] })
      }
      ts.forEachChild(node, visit)
    }
    visit(source)
  }
  return calls
}

const samples = ['00000000-0000-0000-0000-000000000001', '1', 'x']

/** Whether a fixture answers GET on the template, matched as api-mock.mjs matches (tried with a few sample ids). */
export function answered(template, fixtureList) {
  const paths = samples.map(sample => template.replace(/\{[^}]*\}/g, sample))
  return fixtureList.some(([matcher]) => {
    const [method, pattern] = matcher.includes(' ') ? matcher.split(' ') : ['GET', matcher]
    if (method !== 'GET') return false
    return paths.some(path => (pattern.startsWith('^') ? new RegExp(pattern).test(path) : path === pattern))
  })
}

/**
 * The coverage of the panel's GET calls: `missing` (called, not answered, not a listed gap: the check fails on these), `stale` (listed
 * gaps that are answered or no longer called: the list can shrink), and every called template with the calls that reach it.
 */
export function coverage({ sources, templates, fixtureList, gaps }) {
  const called = new Map()
  for (const call of panelGetCalls(sources)) {
    const template = templateFor(call.path, templates)
    if (!template) continue
    if (!called.has(template)) called.set(template, [])
    called.get(template).push(call)
  }
  const unanswered = [...called.keys()].filter(template => !answered(template, fixtureList)).sort()
  const listed = new Set(gaps)
  return {
    called,
    missing: unanswered.filter(template => !listed.has(template)),
    stale: gaps.filter(template => !unanswered.includes(template)),
  }
}

/** The fixture module with the most answers under the template's first segment (where its fixture belongs), or null. */
export function moduleFor(template, modules) {
  const first = segments(template)[0].replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
  const under = new RegExp(`^(?:[A-Z]+ )?\\^?/${first}(?:/|$|\\(|\\?)`)
  const counted = modules.map(({ file, list }) => ({ file, count: list.filter(([matcher]) => under.test(matcher)).length })).filter(entry => entry.count > 0)
  counted.sort((one, other) => other.count - one.count)
  return counted[0]?.file ?? null
}

function sourceFiles(directory) {
  return readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
    const full = join(directory, entry.name)
    if (entry.isDirectory()) return entry.name === 'node_modules' ? [] : sourceFiles(full)
    return /\.tsx?$/.test(entry.name) ? [full] : []
  })
}

/** The coverage of this working tree, with what it needs to name the module of each missing fixture. */
export async function readCoverage() {
  const sources = Object.fromEntries(sourceFiles(join(web, 'src')).map(file => [relative(web, file).replace(/\\/g, '/'), readFileSync(file, 'utf8')]))
  const { fixtures } = await import(pathToFileURL(join(import.meta.dirname, 'fixtures.mjs')).href)
  const modules = []
  for (const file of readdirSync(join(import.meta.dirname, 'fixtures')).filter(name => name.endsWith('.mjs')).sort()) {
    const exported = await import(pathToFileURL(join(import.meta.dirname, 'fixtures', file)).href)
    const list = Object.values(exported).filter(value => Array.isArray(value) && value.every(entry => Array.isArray(entry) && typeof entry[0] === 'string')).flat()
    if (list.length) modules.push({ file: `tests/visual/fixtures/${basename(file)}`, list })
  }
  const gaps = JSON.parse(readFileSync(gapsFile, 'utf8')).gaps
  const templates = contractGets()
  return { ...coverage({ sources, templates, fixtureList: fixtures, gaps }), modules, templates }
}

/**
 * For the browser runs (smoke.mjs, layout.mjs, design-sweep.mjs): whether a run reports an unhandled request ("GET /x/1") as a
 * missing fixture. Not when check:visual-fixtures already fails on its endpoint (that check is the one place it fails), and only
 * once per endpoint in a run, not on every route, width and theme. `note()` names what was left to the check.
 */
export async function missingFixtureReporter() {
  try {
    const result = await readCoverage()
    return reporterFor({ known: result.missing, templates: result.templates })
  } catch {
    // Without the coverage every unhandled GET is reported, once per endpoint.
    return reporterFor({ known: [], templates: [] })
  }
}

/** The reporter over the endpoints the check fails on (`known`, templates) and the contract's GET templates. */
export function reporterFor({ known, templates }) {
  const failing = new Set(known)
  const left = new Set()
  const seen = new Set()
  return {
    reports(request) {
      const [method, path] = request.split(' ')
      if (method !== 'GET') return false
      const template = templateFor(path, templates)
      if (template && failing.has(template)) { left.add(`GET ${template}`); return false }
      const endpoint = template ?? path
      if (seen.has(endpoint)) return false
      seen.add(endpoint)
      return true
    },
    note: () => (left.size ? `Missing fixtures left to check:visual-fixtures, which fails on them: ${[...left].sort().join(', ')}` : ''),
  }
}
