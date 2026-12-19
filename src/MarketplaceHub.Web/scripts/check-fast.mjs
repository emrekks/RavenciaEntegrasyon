// The quick local check before a push (npm run check:fast; .claude/skills/ship/ship.sh runs it before every push and does not
// push when it fails). It runs, side by side, the checks of Validate's frontend job that read the source files and need no
// build, so a long line, a grown CSS count, a platform branch, a broken release note or a stale api-types.ts fails here in
// about two seconds instead of after a CI round (about 30 minutes each):
//   check:size               long lines, long functions and files (size-baseline.json)
//   check:css                CSS specificity, unlayered rules, frozen sheets (css-growth-baseline.json)
//   check:platform-branches  raw marketplace-code comparisons (platform-branch-baseline.json)
//   check:release-note       every note's format, and a note on a branch that changes what the owner sees
//   check:api-types          api-types.ts is what the contract file generates
//   check:layout-allow       the layout exceptions stay few and owned
//   check:visual-fixtures    every GET endpoint the panel calls has an answer in the visual tests' mocked API
//   test code in the source  a non-test source file holds no fixture marker, API mock or Playwright route and imports nothing
//                            from tests/ (check:no-test-code finds the same in dist/ after a build)
// Each check runs exactly as its npm script does (the command is read from package.json). Validate still runs them all.
//   node scripts/check-fast.mjs
import { spawn } from 'node:child_process'
import { readdirSync, readFileSync } from 'node:fs'
import { join, relative } from 'node:path'
import { pathToFileURL } from 'node:url'
import { FIXTURE_SENTINEL } from '../tests/visual/fixtures/sentinel.mjs'

export const fastChecks = ['check:size', 'check:css', 'check:platform-branches', 'check:release-note', 'check:api-types', 'check:layout-allow', 'check:visual-fixtures']

/** The node arguments of an npm script that is a plain `node <file> [args]` command, or null. */
export function nodeArguments(command) {
  const parts = command.trim().split(/\s+/)
  return parts[0] === 'node' && parts.length > 1 && parts.every(part => /^[\w./:-]+$/.test(part)) ? parts.slice(1) : null
}

const testFile = /\.(?:test|spec)\.[cm]?[jt]sx?$|(?:^|\/)(?:test|__tests__)\//
const forbidden = [FIXTURE_SENTINEL, 'installApiMock', 'page.route']
const testImport = /(?:\bfrom\s*|\bimport\s*\(\s*|\bimport\s+|\brequire\s*\(\s*)['"]([^'"]*(?:^|\/)tests\/[^'"]*)['"]/g

/**
 * Test code in the shipped source: for each non-test source file (src-relative path => text), the forbidden strings it holds and
 * the tests/ modules it imports.
 * @param {Record<string, string>} files
 * @returns {string[]}
 */
export function testCodeLeaks(files) {
  const leaks = []
  for (const [path, text] of Object.entries(files)) {
    if (testFile.test(path)) continue
    for (const needle of forbidden) if (text.includes(needle)) leaks.push(`${path}: "${needle}"`)
    for (const [, specifier] of text.matchAll(testImport)) leaks.push(`${path}: imports ${specifier}`)
  }
  return leaks
}

function sourceFiles(directory) {
  return readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
    const full = join(directory, entry.name)
    if (entry.isDirectory()) return entry.name === 'node_modules' ? [] : sourceFiles(full)
    return /\.(?:[cm]?[jt]sx?)$/.test(entry.name) && !entry.name.endsWith('.d.ts') ? [full] : []
  })
}

function run(name, args, root) {
  const started = Date.now()
  return new Promise(resolve => {
    const child = spawn(process.execPath, args, { cwd: root, stdio: ['ignore', 'pipe', 'pipe'] })
    let output = ''
    child.stdout.on('data', chunk => { output += chunk })
    child.stderr.on('data', chunk => { output += chunk })
    child.on('error', error => resolve({ name, ok: false, output: String(error), ms: Date.now() - started }))
    child.on('close', code => resolve({ name, ok: code === 0, output: output.trim(), ms: Date.now() - started }))
  })
}

async function main() {
  const root = process.cwd()
  const started = Date.now()
  const scripts = JSON.parse(readFileSync(join(root, 'package.json'), 'utf8')).scripts ?? {}
  const runs = fastChecks.map(name => {
    const args = nodeArguments(scripts[name] ?? '')
    return args ? run(name, args, root) : Promise.resolve({ name, ok: false, output: `package.json has no plain "node ..." script ${name}`, ms: 0 })
  })
  const files = Object.fromEntries(sourceFiles(join(root, 'src')).map(file => [relative(root, file).replace(/\\/g, '/'), readFileSync(file, 'utf8')]))
  const leaks = testCodeLeaks(files)
  const results = [...await Promise.all(runs), { name: 'test code in the source', ok: leaks.length === 0, output: leaks.join('\n'), ms: 0 }]
  const failed = results.filter(result => !result.ok)
  for (const result of results) console.log(`${result.ok ? 'ok  ' : 'FAIL'} ${result.name}${result.ms ? ` (${result.ms} ms)` : ''}`)
  for (const result of failed) console.error(`\n--- ${result.name} ---\n${result.output}`)
  const seconds = ((Date.now() - started) / 1000).toFixed(1)
  if (failed.length) {
    console.error(`\ncheck:fast: ${failed.length} of ${results.length} failed in ${seconds} s: ${failed.map(result => result.name).join(', ')}`)
    process.exitCode = 1
  } else console.log(`check:fast: ${results.length} checks passed in ${seconds} s`)
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) await main()
