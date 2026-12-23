#!/usr/bin/env bash
# .claude/skills/ship/ship.sh is_live reads the three lines of `ravencia-ro images` (edge, api, worker). One image per
# service is the usual case; a service running several copies (an api rollover under way) is one comma-joined field and
# counts as live only when every copy runs the commit. is_live is cut out of the script (the script itself ships).
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "ship is_live"

definition="$(sed -n '/^is_live() {/,/^}/p' "$repository_root/.claude/skills/ship/ship.sh")"
[[ -n "$definition" ]] || { echo "is_live not found in ship.sh" >&2; exit 1; }
eval "$definition"
# The commit and the web-only check: this test has no repository history, so a release of another sha is never web-only.
# shellcheck disable=SC2034 # read by the is_live definition eval'd above
full="aaaaaaaaaaaabbbbbbbbbbbbbbbbbbbbbbbbbbbb"
# shellcheck disable=SC2317,SC2329 # called by is_live
web_only_change() { return 1; }
# shellcheck disable=SC2317,SC2329 # called by is_live
git() { return 1; }

app="marketplacehub-app:manual"
edge="marketplacehub-edge:manual"
new="aaaaaaaaaaaa"
old="cccccccccccc"
live() { if is_live "$1" >/dev/null; then echo yes; else echo no; fi; }

assert_eq yes "$(live "$edge-$new $app-$new $app-$new")" "one copy each, all on the commit: live"
assert_eq no "$(live "$edge-$old $app-$new $app-$new")" "the edge still on the old release: not live"
assert_eq no "$(live "$edge-$new $app-$old $app-$new")" "the api still on the old release: not live"
assert_eq no "$(live "$edge-$new $app-$new $app-$old")" "the worker still on the old release: not live"
assert_eq no "$(live "")" "no output: not live"
assert_eq no "$(live "$app-$new $app-$new")" "a missing edge line: not live"
assert_eq yes "$(live "$edge-$new $app-$new,$app-$new $app-$new")" "two api copies, both on the commit: live"
assert_eq no "$(live "$edge-$new $app-$old,$app-$new $app-$new")" "two api copies, the old one still running: not live"
assert_eq no "$(live "$edge-$new $app-$old,$app-$old $app-$old")" "two old api copies with an old worker: not a web-only release either"
assert_eq yes "$(live "$edge-$new $app-$new $app-$new,$app-$new")" "two workers, both on the commit: live"
assert_eq no "$(live "$edge-$new $app-$new $app-$new,$app-$old")" "two workers, one still on the old release: not live"

# A web-only release: only caddy runs the commit, api and worker keep one release (the server has two workers).
# shellcheck disable=SC2317,SC2329 # called by is_live
web_only_change() { [[ "$1 $2" == "$old $full" ]]; }
# shellcheck disable=SC2317,SC2329 # called by is_live: rev-parse of the release's tag
git() { [[ "$*" == "rev-parse --verify --quiet $old^{commit}" ]] && echo "$old"; }
assert_eq yes "$(live "$edge-$new $app-$old $app-$old")" "web-only, one worker: live on caddy alone"
assert_eq yes "$(live "$edge-$new $app-$old $app-$old,$app-$old")" "web-only, two workers on the kept release: live on caddy alone"
assert_eq "web-only release: api/worker keep $old" "$(is_live "$edge-$new $app-$old $app-$old,$app-$old")" "and the kept release is named once"
assert_eq no "$(live "$edge-$old $app-$old $app-$old,$app-$old")" "web-only, caddy still old: not live"
assert_eq no "$(live "$edge-$new $app-$old $app-$old,$app-$new")" "web-only, the worker copies differ: not live"
assert_eq no "$(live "$edge-$new $app-$old,$app-$new $app-$old,$app-$old")" "web-only, the api copies differ: not live"
assert_eq no "$(live "$edge-$new $app-$old")" "web-only, no worker line: not live"

finish "ship is_live"
