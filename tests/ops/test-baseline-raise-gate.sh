#!/usr/bin/env bash
# .claude/scripts/baseline-raise-gate.sh and its wiring in Validate: a number raised or added in a ratchet's baseline fails the gate
# unless the same range adds its reason in a file under .claude/scripts/baseline-raises/; lowering passes. The CSS baseline is read
# with the check's own rules (css-growth-rules.mjs): a frozen sheet's counts, every file's !important and a legacy mark are held; an
# older feature stylesheet's unlayered rules are not, so a moving record of them is no raise.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
ci="$repository_root/.github/workflows/ci.yml"
gate="$repository_root/.claude/scripts/baseline-raise-gate.sh"
echo "baseline raise gate: the CSS baseline"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1

repo="$work/repo"
git init --quiet --initial-branch=main "$repo"
cd "$repo"
scripts=src/MarketplaceHub.Web/scripts
mkdir -p "$scripts"
frozen=src/styles/design-system.css
# $1: the frozen sheet's unlayered rules, $2: its declarations (300 by default), $3: more entries.
baseline() {
  printf '{\n  "src/a.css": { "important": 0, "rootBumps": 0, "classRepeats": 0, "legacy": true },\n  "src/b.css": { "important": 2, "rootBumps": 0, "classRepeats": 0 },\n  "%s": { "important": 1, "rootBumps": 0, "classRepeats": 0, "unlayered": %s, "declarations": %s, "selectors": 80 }%s\n}\n' \
    "$frozen" "$1" "${2:-300}" "${3:-}" > "$scripts/css-growth-baseline.json"
}
# The format before 19 Dec 2026: lines for a frozen sheet, an unlayered number (a record, never held) for every other file.
old_baseline() {
  printf '{\n  "src/a.css": { "important": 0, "unlayered": %s },\n  "src/b.css": { "important": 2, "unlayered": 40 },\n  "%s": { "important": 1, "unlayered": 100, "lines": 900 }\n}\n' \
    "$1" "$frozen" > "$scripts/css-growth-baseline.json"
}
reasons=.claude/scripts/baseline-raises
# $1: the entry, $2: its file (one per change, topic.json by default).
raise_log() { mkdir -p "$reasons"; printf '{\n  "raises": [%s]\n}\n' "$1" > "$reasons/${2:-topic}.json"; }
commit() { git add --all; git commit --quiet -m "$1"; }
entry() { printf '{ "file": "%s", "metric": "%s", "from": %s, "to": %s, "reason": "%s" }' "$@"; }

baseline 100
commit "base"
base="$(git rev-parse HEAD)"

run_gate() {
  local expected="$1" name="$2" code=0
  shift 2
  out="$(bash "$gate" "$@" 2>&1)" || code=$?
  assert_eq "$expected" "$code" "$name (exit code)"
}
branch() { git checkout --quiet -B "$1" "$base"; }

branch lower
baseline 90
commit "Lower a.css"
run_gate 0 "a lowered number passes without an entry" "$base" HEAD
assert_contains "$out" "0 raise(s)" "nothing was raised"

branch unexplained
baseline 110
commit "Notification detail: keep sizes within the baselines"
run_gate 1 "a raise without an entry fails" "$base" HEAD
assert_contains "$out" "$frozen unlayered 100 -> 110" "the raise is named"
assert_contains "$out" "$reasons/yyyy-mm-dd-topic.json" "the failure says where the reason goes"
assert_contains "$out" "moved or was renamed: say so in the reason" "the failure says what to write for a moved file"

branch explained
baseline 110
raise_log "$(entry "$frozen" unlayered 100 110 "The dialog needs a new unlayered rule until its sheet is layered")"
commit "Raise a.css with a reason"
run_gate 0 "a raise with its entry passes" "$base" HEAD
assert_contains "$out" "1 raise(s), 0 without a reason" "the raise was explained"

branch two-commits
baseline 110
commit "Raise a.css"
raise_log "$(entry "$frozen" unlayered 100 110 "Reason given in a later commit of the same push")"
commit "Explain the a.css raise"
run_gate 0 "an entry added later in the same range counts" "$base" HEAD

