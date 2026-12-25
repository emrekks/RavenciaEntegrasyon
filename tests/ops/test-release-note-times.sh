#!/usr/bin/env bash
# deploy/scripts/release-note-times.sh: the server's record of when each release note was added, which the "Sürüm Notları"
# window shows. Runs a copy of the script in a throwaway folder; no git, no node, as on the server.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
notes="$work/src/MarketplaceHub.Web/release-notes"
record="$notes/.times.json"
mkdir -p -- "$work/deploy/scripts" "$notes"
cp -- "$repository_root/deploy/scripts/release-note-times.sh" "$work/deploy/scripts/"

# run <Istanbul time> : a deploy at that time.
run() { RAVENCIA_NOW_EPOCH="$(date -u -d "$1 +0300" +%s)" bash "$work/deploy/scripts/release-note-times.sh" 2>&1; }
recorded() { sed -n "s/^ *\"$1\": \"\(.*\)\",\{0,1\}$/\1/p" "$record"; }

echo "release note times"
echo a > "$notes/2026-12-25-eski.md"
echo readme > "$notes/README.md"
run "2026-12-25 12:00" >/dev/null
assert_eq "$(printf '{\n  "2026-12-25-eski": ""\n}')" "$(cat "$record")" "the first run records the notes that are there without a time"

echo b > "$notes/2026-12-25-yeni.md"
output="$(run "2026-12-25 15:26")"
assert_eq "15:26" "$(recorded 2026-12-25-yeni)" "a new note gets the time of the deploy, on Istanbul's clock"
assert_eq "" "$(recorded 2026-12-25-eski)" "a note from before the record stays without a time"
assert_contains "$output" "1 new, 2 recorded" "and the log says so in one line"

echo c > "$notes/2026-12-25-gec.md"
run "2026-12-26 00:05" >/dev/null
assert_eq "26.12 00:05" "$(recorded 2026-12-25-gec)" "a note added on another day than its name's carries the day"
assert_eq "15:26" "$(recorded 2026-12-25-yeni)" "a recorded time is never changed"

rm -- "$notes/2026-12-25-yeni.md"
run "2026-12-26 09:00" >/dev/null
echo b > "$notes/2026-12-25-yeni.md"
run "2026-12-27 09:00" >/dev/null
assert_eq "15:26" "$(recorded 2026-12-25-yeni)" "a note taken out and put back keeps its first time"

echo "not json" > "$record"
run "2026-12-27 10:00" >/dev/null
assert_eq "" "$(recorded 2026-12-25-yeni)" "an unreadable record starts over without made-up times"
finish "test-release-note-times"
