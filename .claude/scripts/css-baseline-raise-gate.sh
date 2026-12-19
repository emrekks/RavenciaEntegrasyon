#!/usr/bin/env bash
# CI gate: a raised CSS baseline needs a reason. Compares src/MarketplaceHub.Web/scripts/css-growth-baseline.json at <base> and at
# <head> with the rules of the check itself (src/MarketplaceHub.Web/scripts/css-growth-rules.mjs `raises`, no packages needed):
# every measure a file may count more of at <head> (a file new to the baseline counts from what a new file may hold, so recording
# it at all, or marking it legacy, is a raise) must have an entry added in the same range to css-baseline-raises.json next to it,
# with the same file and metric, "to" equal to the new allowance ("unheld" for a measure no longer counted), and a non-empty
# reason. Lowering never needs anything, and `check-css-growth.mjs --write-baseline` only lowers, so only a hand edit can raise.
# Exit 0: no raise or every raise explained; 1: an unexplained raise; 2: usage.
#   bash .claude/scripts/css-baseline-raise-gate.sh <base> <head>
# An empty or all-zero <base> (a new branch's first push) or one that is not in the clone falls back to the merge base with
# origin/main; CSS_GATE_OFF_MAIN=1 (Validate sets it for every ref but main) always compares with that merge base, so a branch is
# judged against main however many times it was pushed.
set -Eeuo pipefail

baseline_path="src/MarketplaceHub.Web/scripts/css-growth-baseline.json"
log_path="src/MarketplaceHub.Web/scripts/css-baseline-raises.json"
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
rules="$here/../../src/MarketplaceHub.Web/scripts/css-growth-rules.mjs"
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
node --input-type=module - "$work" "$log_path" "$rules" <<'JS'
import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import { pathToFileURL } from 'node:url'
const [work, logPath, rules] = process.argv.slice(2)
const { raises } = await import(pathToFileURL(rules).href)
const read = name => JSON.parse(readFileSync(join(work, name), 'utf8'))
const entries = log => (Array.isArray(log.raises) ? log.raises : [])
const known = new Set(entries(read('base-log.json')).map(entry => JSON.stringify(entry)))
const added = entries(read('head-log.json')).filter(entry => !known.has(JSON.stringify(entry)))
const found = raises(read('base-baseline.json'), read('head-baseline.json'))
const unexplained = found.filter(raise => !added.some(entry => entry.file === raise.file && entry.metric === raise.metric
  && entry.to === raise.to && typeof entry.reason === 'string' && entry.reason.trim().length > 0))
for (const raise of found) console.log(`  raised ${raise.file} ${raise.metric} ${raise.from} -> ${raise.to}`)
console.log(`css-baseline-raise-gate: ${found.length} raise(s), ${unexplained.length} without a reason.`)
if (unexplained.length) {
  console.error(`::error::The CSS baseline may only fall. A raise needs an entry added to ${logPath} in the same push, e.g.\n`
    + unexplained.map(raise => `  { "file": "${raise.file}", "metric": "${raise.metric}", "from": ${JSON.stringify(raise.from)}, "to": ${JSON.stringify(raise.to)}, "commit": "<sha>", "reason": "<why the CSS could not stay within the baseline>" }`).join(',\n')
    + '\nBetter: write the new rule inside an @layer of its feature CSS so the baseline does not rise.')
  process.exit(1)
}
JS
