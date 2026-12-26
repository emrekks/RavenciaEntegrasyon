// A growth barrier for the size of the TS/TSX/MJS under src, of the check scripts under scripts and of the visual checks under
// tests/visual: lines longer than 250 characters (their number in a file, and the characters beyond 250 they hold together),
// functions and components over 300 lines and files over 800 lines may not grow and no new one may start; the numbers only go down.
// Only code lines count (comments and blank lines are free), and test files are not held to the line length (size-lib.mjs).
// Debt that exists is recorded in size-baseline.json (one entry per line, so parallel branches merge). A fix that lowers a number lowers the baseline with it:
//
//   node scripts/check-size.mjs                   check (npm run check:size, run in CI after lint)
//   node scripts/check-size.mjs --write-baseline  record the current numbers (refuses to raise any; --allow-raise is for a person
//                                                 who has decided to start a new measure)
import { readdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join, relative } from 'node:path'
import { compare, format, limits, measureAll } from './size-lib.mjs'

const root = process.cwd()
const baselineFile = join(root, 'scripts', 'size-baseline.json')

function sourceFiles(directory) {
  return readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
    const full = join(directory, entry.name)
    if (entry.isDirectory()) return entry.name === 'node_modules' ? [] : sourceFiles(full)
    return /\.(?:tsx?|m[jt]s)$/.test(entry.name) && !/\.d\.m?ts$/.test(entry.name) ? [full] : []
  })
}

const sources = Object.fromEntries(['src', 'scripts', 'tests/visual'].flatMap(folder => sourceFiles(join(root, folder))).map(file => [relative(root, file).replace(/\\/g, '/'), readFileSync(file, 'utf8')]))
const current = measureAll(sources)
const total = record => Object.values(record).reduce((a, b) => a + b, 0)
const baseline = JSON.parse(readFileSync(baselineFile, 'utf8'))
const { failures, lowered } = compare(current, baseline)

if (process.argv.includes('--write-baseline')) {
  if (failures.length && !process.argv.includes('--allow-raise')) {
    console.error(`Size baseline only falls; these would rise, baseline not written:\n${failures.join('\n')}`)
    process.exit(1)
  }
  writeFileSync(baselineFile, format(current))
  console.log(`Size baseline written: ${Object.keys(current.files).length} files, ${Object.keys(current.longLines).length} files with long lines, ${Object.keys(current.functions).length} functions.`)
} else if (failures.length) {
  console.error(`Size check failed (limits: line ${limits.lineLength} characters, function ${limits.functionLines} lines, file ${limits.fileLines} lines):`)
  for (const failure of failures) console.error(`  ${failure}`)
  process.exit(1)
} else {
  if (lowered.length) console.log(`${lowered.length} entries fell below the baseline: lower it (node scripts/check-size.mjs --write-baseline).`)
  console.log(`Size check clean (${Object.keys(current.files).length} files, ${Object.keys(current.functions).length} functions, ${total(current.longLines)} long lines with ${total(current.longLineChars)} characters beyond the limit recorded).`)
}