branch wrong-number
baseline 120
raise_log "$(entry "$frozen" unlayered 100 110 "Explains another number")"
commit "Raise a.css further than explained"
run_gate 1 "an entry for another number does not explain the raise" "$base" HEAD

for reason in " " "Because" "because because because" "...................." "<why the number could not stay>"; do
  branch empty-reason
  baseline 110
  raise_log "$(entry "$frozen" unlayered 100 110 "$reason")"
  commit "Raise a.css without saying why"
  run_gate 1 "\"$reason\" is no reason" "$base" HEAD
done

# Two branches that each explain a raise add a file each, so merging them in turn (a ship train) never conflicts.
for topic in one two; do
  branch "reason-$topic"
  raise_log "$(entry "src/$topic.css" important 0 1 "The $topic sheet needs it for now")" "2026-12-25-$topic"
  commit "Explain $topic"
done
code=0
merged="$(git merge-tree --write-tree reason-one reason-two 2>&1)" || code=$?
assert_eq 0 "$code" "two branches that each add a reason merge without a conflict"
assert_eq 2 "$(git ls-tree -r --name-only "$merged" -- "$reasons" | wc -l | tr -d ' ')" "both reasons are in the merge"

# An entry that was already there before the range does not explain a new raise to the same number.
git checkout --quiet -B old-entry "$base"
raise_log "$(entry "$frozen" unlayered 100 110 "An old raise, since lowered")"
commit "Old entry"
old="$(git rev-parse HEAD)"
baseline 110
commit "Raise a.css again"
run_gate 1 "an entry from before the range does not count" "$old" HEAD

branch new-file
baseline 100 300 ',
  "src/c.css": { "important": 1, "rootBumps": 0, "classRepeats": 0 }'
commit "Record a new file with an important"
run_gate 1 "a new file recorded above zero is a raise" "$base" HEAD
assert_contains "$out" "src/c.css important 0 -> 1" "a new file counts from 0"

branch frozen-declarations
baseline 100 301
commit "A declaration more in the frozen sheet"
run_gate 1 "a frozen sheet's declarations raised is a raise" "$base" HEAD
assert_contains "$out" "$frozen declarations 300 -> 301" "the declaration ceiling is held"

branch new-legacy
baseline 100 300 ',
  "src/c.css": { "important": 0, "rootBumps": 0, "classRepeats": 0, "legacy": true }'
commit "Mark a new file legacy"
run_gate 1 "marking a new file legacy (its unlayered rules no longer counted) is a raise" "$base" HEAD
assert_contains "$out" "src/c.css unlayered 0 -> unheld" "the mark is named"
raise_log "$(printf '{ "file": "src/c.css", "metric": "unlayered", "from": 0, "to": "unheld", "reason": "Moved from an old folder; layered next" }')"
commit "Explain the legacy mark"
run_gate 0 "a legacy mark with its reason passes" "$base" HEAD

branch legacy-again
sed -i 's/"src\/b.css": { "important": 2, "rootBumps": 0, "classRepeats": 0 }/"src\/b.css": { "important": 2, "rootBumps": 0, "classRepeats": 0, "legacy": true }/' "$scripts/css-growth-baseline.json"
commit "Mark a layered file legacy again"
run_gate 1 "a file that lost its legacy mark cannot get it back without a reason" "$base" HEAD

# The four false alarms of 12-19 Dec 2026 (runs 49882471969, 50249431721, 50483894801, 50485273271): a branch lowered one number and
# --write-baseline also wrote the current unlayered counts of older feature stylesheets that other work had raised. Those counts
# are not held, so a record of them moving is not a raise; the frozen sheet's lowered count passes with it.
git checkout --quiet -B old-format "$base"
old_baseline 100
commit "Baseline in the format before 19 Dec 2026"
old_base="$(git rev-parse HEAD)"
old_baseline 150
sed -i 's/"lines": 900/"lines": 890/' "$scripts/css-growth-baseline.json"
commit "Lower design-system.css; the writer also records a.css at 150"
run_gate 0 "a legacy file's moving unlayered record is no raise" "$old_base" HEAD
assert_contains "$out" "0 raise(s)" "nothing was raised"
# This change's one-time rewrite into the current format: same or lower numbers, declarations and selectors for the frozen sheet,
# a legacy mark instead of the unlayered record.
git checkout --quiet -B rewrite "$old_base"
baseline 100 300
commit "Baseline in the current format"
run_gate 0 "the rewrite from the old format raises nothing" "$old_base" HEAD
assert_contains "$out" "0 raise(s)" "the rewrite is no raise"
git checkout --quiet -B rewrite-raise "$old_base"
baseline 101 300
commit "Rewrite that also raises the frozen sheet"
run_gate 1 "a raise hidden in a format rewrite is still caught" "$old_base" HEAD

