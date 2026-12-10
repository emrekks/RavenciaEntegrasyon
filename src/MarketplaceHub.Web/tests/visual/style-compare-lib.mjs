// Compares two folders of style snapshots (style-snapshot.mjs) file by file; shared by style-compare.mjs and the
// snapshot tool's own stability check.
import { readdirSync } from 'node:fs'
import { join } from 'node:path'
import { compareLines, groupChanges, readFlat } from './style-flat.mjs'

// `only`: scenario names (or name prefixes) to look at; a folder holding more snapshots than were retaken is not an error.
const snapshots = (folder, only) => readdirSync(folder).filter(name => name.endsWith('.styles.gz') && (!only || only.some(prefix => name.startsWith(`${prefix}@`) || name.startsWith(`${prefix}-`)))).sort()

/**
 * `{ total, files, report }`: `total` counts the differing lines (a missing snapshot counts as one), `files` the names that
 * differ, `report` is the readable account, one block per differing snapshot: the kinds of change with their element count,
 * then every element and property (`full: true`; otherwise the first `limit`).
 */
export function compareFolders(before, after, { limit = 20, full = false, only = null } = {}) {
  const left = snapshots(before, only)
  const right = snapshots(after, only)
  const report = []
  const files = []
  let total = 0
  for (const name of new Set([...left, ...right])) {
    const label = name.replace(/\.styles\.gz$/, '')
    if (!left.includes(name) || !right.includes(name)) {
      report.push(`${label}: only in ${left.includes(name) ? 'the first' : 'the second'} folder`)
      files.push(label)
      total += 1
      continue
    }
    const changes = compareLines(readFlat(join(before, name)), readFlat(join(after, name)))
    if (!changes.length) continue
    total += changes.length
    files.push(label)
    const elements = new Set(changes.map(change => change.path.replace(/::(before|after)$/, '')))
    report.push(`${label}: ${changes.length} differing lines in ${elements.size} elements`)
    for (const group of groupChanges(changes).slice(0, full ? Infinity : limit)) report.push(`  ${group.paths.size}x ${group.key}\n      e.g. ${[...group.paths][0]}`)
    if (full) for (const change of changes) report.push(`    ${change.path} | ${change.property}: ${change.before ?? '(absent)'} -> ${change.after ?? '(absent)'}`)
  }
  return { total, files, report }
}
