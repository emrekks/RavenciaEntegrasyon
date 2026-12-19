#!/usr/bin/env bash
# .claude/skills/ship/ship.sh fast_check: before every push (validate) the web's npm run check:fast runs; when it fails the
# reason is printed and nothing is pushed, when it passes the push goes ahead, and a checkout without the web's packages
# skips it with a line that says so. The functions are cut out of the script and run in a throwaway repository with a
# stand-in check-fast.mjs, git push and gh: nothing reaches GitHub.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
ship="$repository_root/.claude/skills/ship/ship.sh"
echo "ship fast check"

definition="$(sed -n '/^fast_check() {/,/^}/p; /^validate() {/,/^}/p' "$ship")"
[[ "$definition" == *"fast_check() {"* && "$definition" == *"validate() {"* ]] || { echo "fast_check or validate not found in ship.sh" >&2; exit 1; }
eval "$definition"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export GIT_CONFIG_NOSYSTEM=1
repo="$work/repo"
git init --quiet --initial-branch=main "$repo"
cd "$repo"
mkdir -p src/MarketplaceHub.Web/scripts src/MarketplaceHub.Web/node_modules
# A stand-in check:fast that fails while $repo/fail exists.
cat > src/MarketplaceHub.Web/scripts/check-fast.mjs <<'JS'
import { existsSync } from 'node:fs'
if (existsSync('../../fail')) { console.error('FAIL check:size: src/a.test.tsx line 3 is 260 characters'); process.exit(1) }
console.log('check:fast: 7 checks passed')
JS

# shellcheck disable=SC2034 # read by validate, defined by the eval above
full="0123456789abcdef0123456789abcdef01234567" branch="codex/topic"
# git push is recorded; every other git command is the real one.
# shellcheck disable=SC2317,SC2329 # called by the functions defined above
git() { if [[ "$1" == push ]]; then printf '%s\n' "$*" >> "$work/pushes"; return 0; fi; command git "$@"; }
# gh answers at once: the run is found and has passed.
# shellcheck disable=SC2317,SC2329
gh() { case "$*" in *"/runs/"*) echo success ;; *) echo 4242 ;; esac; }
pushes() { if [[ -f "$work/pushes" ]]; then wc -l < "$work/pushes" | tr -d ' '; else echo 0; fi; }
run_validate() { code=0; validate > "$work/out" 2>&1 || code=$?; out="$(cat "$work/out")"; }

touch fail
run_validate
assert_eq "1" "$code" "a failing check:fast stops the ship"
assert_eq "0" "$(pushes)" "nothing is pushed"
assert_contains "$out" "FAIL check:size" "the check's own output is shown"
assert_contains "$out" "not pushed: check:fast failed" "the reason is printed"

rm fail
run_validate
assert_eq "0" "$code" "a passing check:fast lets the push and the Validate wait go ahead"
assert_eq "1" "$(pushes)" "the branch is pushed once"
assert_contains "$(cat "$work/pushes")" "push -q origin $full:refs/heads/$branch" "to the codex branch"
assert_contains "$out" "check:fast: 7 checks passed" "the check ran first"

rm -rf src/MarketplaceHub.Web/node_modules "$work/pushes"
touch fail
run_validate
assert_eq "0" "$code" "without the web's packages the check is skipped"
assert_contains "$out" "check:fast skipped: no node_modules" "and the line says so"
assert_eq "1" "$(pushes)" "the push goes ahead"

echo "the real script"
web="$repository_root/src/MarketplaceHub.Web"
assert_contains "$(sed -n '/^validate() {/,/^}/p' "$ship" | sed -n '2p')" "fast_check || return 1" "validate checks before its push"
assert_contains "$(cat "$web/package.json")" '"check:fast": "node scripts/check-fast.mjs"' "check:fast is the web's npm script"
if [[ -f "$web/scripts/check-fast.mjs" ]]; then pass "scripts/check-fast.mjs exists"; else fail "scripts/check-fast.mjs is missing"; fi

finish "test-ship-fast-check"