# Off main the branch is judged against its merge base with origin/main, however often it was pushed; a usage error otherwise.
branch pushed-twice
baseline 110
commit "First push raises a.css"
first="$(git rev-parse HEAD)"
echo note > note.txt
commit "Second push"
git update-ref refs/remotes/origin/main "$base"
run_gate 0 "for a push to main only its own range counts" "$first" HEAD
BASELINE_GATE_OFF_MAIN=1 run_gate 1 "off main the earlier push's raise still counts" "$first" HEAD
git update-ref -d refs/remotes/origin/main
run_gate 2 "no usable base is an error" "" HEAD

echo "baseline raise gate: the other baselines"
web=src/MarketplaceHub.Web
tests=tests/MarketplaceHub.Application.Tests
git checkout --quiet -B others "$base"
mkdir -p "$web/tests/visual" "$tests/ArchitectureTests" .claude/scripts
echo '{ "files": { "src/a.tsx": 900 }, "longLines": { "src/a.tsx": 3 }, "functions": { "src/a.tsx#A": 320 } }' > "$web/scripts/size-baseline.json"
echo '{ "totalJs": 5000, "chunks": { "a.js": [3000, 100], "b.js": [200] } }' > "$web/scripts/bundle-budget-baseline.json"
echo '{ "files": { "src/a.ts": 2 } }' > "$web/scripts/platform-branch-baseline.json"
echo '{ "count": 2 }' > "$web/scripts/layout-allow-baseline.json"
echo '{ "count": 2, "reasons": { "D3|x": "why" } }' > "$web/scripts/design-sweep-allow-baseline.json"
echo '{ "rules": 7, "entries": 16 }' > "$web/tests/visual/cascade-allow-baseline.json"
echo '{ "count": 1, "keys": ["K1|orders"] }' > "$web/tests/visual/layout-baseline.json"
printf '# note|9\nfile|src/A.cs|900\nlong-lines|src/A.cs|2\n' > "$tests/CodeSizeBaseline.txt"
echo 'Orders/a.golden.delta|2000' > "$tests/GoldenSizeBaseline.txt"
printf 'src/A.cs|2\nsrc/C.cs|1\n' > "$tests/ArchitectureTests/PlatformBranchBaseline.txt"
commit "Every baseline"
run_gate 0 "a baseline file the base does not have is a new ratchet, not a raise" "$base" HEAD
others="$(git rev-parse HEAD)"

# $1: the baseline, $2: a sed edit that raises it, $3: the metric, $4: from, $5: to.
raise_case() {
  local file="$1" edit="$2" metric="$3" from="$4" to="$5"
  git checkout --quiet -B one-raise "$others"
  sed -i "$edit" "$file"
  commit "Raise $file"
  run_gate 1 "$file: a raise without a reason fails" "$others" HEAD
  assert_contains "$out" "raised $file $metric $from -> $to" "$file: the raise is named"
  assert_contains "$out" "$reasons/" "$file: the failure says where the reason goes"
  [[ "$from" == unrecorded ]] && from='"unrecorded"'
  raise_log "$(entry "$file" "$metric" "$from" "$to" "Its code moved here from another file")"
  commit "Explain it"
  run_gate 0 "$file: the same raise with its reason passes" "$others" HEAD
}
raise_case "$web/scripts/size-baseline.json" 's/900/901/' 'files|src/a.tsx' 900 901
raise_case "$web/scripts/size-baseline.json" 's/"src\/a.tsx": 3 /"src\/a.tsx": 3, "src\/b.tsx": 1 /' 'longLines|src/b.tsx' unrecorded 1
raise_case "$web/scripts/bundle-budget-baseline.json" 's/5000/5001/' totalJs 5000 5001
raise_case "$web/scripts/bundle-budget-baseline.json" 's/ 100/ 101/' 'a.js (2)' 100 101
raise_case "$web/scripts/platform-branch-baseline.json" 's/: 2/: 3/' 'files|src/a.ts' 2 3
raise_case "$web/scripts/layout-allow-baseline.json" 's/2/3/' count 2 3
raise_case "$web/scripts/design-sweep-allow-baseline.json" 's/2/3/' count 2 3
raise_case "$web/tests/visual/cascade-allow-baseline.json" 's/16/17/' entries 16 17
raise_case "$web/tests/visual/layout-baseline.json" 's/K1|orders/K2|orders/' 'K2|orders' unrecorded 1
raise_case "$tests/CodeSizeBaseline.txt" 's/|900/|950/' 'file|src/A.cs' 900 950
raise_case "$tests/GoldenSizeBaseline.txt" 's/2000/2001/' 'Orders/a.golden.delta' 2000 2001
raise_case "$tests/ArchitectureTests/PlatformBranchBaseline.txt" '2i src/B.cs|1' 'src/B.cs' unrecorded 1

