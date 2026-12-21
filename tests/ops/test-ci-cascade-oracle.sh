#!/usr/bin/env bash
# The cascade oracle in CI (rule audit of 19 Dec 2026, P14): its own workflow (.github/workflows/cascade-oracle.yml), weekly and on a
# change of the cascade model, never a job of Validate, and it only reports. This test keeps it so: outside Validate and Deploy,
# triggered by tests/visual/cascade*.mjs and a weekly schedule, one runner per style-snapshot width (the same list as
# styleWidths), read-only permissions, a contradiction reported without a red run, the report kept as an artifact.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
workflow="$repository_root/.github/workflows/cascade-oracle.yml"
web="$repository_root/src/MarketplaceHub.Web"
echo "ci cascade oracle"

text="$(cat "$workflow")"
validate="$(cat "$repository_root/.github/workflows/ci.yml")"
deploy="$(cat "$repository_root/.github/workflows/deploy.yml")"

# Outside Validate and the release path.
assert_not_contains "$validate" "cascade-oracle" "Validate does not run the oracle"
assert_contains "$deploy" "workflows: [Validate]" "Deploy follows Validate only"

# When it runs.
assert_contains "$text" "schedule:" "the oracle runs on a schedule"
cron="$(sed -nE 's/^    - cron: "([^"]+)".*/\1/p' "$workflow")"
read -r -a cron_fields <<< "$cron"
assert_eq 5 "${#cron_fields[@]}" "the schedule is one cron line"
assert_eq "*" "${cron_fields[2]:-}" "any day of the month"
assert_eq "*" "${cron_fields[3]:-}" "any month"
if [[ "${cron_fields[4]:-}" =~ ^[0-6]$ ]]; then pass "once a week (one weekday)"; else fail "once a week (weekday field '${cron_fields[4]:-}')"; fi
assert_contains "$text" "workflow_dispatch:" "the oracle can be started by hand"
assert_contains "$text" 'branches: [main]' "only a push to main runs it: it holds nothing back, so it takes no runner from a branch's Validate"
assert_not_contains "$text" "pull_request" "it does not run a second time for a pull request"
paths="$(awk '/^    paths:/ { inside = 1; next } inside && /^      - / { sub(/^      - /, ""); print; next } inside { exit }' "$workflow")"
assert_contains "$paths" "src/MarketplaceHub.Web/tests/visual/cascade*.mjs" "a change of the cascade model runs it"
assert_contains "$paths" ".github/workflows/cascade-oracle.yml" "a change of the workflow runs it"
shopt -s nullglob
models=("$web"/tests/visual/cascade*.mjs)
shopt -u nullglob
if (( ${#models[@]} >= 5 )); then pass "the path pattern names the cascade model files (${#models[@]})"; else fail "the path pattern matches only ${#models[@]} files"; fi

# Least privilege: read-only contents, no job widening it.
assert_contains "$text" $'\npermissions:\n  contents: read\n' "the workflow reads the repository and nothing more"
assert_eq 1 "$(grep -c 'permissions:' "$workflow")" "no job widens the permissions"
assert_not_contains "$text" "actions/cache@" "the Chromium cache is only restored, never written"

# One runner per width, the widths of the style snapshots.
style_widths="$(sed -nE 's/^export const styleWidths = \[([0-9, ]+)\].*/\1/p' "$web/tests/visual/style-scenarios.mjs" | tr -d ' ')"
matrix_widths="$(sed -nE 's/^        width: \[([0-9, ]+)\]$/\1/p' "$workflow" | tr -d ' ')"
assert_contains "$style_widths" "," "styleWidths is read"
assert_eq "$style_widths" "$matrix_widths" "the matrix runs every style-snapshot width"
assert_contains "$text" "fail-fast: false" "a width does not cancel the others"
assert_contains "$text" "node tests/visual/cascade-oracle.mjs --widths \"\$WIDTH\" --out" "each runner reads its width and writes the JSON report"

# Report only: the oracle's exit code is kept, a missing report is the only failure, contradictions are warnings.
assert_contains "$text" "|| status=\$?" "a contradiction does not stop the step"
assert_contains "$text" "[[ ! -s \"tests/visual/.out/cascade-oracle-\$WIDTH.json\" ]]" "a run without a report fails"
assert_contains "$text" "::warning title=Cascade oracle" "a contradiction is a warning annotation"
assert_contains "$text" "GITHUB_STEP_SUMMARY" "the numbers go to the run summary"
assert_contains "$text" "timeout 75m node" "the oracle is cut before the job limit"
assert_contains "$text" "timeout-minutes: 90" "the job has a time limit"
assert_contains "$text" "actions/upload-artifact@" "the report is kept as an artifact"
assert_contains "$text" "if: always()" "the report is kept for a failed run too"

# The oracle writes the fields the report step reads.
oracle="$(cat "$web/tests/visual/cascade-oracle.mjs")"
for field in pairs pages elements exercised bothSidesOnOnePage factProblems pairProblems failures; do
  assert_contains "$oracle" "$field" "the oracle's report has $field"
done
assert_contains "$oracle" "if (args.out) writeFileSync(args.out" "the oracle writes its report before it sets the exit code"

# check:css-coverage runs without arguments: its report goes under tests/visual/.out/, which git ignores.
coverage="$(cat "$web/tests/visual/css-coverage.mjs")"
assert_not_contains "$coverage" "process.exit(2)" "check:css-coverage needs no --out"
assert_contains "$coverage" "'.out/css-coverage.md'" "its default report path"
assert_contains "$(cat "$web/tests/visual/.gitignore")" ".out/" "tests/visual/.out is ignored by git"
assert_contains "$(cat "$web/package.json")" '"check:css-coverage": "node tests/visual/css-coverage.mjs"' "the npm script passes no --out"

finish "test-ci-cascade-oracle"
