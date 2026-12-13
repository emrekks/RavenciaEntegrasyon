#!/usr/bin/env bash
# .claude/scripts/css-baseline-raise-gate.sh and its wiring in Validate: a number raised in the web's css-growth-baseline.json
# fails the gate unless the same range adds an entry with its reason to css-baseline-raises.json; lowering passes.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
ci="$repository_root/.github/workflows/ci.yml"
gate="$repository_root/.claude/scripts/css-baseline-raise-gate.sh"
echo "css baseline raise gate"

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
baseline() { printf '{\n  "src/a.css": { "important": 0, "unlayered": %s },\n  "src/b.css": { "important": 2, "unlayered": 40 }%s\n}\n' "$1" "${2:-}" > "$scripts/css-growth-baseline.json"; }
raise_log() { printf '{\n  "raises": [%s]\n}\n' "$1" > "$scripts/css-baseline-raises.json"; }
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
assert_contains "$out" "src/a.css unlayered 100 -> 110" "the raise is named"
assert_contains "$out" "css-baseline-raises.json" "the failure says where the reason goes"

branch explained
baseline 110
raise_log "$(entry src/a.css unlayered 100 110 "The dialog needs a new unlayered rule until its sheet is layered")"
commit "Raise a.css with a reason"
run_gate 0 "a raise with its entry passes" "$base" HEAD
assert_contains "$out" "1 raise(s), 0 without a reason" "the raise was explained"

branch two-commits
baseline 110
commit "Raise a.css"
raise_log "$(entry src/a.css unlayered 100 110 "Reason given in a later commit of the same push")"
commit "Explain the a.css raise"
run_gate 0 "an entry added later in the same range counts" "$base" HEAD

branch wrong-number
baseline 120
raise_log "$(entry src/a.css unlayered 100 110 "Explains another number")"
commit "Raise a.css further than explained"
run_gate 1 "an entry for another number does not explain the raise" "$base" HEAD

branch empty-reason
baseline 110
raise_log "$(entry src/a.css unlayered 100 110 " ")"
commit "Raise a.css with an empty reason"
run_gate 1 "an empty reason does not count" "$base" HEAD

# An entry that was already there before the range does not explain a new raise to the same number.
git checkout --quiet -B old-entry "$base"
raise_log "$(entry src/a.css unlayered 100 110 "An old raise, since lowered")"
commit "Old entry"
old="$(git rev-parse HEAD)"
baseline 110
commit "Raise a.css again"
run_gate 1 "an entry from before the range does not count" "$old" HEAD

branch new-file
baseline 100 ',
  "src/c.css": { "important": 1, "unlayered": 0 }'
commit "Record a new file with an important"
run_gate 1 "a new file recorded above zero is a raise" "$base" HEAD
assert_contains "$out" "src/c.css important 0 -> 1" "a new file counts from 0"

# Off main the branch is judged against its merge base with origin/main, however often it was pushed; a usage error otherwise.
branch pushed-twice
baseline 110
commit "First push raises a.css"
first="$(git rev-parse HEAD)"
echo note > note.txt
commit "Second push"
git update-ref refs/remotes/origin/main "$base"
run_gate 0 "for a push to main only its own range counts" "$first" HEAD
CSS_GATE_OFF_MAIN=1 run_gate 1 "off main the earlier push's raise still counts" "$first" HEAD
git update-ref -d refs/remotes/origin/main
run_gate 2 "no usable base is an error" "" HEAD

echo "wiring in ci.yml"
ops_job="$(awk '/^  ops:/ { inside = 1; print; next } inside && /^  [A-Za-z0-9_-]+:/ { exit } inside { print }' "$ci")"
assert_contains "$ops_job" "css-baseline-raise-gate.sh" "the ops job runs the CSS baseline raise gate"
assert_contains "$ops_job" "fetch-depth: 0" "the gate's job has the history it compares"
assert_contains "$ops_job" "CSS_GATE_OFF_MAIN" "off main the branch is compared with main"
log="$repository_root/src/MarketplaceHub.Web/scripts/css-baseline-raises.json"
assert_contains "$(cat "$log")" '"raises"' "the raise log exists next to the baseline"

finish "test-css-baseline-raise-gate"
