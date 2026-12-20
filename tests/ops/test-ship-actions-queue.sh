#!/usr/bin/env bash
# The Ship workflow's queue (.github/ship/queue.sh) against a fake GitHub (ship-actions-gh-stub.sh): every request is served,
# one at a time, oldest first, which GitHub's own concurrency group would not do (it drops the older pending run). Stale
# tickets (an ended run, an older attempt, a deleted run) are removed; a run that cannot be read is never skipped.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "ship actions queue"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/bin"
ln -s "$tests_dir/ship-actions-gh-stub.sh" "$work/bin/gh"
export PATH="$work/bin:$PATH" GH_REPO=owner/repo SHIP_QUEUE_POLL_SECONDS=0.2 SHIP_API_RETRY_SECONDS=0
queue="$repository_root/.github/ship/queue.sh"
sha="0123456789abcdef0123456789abcdef01234567"

fresh() { export FAKE_GH_STATE="$work/state-$1"; mkdir -p "$FAKE_GH_STATE/runs"; }
run() { printf '%s\n' "$2" > "$FAKE_GH_STATE/runs/$1"; }
tickets() { find "$FAKE_GH_STATE/refs" -type f 2>/dev/null | sed 's#.*/##' | sort | tr '\n' ' '; }

# One ship: takes a ticket, waits for its turn, holds the lock for a second, leaves; its log has "start <id> <ms>", "end <id> <ms>".
ship() {
  local id="$1" log="$2"
  GITHUB_RUN_ID="$id" GITHUB_RUN_ATTEMPT=1 SHIP_TICKET_FILE="$work/ticket-$id" bash "$queue" enter "$sha" > "$work/out-$id" 2>&1
  GITHUB_RUN_ID="$id" GITHUB_RUN_ATTEMPT=1 SHIP_TICKET_FILE="$work/ticket-$id" bash "$queue" wait >> "$work/out-$id" 2>&1 || return 1
  echo "start $id $(date +%s%3N)" >> "$log"
  sleep 1
  echo "end $id $(date +%s%3N)" >> "$log"
  GITHUB_RUN_ID="$id" SHIP_TICKET_FILE="$work/ticket-$id" bash "$queue" leave >> "$work/out-$id" 2>&1
}

# Three requests at once (a few milliseconds apart, so their order is known): all three ship, never two at a time, oldest first.
fresh three
for id in 101 102 103; do run "$id" "in_progress 1 Ship topic-$id"; done
log="$work/three.log"
ship 101 "$log" & sleep 0.05
ship 102 "$log" & sleep 0.05
ship 103 "$log" &
wait
assert_eq "101 102 103" "$(awk '$1 == "start" { printf "%s ", $2 }' "$log" | sed 's/ $//')" "three queued ships each held the lock, oldest first"
assert_eq "start 101 end 101 start 102 end 102 start 103 end 103" "$(awk '{ printf "%s %s ", $1, $2 }' "$log" | sed 's/ $//')" \
  "a ship starts only after the one before it ended (never two holding the lock)"
assert_eq "" "$(tickets)" "every ticket was given back"
assert_contains "$(cat "$work/out-103")" "waiting for ship lock: Ship topic-101" "the last one said whom it waited for"
assert_not_contains "$(grep -h 'concurrency:' "$repository_root/.github/workflows/ship.yml" | grep -v '^#' || true)" "group" "ship.yml has no concurrency group, which would drop waiting ships"

# A ticket of a run that ended without leaving (cancelled, killed) is stale: removed, and the next ship goes on.
fresh stale
run 200 "completed 1 Ship old"
run 201 "in_progress 1 Ship new"
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue"
echo "$sha" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-200-1"
ship 201 "$work/stale.log"
assert_contains "$(cat "$work/out-201")" "removing stale ship ticket: 1000000000000-200-1" "an ended run's ticket is removed"
assert_contains "$(cat "$work/stale.log")" "start 201" "the ship behind it went on"

# A run that was rerun: its first attempt's ticket is stale while the run runs again.
fresh rerun
run 300 "in_progress 2 Ship again"
run 301 "in_progress 1 Ship next"
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue"
echo "$sha" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-300-1"
ship 301 "$work/rerun.log"
assert_contains "$(cat "$work/out-301")" "removing stale ship ticket: 1000000000000-300-1" "a ticket of an earlier attempt is removed"

# A deleted run (404) is gone too.
fresh gone
run 401 "in_progress 1 Ship next"
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue"
echo "$sha" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-400-1"
ship 401 "$work/gone.log"
assert_contains "$(cat "$work/gone.log")" "start 401" "a ticket whose run no longer exists does not block"

# A run whose state cannot be read counts as alive: its ticket stays and the ship behind it waits (here up to one second).
fresh unknown
run 500 "error"
run 501 "in_progress 1 Ship next"
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue"
echo "$sha" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-500-1"
status=0
out="$(GITHUB_RUN_ID=501 SHIP_TICKET_FILE="$work/ticket-501" bash "$queue" enter "$sha" 2>&1 \
  && GITHUB_RUN_ID=501 SHIP_TICKET_FILE="$work/ticket-501" SHIP_QUEUE_MAX_WAIT_SECONDS=1 bash "$queue" wait 2>&1)" || status=$?
assert_eq 1 "$status" "a ship behind an unreadable run does not take the lock"
assert_contains "$out" "not pushed: waited 0 min for the ship lock" "it says it gave up waiting"
assert_contains "$(tickets)" "1000000000000-500-1" "the unreadable run's ticket is kept"
GITHUB_RUN_ID=501 SHIP_TICKET_FILE="$work/ticket-501" bash "$queue" leave >/dev/null

# A ticket someone removed is taken again at the same place; leave without a ticket does nothing.
fresh lost
run 601 "in_progress 1 Ship lost"
GITHUB_RUN_ID=601 SHIP_TICKET_FILE="$work/ticket-601" bash "$queue" enter "$sha" >/dev/null
rm -f "$FAKE_GH_STATE"/refs/heads/ship-queue/*
out="$(GITHUB_RUN_ID=601 SHIP_TICKET_FILE="$work/ticket-601" bash "$queue" wait 2>&1)"
assert_contains "$out" "ship ticket taken again" "a lost ticket is taken again"
assert_contains "$out" "ship lock: held by this run" "and the ship goes on"
GITHUB_RUN_ID=601 SHIP_TICKET_FILE="$work/ticket-601" bash "$queue" leave >/dev/null
assert_eq "" "$(tickets)" "leave gives the ticket back"
assert_eq "" "$(SHIP_TICKET_FILE="$work/none" bash "$queue" leave 2>&1)" "leave without a ticket does nothing"

# A ticket that cannot be taken stops the ship before anything is pushed.
fresh refused
mkdir -p "$work/bin-refused"
printf '#!/usr/bin/env bash\necho "gh: Server Error (HTTP 500)" >&2\nexit 1\n' > "$work/bin-refused/gh"
chmod +x "$work/bin-refused/gh"
status=0
out="$(PATH="$work/bin-refused:$PATH" GITHUB_RUN_ID=701 SHIP_TICKET_FILE="$work/ticket-701" bash "$queue" enter "$sha" 2>&1)" || status=$?
assert_eq 1 "$status" "a refused ticket fails the step"
assert_contains "$out" "not pushed: the ship ticket could not be taken" "and says so"

finish "ship actions queue"
