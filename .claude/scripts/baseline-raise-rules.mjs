// The baselines of the ratchets (every checked-in file of recorded debt or sizes that may only fall) and what counts as a raise in
// each, for .claude/scripts/baseline-raise-gate.sh. No packages: Validate's ops job runs it without npm ci. A new baseline file
// goes into this list; tests/ops/test-baseline-raise-gate.sh fails while one is missing.
// The CSS baseline keeps its own reading (css-growth-rules.mjs). Every raise is explained in a file of its own under raisesFolder
// (README.md there), so two branches that each explain one never conflict.
import { raises as cssRaises } from '../../src/MarketplaceHub.Web/scripts/css-growth-rules.mjs'

export const raisesFolder = '.claude/scripts/baseline-raises'
const web = 'src/MarketplaceHub.Web'
const tests = 'tests/MarketplaceHub.Application.Tests'

// Readers: a baseline's text as { metric: number }.
const numbers = (record, prefix = '') => Object.fromEntries(Object.entries(record ?? {}).filter(([, value]) => typeof value === 'number').map(([key, value]) => [prefix + key, value]))
const readTop = text => numbers(JSON.parse(text))
const readGroups = text => Object.assign({}, ...Object.entries(JSON.parse(text)).map(([group, record]) => numbers(record, `${group}|`)))
const readKeys = text => Object.fromEntries((JSON.parse(text).keys ?? []).map(key => [key, 1]))
// "kind|name|number" rows, # comments.
const readRows = text => Object.fromEntries(text.split(/\r?\n/).map(row => row.trim()).filter(row => row && !row.startsWith('#'))
  .map(row => [row.slice(0, row.lastIndexOf('|')), Number(row.slice(row.lastIndexOf('|') + 1))]))
const readBundle = text => {
  const { totalJs, chunks } = JSON.parse(text)
  return { totalJs, ...Object.assign({}, ...Object.entries(chunks ?? {}).map(([name, sizes]) => Object.fromEntries(sizes.map((bytes, index) => [index ? `${name} (${index + 1})` : name, bytes])))) }
}

/**
 * Every metric that is higher after than before. A metric the baseline did not hold before is new debt ("unrecorded"), except with
 * `newIsFree`: a bundle chunk's first record only narrows what it may weigh (350 KiB without one).
 */
function compare(path, read, newIsFree = false) {
  return (before, after) => {
    const was = read(before)
    return Object.entries(read(after)).filter(([metric, now]) => was[metric] === undefined ? !newIsFree : now > was[metric])
      .map(([metric, now]) => ({ file: path, metric, from: was[metric] ?? 'unrecorded', to: now }))
  }
}
const baseline = (path, read, newIsFree) => ({ path, raises: compare(path, read, newIsFree) })

export const baselines = [
  { path: `${web}/scripts/css-growth-baseline.json`, raises: (before, after) => cssRaises(JSON.parse(before), JSON.parse(after)), hint: 'Better: write the new rule inside an @layer of its feature CSS so the baseline does not rise.' },
  baseline(`${web}/scripts/size-baseline.json`, readGroups),
  baseline(`${web}/scripts/bundle-budget-baseline.json`, readBundle, true),
  baseline(`${web}/scripts/platform-branch-baseline.json`, readGroups),
  baseline(`${web}/scripts/layout-allow-baseline.json`, readTop),
  baseline(`${web}/scripts/design-sweep-allow-baseline.json`, readTop),
  baseline(`${web}/tests/visual/cascade-allow-baseline.json`, readTop),
  baseline(`${web}/tests/visual/layout-baseline.json`, readKeys),
  baseline(`${tests}/CodeSizeBaseline.txt`, readRows),
  baseline(`${tests}/GoldenSizeBaseline.txt`, readRows),
  baseline(`${tests}/ArchitectureTests/PlatformBranchBaseline.txt`, readRows),
]

/** What the gate offers as the reason to fill in; it is not one. */
export const placeholder = '<why the number could not stay>'

/** Whether a reason says something: at least 15 characters and three different words, not the placeholder. */
export function isReason(reason) {
  if (typeof reason !== 'string' || reason.includes(placeholder)) return false
  const words = reason.toLowerCase().match(/[\p{L}\p{N}]+/gu) ?? []
  return reason.trim().replace(/\s+/g, ' ').length >= 15 && new Set(words).size >= 3
}

/** The raises that no entry added in the same range explains: same file and metric, the new number, a reason. */
export function unexplained(raises, entriesBefore, entriesAfter) {
  const known = new Set(entriesBefore.map(entry => JSON.stringify(entry)))
  const added = entriesAfter.filter(entry => !known.has(JSON.stringify(entry)))
  return raises.filter(raise => !added.some(entry => entry.file === raise.file && entry.metric === raise.metric && entry.to === raise.to && isReason(entry.reason)))
}
