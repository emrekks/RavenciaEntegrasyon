#!/usr/bin/env bash
# The layout job of Validate is part of the required gate (QA-001 / UX-002 / OPS-009, 11 Dec 2026): `ui-layout` must not be
# advisory again (no continue-on-error), it must stay in the needs of `gate`, and the frontend marker waits for it.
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
finish "ci ui gate"
