import { readdirSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import { FIXTURE_SENTINEL } from '../tests/visual/fixtures/sentinel.mjs'

// Run after `npm run build` (npm run check:no-test-code, CI frontend job): the shipped JavaScript may hold no fixture
// data and no test plumbing. tests/visual answers the API inside the browser (page.route), so nothing of it may be bundled.
const dist = join(process.cwd(), 'dist')
const forbidden = [FIXTURE_SENTINEL, 'installApiMock', 'page.route']

const scripts = (directory) => readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
  const path = join(directory, entry.name)
  if (entry.isDirectory()) return scripts(path)
  return /\.(m?js|cjs)$/.test(entry.name) ? [path] : []
})

let files
try { files = scripts(dist) } catch { console.error('dist/ yok: önce npm run build çalıştırın.'); process.exit(1) }
if (!files.length) { console.error('dist/ içinde JavaScript bulunamadı.'); process.exit(1) }

const failures = []
for (const file of files) {
  const text = readFileSync(file, 'utf8')
  for (const needle of forbidden) if (text.includes(needle)) failures.push(`${file.slice(dist.length + 1)}: "${needle}"`)
}
if (failures.length) {
  console.error('Test kodu ya da fixture verisi dist içine girmiş:')
  for (const failure of failures) console.error(`  ${failure}`)
  process.exit(1)
}
console.log(`Test kodu taraması temiz (${files.length} JavaScript dosyası).`)
