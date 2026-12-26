#!/usr/bin/env bash
# The two UI jobs of Validate are part of the required gate: `ui-layout` (QA-001 / UX-002 / OPS-009, 11 Dec 2026) and the sliced
# `ui-design` (12 Dec 2026: the independent audit made it the block for the Test and UX work). Neither may be advisory again (no
# continue-on-error), both stay in the needs of `gate`, the frontend marker waits for both, and `ui-design` keeps its parallel slices
# (a matrix over route-shard.mjs; the slices together hold every route, tests/visual/route-shard.test.mjs) and the same skip rule as
# `ui-layout`: it runs only when the frontend inputs changed, so a backend/ops/docs-only change still skips it.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
ci="$tests_dir/../../.github/workflows/ci.yml"
echo "ci ui gate"

# The text of one top-level job: from its "  <name>:" line to the next job or the comment above it (two-space indent) or
# the end of the file.
job_text() {
  # The awk program is single-quoted on purpose: its $0 belongs to awk.
  # shellcheck disable=SC2016
  awk -v job="$1" '
    $0 ~ "^  " job ":[ \t]*$" { inside = 1; print; next }
    inside && (/^  [A-Za-z0-9_-]+:[ \t]*$/ || /^  #/) { exit }
    inside { print }
  ' "$ci"
}

layout="$(job_text ui-layout)"
gate="$(job_text gate)"
needs_line="$(grep -m1 -E '^    needs: \[' <<<"$gate" || true)"
assert_contains "$layout" "runs-on:" "the ui-layout job is found"
assert_not_contains "$layout" "continue-on-error" "ui-layout is not advisory"
assert_contains "$needs_line" "ui-layout" "ui-layout is in the needs of the gate"
assert_contains "$gate" "needs.ui-layout.result == 'success'" "the frontend marker waits for ui-layout"
design="$(job_text ui-design)"
assert_contains "$design" "runs-on:" "the ui-design job is found"
assert_not_contains "$design" "continue-on-error" "ui-design is not advisory"
assert_contains "$needs_line" "ui-design" "ui-design is in the needs of the gate"
assert_contains "$gate" "needs.ui-design.result == 'success'" "the frontend marker waits for ui-design"
assert_contains "$design" "matrix:" "ui-design runs as parallel slices"
assert_contains "$design" "fail-fast: false" "a red slice does not cancel the others (one run lists every finding)"
assert_contains "$design" "route-shard.mjs" "the slices come from route-shard.mjs"
assert_contains "$design" "strategy.job-total" "the slice count is the matrix size (no second number to keep in step)"
assert_contains "$design" "needs.plan.outputs.design_needed == 'true'" "ui-design skips like ui-layout when the frontend inputs did not change, and on a push of codex/<topic> (test-ci-prior-validate.sh)"
assert_contains "$layout" "needs.plan.outputs.frontend_needed == 'true'" "ui-layout skips when the frontend inputs did not change"
for check in design-sweep.mjs phone-layers.mjs phone-sheets.mjs; do
  assert_contains "$design" "$check" "ui-design still runs $check"
done
assert_contains "$design" 'matrix.shard == 0' "the tip layer and the cascade check run once (slice 0)"
finish "ci ui gate"
