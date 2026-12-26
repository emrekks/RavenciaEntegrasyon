#!/usr/bin/env bash
# .claude/scripts/ready.sh, the one check before a ship: its selection rules, its plan and its runner (ready-rules.test.mjs), its
# options, and a plan on this very checkout. No build, no test run and no database: the plan only reads files.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "ready"
script="$repository_root/.claude/scripts/ready.sh"

if output="$(node --test "$tests_dir/ready-rules.test.mjs" 2>&1)"; then pass "the selection rules, the plan and the runner"; else fail "ready-rules.test.mjs"; printf '%s\n' "$output" | tail -n 60; fi

status=0; output="$(bash "$script" --nonsense 2>&1)" || status=$?
assert_eq 2 "$status" "an unknown option is refused"
status=0; output="$(bash "$script" --plan --as cloud --cores 4 --base HEAD 2>&1)" || status=$?
assert_eq 0 "$status" "--plan ends with 0"
assert_contains "$output" "nothing was run" "--plan says that nothing was run"
finish "ready"
