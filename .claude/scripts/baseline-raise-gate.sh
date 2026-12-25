#!/usr/bin/env bash
# CI gate: a raised baseline needs a reason. Compares every ratchet baseline (the list and what counts as a raise in each:
# baseline-raise-rules.mjs next to this script, no packages needed) at <base> and at <head>: every number that is higher or new at
# <head> must have an entry added in the same range in a file under .claude/scripts/baseline-raises/ (README.md there), with the same
# file and metric, "to" equal to the new number, and a reason that says something (isReason). Lowering never needs anything, and neither does a baseline file that <base> does not have (a new ratchet).
# A listed baseline that is gone at <head> fails: the list has to follow it.
# Exit 0: no raise or every raise explained; 1: an unexplained raise or a missing baseline; 2: usage.
#   bash .claude/scripts/baseline-raise-gate.sh <base> <head>
# An empty or all-zero <base> (a new branch's first push) or one that is not in the clone falls back to the merge base with
# origin/main; BASELINE_GATE_OFF_MAIN=1 (Validate sets it for every ref but main) always compares with that merge base, so a branch
# is judged against main however many times it was pushed.
set -Eeuo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
base="${1:-}"
head="${2:-HEAD}"
if [[ "${BASELINE_GATE_OFF_MAIN:-}" == 1 || -z "$base" || "$base" =~ ^0+$ ]] || ! git cat-file -e "$base^{commit}" 2> /dev/null; then
  base="$(git merge-base origin/main "$head" 2> /dev/null)" || { echo "baseline-raise-gate: no usable base revision." >&2; exit 2; }
fi

echo "baseline-raise-gate: comparing the baselines at $(git rev-parse --short "$base") and $(git rev-parse --short "$head")"
node --input-type=module - "$base" "$head" "$here/baseline-raise-rules.mjs" <<'JS'
import { spawnSync } from 'node:child_process'
import { pathToFileURL } from 'node:url'
const [base, head, rules] = process.argv.slice(2)
const { baselines, placeholder, raisesFolder, unexplained } = await import(pathToFileURL(rules).href)
const git = (...args) => spawnSync('git', args, { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 })
// The file at a revision, or null where it does not exist; any other git failure stops the gate.
function show(revision, path) {
  const listed = git('ls-tree', '--name-only', '--full-tree', revision, '--', path)
  if (listed.status !== 0) throw new Error(listed.stderr)
  if (!listed.stdout.trim()) return null
  const shown = git('show', `${revision}:${path}`)
  if (shown.status !== 0) throw new Error(shown.stderr)
  return shown.stdout
}
// Every entry of every file in the folder of reasons at a revision.
function entries(revision) {
  const listed = git('ls-tree', '-r', '--name-only', '--full-tree', revision, '--', `${raisesFolder}/`)
  if (listed.status !== 0) throw new Error(listed.stderr)
  return listed.stdout.split('\n').filter(path => path.endsWith('.json')).flatMap(path => {
    try { return JSON.parse(show(revision, path)).raises ?? [] } catch (error) { throw new Error(`${path}: ${error.message}`) }
  })
}
const [reasonsBefore, reasonsAfter] = [entries(base), entries(head)]
let raised = 0
let failed = 0
for (const { path, raises, hint } of baselines) {
  const [before, after] = [show(base, path), show(head, path)]
  if (before === null) continue
  if (after === null) {
    failed += 1
    console.error(`::error::${path} is gone: a baseline that moved or was dropped is changed in .claude/scripts/baseline-raise-rules.mjs with it.`)
    continue
  }
  const found = raises(before, after)
  if (!found.length) continue
  raised += found.length
  for (const raise of found) console.log(`  raised ${raise.file} ${raise.metric} ${raise.from} -> ${raise.to}`)
  const open = unexplained(found, reasonsBefore, reasonsAfter)
  if (!open.length) continue
  failed += open.length
  console.error(`::error::${path} may only fall. A raise needs its reason in a new file ${raisesFolder}/yyyy-mm-dd-topic.json in the same push:\n{ "raises": [\n`
    + open.map(({ file, metric, from, to }) => `  ${JSON.stringify({ file, metric, from, to, reason: placeholder })}`).join(',\n')
    + '\n] }\nThe reason is a sentence (at least 15 characters, three different words). A file that only moved or was renamed: say so in the reason and name its old path.'
    + `\n${hint ?? 'Better: change the code so that the number does not rise.'}`)
}
console.log(`baseline-raise-gate: ${raised} raise(s), ${failed} without a reason.`)
if (failed) process.exit(1)
JS
