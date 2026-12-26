#!/usr/bin/env bash
# The gate of Validate lets a skipped job pass only when the plan did not ask for it: a job skipped because a job it needs did not
# finish (backend-postgres, backup-chain and postgres-boot behind image-mirror) turns the gate red. The step's script is cut out
# of ci.yml and run on made-up results; its job lists are held to the jobs' own `if:` lines, so a new job cannot stay out of them.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
ci="$tests_dir/../../.github/workflows/ci.yml"
echo "ci gate"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
awk '
  /^      - name: Require every job the plan asked for to have run$/ { in_step = 1; next }
  in_step && !in_run && /^        run: \|$/ { in_run = 1; next }
  in_run { if ($0 !~ /^ *$/ && $0 !~ /^          /) exit; print substr($0, 11) }
' "$ci" > "$work/step.sh"
if [[ -s "$work/step.sh" ]]; then pass "the gate's script was found"; else fail "the gate's script was found"; fi

# "<job> <what its if: asks for>" of every job but the gate, nuget-cache (no check) and image-mirror (its failed copy alone
# is no failure; the jobs behind it have other sources, and are red when they are skipped).
jobs="$(awk '
  /^jobs:/ { on = 1; next }
  on && /^  [a-z-]+:$/ { if (job) print job, kind; job = $1; sub(":", "", job); kind = "always" }
  on && /^    if: needs\.plan\.outputs\.[a-z]+_needed == .true.$/ { kind = $2; gsub(/needs\.plan\.outputs\.|_needed/, "", kind) }
  END { print job, kind }
' "$ci" | grep -vE '^(gate|nuget-cache|image-mirror) ')"
needs_line="$(awk '/^  gate:/ { on = 1 } on && /^    needs: \[/ { print; exit }' "$ci")"
while read -r job _; do assert_contains "${needs_line//[\[\],]/ } " " $job " "$job is in the needs of the gate"; done <<<"$jobs"

# <backend> <frontend> <docs> [<job>=<result>]...: the jobs the plan leaves out are skipped, the others succeed, then the overrides.
# HEAVY (default true) is false on a push of codex/<topic>: the plan leaves the PostgreSQL lanes and the design slices out.
# CHAIN (default true) is the plan's chain_needed: false only for a main push of a commit that already passed.
gate() {
  local needs job kind status=0
  declare -A asked=([always]=true [backend]="$1" [frontend]="$2" [docs]="$3" [chain]="${CHAIN-true}")
  local postgres=false design=false
  [[ "$1" != true ]] || postgres="${HEAVY-true}"
  [[ "$2" != true ]] || design="${HEAVY-true}"
  asked[postgres]="$postgres" asked[design]="$design"
  needs="$(jq -n --arg b "$1" --arg f "$2" --arg d "$3" --arg c "${CHAIN-true}" --arg p "$postgres" --arg u "$design" \
    '{plan: {outputs: {backend_needed: $b, frontend_needed: $f, docs_needed: $d, chain_needed: $c, postgres_needed: $p, design_needed: $u}}}')"
  while read -r job kind; do
    needs="$(jq --arg job "$job" --arg result "$([[ "${asked[$kind]}" == true ]] && echo success || echo skipped)" '.[$job].result = $result' <<<"$needs")"
  done <<<"$jobs"
  shift 3
  for job in "$@"; do needs="$(jq --arg job "${job%%=*}" --arg result "${job#*=}" '.[$job].result = $result' <<<"$needs")"; done
  output="$(NEEDS="$needs" bash "$work/step.sh" 2>&1)" || status=$?
  echo "$status $output"
}
assert_eq "0 " "$(gate true true false)" "everything asked for and passed"
assert_eq "0 " "$(gate false true true)" "a web-only change: the skipped backend jobs pass"
assert_eq "0 " "$(gate true false false)" "a C#-only change: the skipped frontend jobs pass"
assert_eq "0 " "$(HEAVY=false gate true true false)" "a push of codex/<topic>: the heavy checks are left out"
assert_eq "1 Jobs this change needs did not run to success: backend-postgres=skipped ui-design=skipped" "$(HEAVY="" gate true true false)" \
  "a plan that did not say whether to leave them out: skipped heavy checks are red"
assert_eq "0 " "$(CHAIN=false gate false false false)" "a commit that already passed: every job but plan and ops skips"
assert_eq "1 Jobs this change needs did not run to success: ops=skipped" "$(CHAIN=false gate false false false ops=skipped)" "but ops still has to run"
assert_eq "1 Jobs this change needs did not run to success: backup-chain=skipped postgres-boot=skipped" \
  "$(CHAIN="" gate false false false)" "a plan that did not say whether the commit passed: skipped chain jobs are red"
assert_eq "1 Jobs this change needs did not run to success: backup-chain=skipped postgres-boot=skipped backend-postgres=skipped" \
  "$(gate true true false backend-postgres=skipped backup-chain=skipped postgres-boot=skipped)" "jobs skipped behind image-mirror are red"
while read -r job kind; do
  assert_contains "$(gate true true true "$job=skipped")" "1 Jobs this change needs did not run to success: $job=skipped" "$job skipped though asked for ($kind) is red"
done <<<"$jobs"

# A category nobody carries any more must not leave the backup chain unchecked: the only test run of that job fails on no match.
chain="$(awk '/^  backup-chain:$/ { on = 1; next } on && /^  [a-z-]+:$/ { exit } on { print }' "$ci" | grep -E '^ +dotnet test ')"
assert_contains "$chain" '--filter "Category=BackupChain" -- RunConfiguration.TreatNoTestsAsError=true' "backup-chain fails when its filter selects no test"
finish "ci gate"
