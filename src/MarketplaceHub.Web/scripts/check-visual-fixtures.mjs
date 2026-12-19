// Every GET endpoint the panel calls has an answer in the visual tests' mocked API (npm run check:visual-fixtures; check:fast and
// Validate's frontend job run it). A missing one used to fail eight browser jobs at once, on every route, width and theme; this
// check names it once, with the module its answer belongs in, and the browser runs leave it to this check. How a call and an
// answer are found: tests/visual/fixture-coverage.mjs. Gaps older than the check are listed in tests/visual/fixture-gaps.json.
//   node scripts/check-visual-fixtures.mjs
import { moduleFor, readCoverage } from '../tests/visual/fixture-coverage.mjs'

const { called, missing, stale, modules } = await readCoverage()
for (const template of stale) console.log(`check-visual-fixtures: ${template} has a fixture now or is no longer called; remove it from tests/visual/fixture-gaps.json.`)
if (missing.length) {
  console.error(`check-visual-fixtures: the panel calls ${missing.length} GET endpoint(s) the visual tests' mocked API does not answer:`)
  for (const template of missing) {
    const where = moduleFor(template, modules) ?? 'a module of tests/visual/fixtures/ (tests/visual/fixtures.mjs lists them)'
    const pattern = template.includes('{') ? `'^${template.replace(/\{[^}]*\}/g, '([^/]+)')}$'` : `'GET ${template}'`
    const calls = called.get(template).map(call => call.file)
    console.error(`  GET /api/v1${template} (called in ${[...new Set(calls)].join(', ')})\n    add [${pattern}, <answer>] to ${where}`)
  }
  console.error('A fixture is [matcher, answer]: "METHOD /path" or "^regex" after /api/v1, and a JSON body or a function of { url, path, match, body }.')
  process.exit(1)
}
console.log(`check-visual-fixtures: ok (${called.size} GET endpoints the panel calls with a literal path; every one is answered or a listed old gap).`)