git checkout --quiet -B others-lower "$others"
sed -i 's/900/890/; s/"src\/a.tsx": 3/"src\/a.tsx": 1/' "$web/scripts/size-baseline.json"
sed -i 's/ 100/ 90/; s/"b.js": \[200\]/"c.js": [900]/' "$web/scripts/bundle-budget-baseline.json"
sed -i '/long-lines/d' "$tests/CodeSizeBaseline.txt"
commit "Lower three; a chunk is renamed"
run_gate 0 "lower numbers, a dropped entry and a chunk's first record pass without a reason" "$others" HEAD
assert_contains "$out" "0 raise(s)" "nothing was raised"

git checkout --quiet -B others-gone "$others"
git rm --quiet "$tests/GoldenSizeBaseline.txt"
commit "Drop a baseline"
run_gate 1 "a listed baseline that is gone fails" "$others" HEAD
assert_contains "$out" "GoldenSizeBaseline.txt is gone" "the missing baseline is named"
cd "$repository_root"

echo "every baseline of the repository is listed"
listed="$(node --input-type=module -e 'const { baselines } = await import(process.argv[1]); console.log(baselines.map(baseline => baseline.path).sort().join("\n"))' "$repository_root/.claude/scripts/baseline-raise-rules.mjs")"
present="$(git ls-files | grep -E '([Bb]aseline\.(json|txt))$' | LC_ALL=C sort)"
assert_eq "$present" "$(LC_ALL=C sort <<<"$listed")" "baseline-raise-rules.mjs lists every *baseline.json and *Baseline.txt"

echo "wiring in ci.yml"
ops_job="$(awk '/^  ops:/ { inside = 1; print; next } inside && /^  [A-Za-z0-9_-]+:/ { exit } inside { print }' "$ci")"
assert_contains "$ops_job" "baseline-raise-gate.sh" "the ops job runs the baseline raise gate"
assert_contains "$ops_job" "fetch-depth: 0" "the gate's job has the history it compares"
assert_contains "$ops_job" "BASELINE_GATE_OFF_MAIN" "off main the branch is compared with main"
unsound="$(node --input-type=module - "$repository_root/.claude/scripts/baseline-raise-rules.mjs" "$repository_root/.claude/scripts/baseline-raises" <<'JS'
import { readdirSync, readFileSync } from 'node:fs'
const [rules, folder] = process.argv.slice(2)
const { isReason } = await import(rules)
for (const name of readdirSync(folder).filter(name => name.endsWith('.json'))) for (const entry of JSON.parse(readFileSync(`${folder}/${name}`, 'utf8')).raises) {
  if (!entry.file || !entry.metric || entry.to === undefined || !isReason(entry.reason)) console.log(`${name}: ${entry.file} ${entry.metric}`)
}
JS
)"
assert_eq "" "$unsound" "every recorded reason of the repository is sound"
assert_contains "$(cat "$repository_root/.claude/scripts/baseline-raise-rules.mjs")" "css-growth-rules.mjs" "the gate reads the baseline with the check's own rules"

finish "test-baseline-raise-gate"
