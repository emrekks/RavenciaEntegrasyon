// A growth barrier for raw comparisons against marketplace codes in the web source (see platform-branch-lib.mjs for what counts):
// a file's count may not rise, no file may start with a branch, and the numbers only go down. The baseline is
// platform-branch-baseline.json (one file per line). A move that lowers a count lowers the baseline with it:
//
//   node scripts/check-platform-branches.mjs                   check (npm run check:platform-branches; also run by npm test)
//   node scripts/check-platform-branches.mjs --write-baseline  record the current numbers (refuses to raise any; --allow-raise is for
//                                                              a person who has decided that a branch must stay)
import { readdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join, relative } from 'node:path'
import { compare, format, isScanned, measureAll } from './platform-branch-lib.mjs'

const root = process.cwd()
const baselineFile = join(root, 'scripts', 'platform-branch-baseline.json')

function sourceFiles(directory) {
  return readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
    const full = join(directory, entry.name)
    if (entry.isDirectory()) return entry.name === 'node_modules' ? [] : sourceFiles(full)
    return [full]
  })
}

const sources = Object.fromEntries(sourceFiles(join(root, 'src'))
  .map(file => relative(root, file).replace(/\\/g, '/'))
  .filter(isScanned)
  .map(path => [path, readFileSync(join(root, path), 'utf8')]))
const current = measureAll(sources)
const baseline = JSON.parse(readFileSync(baselineFile, 'utf8')).files
const { failures, lowered } = compare(current, baseline)
const total = counts => Object.values(counts).reduce((a, b) => a + b, 0)

if (process.argv.includes('--write-baseline')) {
  if (failures.length && !process.argv.includes('--allow-raise')) {
    console.error(`Platform branch baseline only falls; these would rise, baseline not written:\n${failures.join('\n')}`)
    process.exit(1)
  }
  writeFileSync(baselineFile, format(current))
  console.log(`Platform branch baseline written: ${total(current)} branches in ${Object.keys(current).length} files.`)
} else if (failures.length) {
  console.error('Platform branch check failed (a comparison against a marketplace code was added; the count per file may only shrink):')
  for (const failure of failures) console.error(`  ${failure}`)
  process.exit(1)
} else {
  if (lowered.length) console.log(`${lowered.length} file(s) fell below the baseline: lower it (node scripts/check-platform-branches.mjs --write-baseline).`)
  console.log(`Platform branch check clean (${total(current)} branches in ${Object.keys(current).length} files).`)
}
