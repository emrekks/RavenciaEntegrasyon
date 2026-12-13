#!/usr/bin/env bash
# CI gate: a raised CSS baseline needs a reason. Compares src/MarketplaceHub.Web/scripts/css-growth-baseline.json at <base> and at
# <head>; every number that is higher at <head> (a file new to the baseline counts from 0) must have an entry added in the same
# range to css-baseline-raises.json next to it, with the same file and metric, "to" equal to the new number, and a non-empty
# reason. Lowering a number never needs anything. Exit 0: no raise or every raise explained; 1: an unexplained raise; 2: usage.
#   bash .claude/scripts/css-baseline-raise-gate.sh <base> <head>
# An empty or all-zero <base> (a new branch's first push) or one that is not in the clone falls back to the merge base with
# origin/main; CSS_GATE_OFF_MAIN=1 (Validate sets it for every ref but main) always compares with that merge base, so a branch is
# judged against main however many times it was pushed.
set -Eeuo pipefail

baseline_path="src/MarketplaceHub.Web/scripts/css-growth-baseline.json"
log_path="src/MarketplaceHub.Web/scripts/css-baseline-raises.json"
base="${1:-}"
head="${2:-HEAD}"
if [[ "${CSS_GATE_OFF_MAIN:-}" == 1 || -z "$base" || "$base" =~ ^0+$ ]] || ! git cat-file -e "$base^{commit}" 2> /dev/null; then
  base="$(git merge-base origin/main "$head" 2> /dev/null)" || { echo "css-baseline-raise-gate: no usable base revision." >&2; exit 2; }
fi

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
show() { git show "$1:$2" 2> /dev/null || echo '{}'; }
show "$base" "$baseline_path" > "$work/base-baseline.json"
show "$head" "$baseline_path" > "$work/head-baseline.json"
show "$base" "$log_path" > "$work/base-log.json"
show "$head" "$log_path" > "$work/head-log.json"

echo "css-baseline-raise-gate: comparing $baseline_path at $(git rev-parse --short "$base") and $(git rev-parse --short "$head")"
node - "$work" "$log_path" <<'JS'
const { readFileSync } = require('node:fs')
const { join } = require('node:path')
const [work, logPath] = process.argv.slice(2)
const read = name => JSON.parse(readFileSync(join(work, name), 'utf8'))
const before = read('base-baseline.json')
const after = read('head-baseline.json')
const entries = log => (Array.isArray(log.raises) ? log.raises : [])
const known = new Set(entries(read('base-log.json')).map(entry => JSON.stringify(entry)))
const added = entries(read('head-log.json')).filter(entry => !known.has(JSON.stringify(entry)))
const raises = []
for (const [file, counts] of Object.entries(after)) {
  for (const [metric, value] of Object.entries(counts ?? {})) {
    const was = before[file]?.[metric] ?? 0
    if (typeof value === 'number' && value > was) raises.push({ file, metric, from: was, to: value })
  }
}
const unexplained = raises.filter(raise => !added.some(entry => entry.file === raise.file && entry.metric === raise.metric
  && entry.to === raise.to && typeof entry.reason === 'string' && entry.reason.trim().length > 0))
for (const raise of raises) console.log(`  raised ${raise.file} ${raise.metric} ${raise.from} -> ${raise.to}`)
console.log(`css-baseline-raise-gate: ${raises.length} raise(s), ${unexplained.length} without a reason.`)
if (unexplained.length) {
  console.error(`::error::The CSS baseline may only fall. A raise needs an entry added to ${logPath} in the same push, e.g.\n`
    + unexplained.map(raise => `  { "file": "${raise.file}", "metric": "${raise.metric}", "from": ${raise.from}, "to": ${raise.to}, "commit": "<sha>", "reason": "<why the CSS could not stay within the baseline>" }`).join(',\n')
    + '\nBetter: write the new rule inside an @layer of its feature CSS so the baseline does not rise.')
  process.exit(1)
}
JS
