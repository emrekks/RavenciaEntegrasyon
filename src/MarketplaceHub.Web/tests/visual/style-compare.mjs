// Compares two folders of style snapshots (style-snapshot.mjs) element by element and property by property.
//
//   node tests/visual/style-compare.mjs <before-folder> <after-folder> [--limit 20] [--full] [--only a,b]
//
// Prints one block per differing snapshot (kinds of change with their element count; `--full` also every element and
// property) and "0 differences" when the screens compute exactly the same. Exit code 1 on any difference.
import { resolve } from 'node:path'
import { compareFolders } from './style-compare-lib.mjs'

const positional = process.argv.slice(2).filter((value, index, all) => !value.startsWith('--') && !['--limit', '--only'].includes(all[index - 1]))
const onlyAt = process.argv.indexOf('--only')
const limitAt = process.argv.indexOf('--limit')
if (positional.length !== 2) { console.error('usage: node tests/visual/style-compare.mjs <before-folder> <after-folder> [--limit 20] [--full] [--only a,b]'); process.exit(2) }
const result = compareFolders(resolve(positional[0]), resolve(positional[1]), { limit: limitAt > 0 ? Number(process.argv[limitAt + 1]) : 20, full: process.argv.includes('--full'), only: onlyAt > 0 ? process.argv[onlyAt + 1].split(',') : null })
for (const line of result.report) console.log(line)
console.log(result.total ? `${result.total} differences in ${result.files.length} snapshots: ${result.files.join(', ')}` : '0 differences')
process.exitCode = result.total ? 1 : 0
