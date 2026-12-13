#!/usr/bin/env bash
# .claude/scripts/shadow-registry-warn.sh: the ::warning annotations that make the week between a review date and the hard failure of
# ShadowCodeRegistryArchitectureTests visible in CI, and its wiring in the ops job of ci.yml.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
tool="$repository_root/.claude/scripts/shadow-registry-warn.sh"
echo "shadow registry warning"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
cat > "$work/registry.cs" <<'CS'
    internal static readonly IReadOnlyList<Family> Families =
    [
        new("first-family",
            [Persistence + "A.cs"],
            "purpose", "2.11", "exit",
            new DateOnly(2026, 12, 16), "reason", 100),
        new("second-family",
            [Persistence + "B.cs"],
            "purpose", "2.2", "exit",
            new DateOnly(2026, 12, 20), "reason", 100),
    ];
CS

run() { out="$(bash "$tool" "$work/registry.cs" "$1" 2>&1)" || fail "the script never fails ($1)"; }

run 2026-12-16
assert_not_contains "$out" "::warning" "on the review date itself: silent"
assert_contains "$out" "0 family(ies) past" "and counted as zero"
run 2026-12-17
assert_contains "$out" "::warning title=Shadow code review date passed::first-family: review date 2026-12-16 passed 1 day(s) ago; the tests fail in 7 day(s)" "one day past: a warning"
assert_not_contains "$out" "second-family" "a family not yet due is not named"
run 2026-12-23
assert_contains "$out" "first-family: review date 2026-12-16 passed 7 day(s) ago; the tests fail in 1 day(s)" "seven days past: last warning day"
assert_contains "$out" "second-family: review date 2026-12-20 passed 3 day(s) ago" "the second family too"
run 2026-12-24
assert_contains "$out" "first-family: review date 2026-12-16 passed 8 day(s) ago; the tests fail now" "eight days past: the tests fail now"

# The real registry is read (its families exist) and the step is in the ops job.
real="$(bash "$tool" "" 2026-01-01)"
assert_contains "$real" "0 family(ies) past" "the real registry parses"
ops_job="$(awk '/^  ops:/ { inside = 1; print; next } inside && /^  [A-Za-z0-9_-]+:/ { exit } inside { print }' "$repository_root/.github/workflows/ci.yml")"
assert_contains "$ops_job" "shadow-registry-warn.sh" "the ops job runs the warning step"

finish "test-shadow-registry-warn"
