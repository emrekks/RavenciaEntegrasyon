#!/usr/bin/env bash
# The Ship workflow's queue (.github/ship/queue.sh) against a fake GitHub (ship-actions-gh-stub.sh): every request is served,
# one at a time, oldest first, which GitHub's own concurrency group would not do (it drops the older pending run). Two runs
# never hold the lock together: not with a runner clock that is behind, not with a ticket that arrives late with an older
# time, not when two runs announce themselves at the same moment. Stale tickets (an ended run, an older attempt, a deleted
# run) are removed; a run that cannot be read is never skipped; a lost POST answer is checked against the ref. A local ship
# (ship.sh's fallback) takes the same queue with a heartbeat: alive while it beats, stale once it stopped.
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
# A clock that is FAKE_SKEW_MS behind for the ticket times (date +%s%3N); every other date call is the real one. With
# FAKE_CLOCK (a file of epoch seconds) `date +%s` reads that file and `sleep` moves it on at once, so an hour's wait takes
# seconds.
real_date="$(command -v date)"
cat > "$work/bin/date" <<EOF
#!/usr/bin/env bash
if [[ -n "\${FAKE_CLOCK:-}" && " \$* " == *" +%s "* ]]; then cat "\$FAKE_CLOCK"; exit; fi
if [[ " \$* " == *" +%s%3N "* ]]; then echo \$((\$("$real_date" -u +%s%3N) - \${FAKE_SKEW_MS:-0})); else exec "$real_date" "\$@"; fi
EOF
real_sleep="$(command -v sleep)"
cat > "$work/bin/sleep" <<EOF
#!/usr/bin/env bash
[[ -n "\${FAKE_CLOCK:-}" ]] || exec "$real_sleep" "\$@"
echo \$((\$(cat "\$FAKE_CLOCK") + \$1)) > "\$FAKE_CLOCK"
# FAKE_EVENT (a script, run once) happens when the clock passes FAKE_EVENT_AT.
if [[ -n "\${FAKE_EVENT:-}" && -f "\$FAKE_EVENT" ]] && ((\$(cat "\$FAKE_CLOCK") >= FAKE_EVENT_AT)); then
  mv "\$FAKE_EVENT" "\$FAKE_EVENT.done"; bash "\$FAKE_EVENT.done"
fi
EOF
chmod +x "$work/bin/date" "$work/bin/sleep"
export PATH="$work/bin:$PATH" GH_REPO=owner/repo SHIP_QUEUE_POLL_SECONDS=0.2 SHIP_QUEUE_CONFIRM_SECONDS=0.3 SHIP_API_RETRY_SECONDS=0
queue="$repository_root/.github/ship/queue.sh"
main="0123456789abcdef0123456789abcdef01234567"

fresh() { export FAKE_GH_STATE="$work/state-$1"; mkdir -p "$FAKE_GH_STATE/runs"; }
run() { printf '%s\n' "$2" > "$FAKE_GH_STATE/runs/$1"; }
refs() { (cd "$FAKE_GH_STATE" && find refs -type f 2>/dev/null | sort | tr '\n' ' '); }
q() { local id="$1"; shift; GITHUB_RUN_ID="$id" GITHUB_RUN_ATTEMPT=1 SHIP_TICKET_FILE="$work/ticket-$id" bash "$queue" "$@"; }

# One ship: takes a ticket, waits for its turn, holds the lock for a second, leaves; its log has "start <id>", "end <id>".
ship() {
  local id="$1" log="$2"
  q "$id" enter "$main" > "$work/out-$id" 2>&1
  q "$id" wait >> "$work/out-$id" 2>&1 || return 1
  echo "start $id" >> "$log"
  sleep 1
  echo "end $id" >> "$log"
  q "$id" leave >> "$work/out-$id" 2>&1
}
order() { awk '{ printf "%s %s ", $1, $2 }' "$1" | sed 's/ $//'; }

# Three requests one right after another: all three ship, never two at a time, oldest first.
fresh three
for id in 101 102 103; do run "$id" "in_progress 1 Ship topic-$id"; done
log="$work/three.log"
# The next one starts once the one before it has its ticket: a fixed pause between them is overtaken on a busy runner.
ticketed() { for _ in $(seq 1 200); do compgen -G "$FAKE_GH_STATE/refs/heads/ship-queue/*-$1-1" >/dev/null && return 0; sleep 0.05; done; }
ship 101 "$log" & ticketed 101
ship 102 "$log" & ticketed 102
ship 103 "$log" &
wait
assert_eq "start 101 end 101 start 102 end 102 start 103 end 103" "$(order "$log")" \
  "three queued ships each held the lock, oldest first, never two at a time"
assert_eq "" "$(refs)" "every ticket and lock ref was given back"
assert_contains "$(cat "$work/out-103")" "waiting for ship lock: Ship topic-101" "the last one said whom it waited for"
assert_not_contains "$(grep -h 'concurrency:' "$repository_root/.github/workflows/ship.yml" | grep -v '^#' || true)" "group" "ship.yml has no concurrency group, which would drop waiting ships"

# The refs point at main's commit, never at the commit being shipped (GITHUB_TOKEN may not make a ref that brings in a
# workflow change): ship.yml gives queue.sh no sha, and queue.sh takes origin/main.
fresh main-sha
run 150 "in_progress 1 Ship topic"
repo="$work/repo"
git init --quiet --initial-branch=main "$repo"
git -C "$repo" -c user.name=t -c user.email=t@example.invalid -c commit.gpgsign=false commit --quiet --allow-empty -m base
git -C "$repo" update-ref refs/remotes/origin/main HEAD
(cd "$repo" && q 150 enter >/dev/null)
assert_eq "$(git -C "$repo" rev-parse HEAD)" "$(cat "$FAKE_GH_STATE"/refs/heads/ship-queue/*)" "a ticket points at origin/main"
assert_eq "queue.sh enter" "$(grep -oE 'queue\.sh enter.*' "$repository_root/.github/workflows/ship.yml")" \
  "the workflow passes no shipped commit to the queue"
q 150 leave >/dev/null

# A runner whose clock is a minute behind does not jump the queue: its ticket comes after the newest one already there.
fresh skew
run 201 "in_progress 1 Ship first"
run 202 "in_progress 1 Ship behind"
log="$work/skew.log"
ship 201 "$log" & sleep 0.1
FAKE_SKEW_MS=60000 ship 202 "$log" &
wait
assert_eq "start 201 end 201 start 202 end 202" "$(order "$log")" "a ticket from a clock that is behind still waits its turn"

# A ticket that arrives late with an older time (its POST was retried, its clock was behind) while another run ships: it
# waits for that run's lock ref, so two runs never ship at once.
fresh late
run 301 "in_progress 1 Ship holder"
run 300 "in_progress 1 Ship late"
log="$work/late.log"
ship 301 "$log" &
for _ in $(seq 1 50); do [[ -s "$log" ]] && break; sleep 0.1; done
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-300-1"
printf '1000000000000-300-1 %s\n' "$main" > "$work/ticket-300"
( q 300 wait > "$work/out-300" 2>&1 && { echo "start 300" >> "$log"; echo "end 300" >> "$log"; q 300 leave >/dev/null; } ) &
wait
assert_eq "start 301 end 301 start 300 end 300" "$(order "$log")" "a late ticket with an older time waits for the ship that holds the lock"
assert_contains "$(cat "$work/out-300")" "waiting for ship lock: Ship holder" "and says whom it waits for"

# Two runs announce themselves at the same moment. The older one waits until the newer has stepped back or ended.
fresh together-older
run 401 "in_progress 1 Ship older"
run 402 "in_progress 1 Ship newer"
q 401 enter "$main" >/dev/null
printf 'refs/heads/ship-lock/9999999999998-402-1 %s\n' "$main" > "$FAKE_GH_STATE/on-lock-post"
( sleep 1.5; rm -f "$FAKE_GH_STATE/refs/heads/ship-lock/9999999999998-402-1" ) &
out="$(q 401 wait 2>&1)"
wait
assert_contains "$out" "a newer ship announced itself at the same time; waiting until it steps back or ends" "the older of two announcing runs waits"
assert_contains "$out" "ship lock: held by this run" "and holds the lock once the newer one's lock ref is gone"
q 401 leave >/dev/null
# The newer one steps back: its lock ref goes, and it waits for the older ticket.
fresh together-newer
run 501 "in_progress 1 Ship newer"
run 500 "in_progress 1 Ship older"
q 501 enter "$main" >/dev/null
own="$(cut -d' ' -f1 "$work/ticket-501")"
printf 'refs/heads/ship-queue/1000000000000-500-1 %s\nrefs/heads/ship-lock/1000000000000-500-1 %s\n' "$main" "$main" > "$FAKE_GH_STATE/on-lock-post"
( sleep 1.5; rm -f "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-500-1" "$FAKE_GH_STATE/refs/heads/ship-lock/1000000000000-500-1" ) &
out="$(q 501 wait 2>&1)"
wait
assert_contains "$out" "an older ship announced itself at the same time; waiting" "the newer of two announcing runs steps back"
assert_contains "$(cat "$FAKE_GH_STATE/calls.log")" "DELETE repos/owner/repo/git/refs/heads/ship-lock/$own" "it takes its lock ref back"
assert_contains "$out" "ship lock: held by this run" "and ships after the older one"
q 501 leave >/dev/null

# A POST whose answer was lost: the ref was made, so the ticket and the lock count.
fresh lost
run 601 "in_progress 1 Ship lost"
echo 1 > "$FAKE_GH_STATE/post-lost"
out="$(q 601 enter "$main" 2>&1)"
assert_contains "$out" "ship ticket: " "a ticket whose POST answer was lost is taken"
assert_eq 1 "$(grep -c '^GET repos/owner/repo/git/ref/heads/ship-queue/' "$FAKE_GH_STATE/calls.log")" "after checking the ref itself"
echo 1 > "$FAKE_GH_STATE/post-lost"
out="$(q 601 wait 2>&1)"
assert_contains "$out" "ship lock: held by this run" "a lock ref whose POST answer was lost is held"
q 601 leave >/dev/null
assert_eq "" "$(refs)" "and both are given back"

# A ticket of a run that ended without leaving (cancelled, killed) is stale: removed, and the next ship goes on.
fresh stale
run 700 "completed 1 Ship old"
run 701 "in_progress 1 Ship new"
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue" "$FAKE_GH_STATE/refs/heads/ship-lock"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-700-1"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-lock/1000000000000-700-1"
ship 701 "$work/stale.log"
assert_contains "$(cat "$work/out-701")" "removing stale ship-queue ref: 1000000000000-700-1" "an ended run's ticket is removed"
assert_contains "$(cat "$work/out-701")" "removing stale ship-lock ref: 1000000000000-700-1" "and its lock ref"
assert_contains "$(cat "$work/stale.log")" "start 701" "the ship behind it went on"

# A run that was rerun: its first attempt's ticket is stale while the run runs again.
fresh rerun
run 800 "in_progress 2 Ship again"
run 801 "in_progress 1 Ship next"
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-800-1"
ship 801 "$work/rerun.log"
assert_contains "$(cat "$work/out-801")" "removing stale ship-queue ref: 1000000000000-800-1" "a ticket of an earlier attempt is removed"

# A deleted run (404) is gone too.
fresh gone
run 901 "in_progress 1 Ship next"
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-900-1"
ship 901 "$work/gone.log"
assert_contains "$(cat "$work/gone.log")" "start 901" "a ticket whose run no longer exists does not block"

# A run whose state cannot be read counts as alive: its ticket stays and the ship behind it waits. A wait of 0 seconds looks
# at the queue once (always, before the deadline can end it) and gives up on the next pass: no clock race.
fresh unknown
run 1000 "error"
run 1001 "in_progress 1 Ship next"
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-1000-1"
q 1001 enter "$main" >/dev/null
status=0
out="$(SHIP_QUEUE_MAX_WAIT_SECONDS=0 q 1001 wait 2>&1)" || status=$?
assert_eq 1 "$status" "a ship behind an unreadable run does not take the lock"
assert_contains "$out" "waiting for ship lock: run 1000 2001-09-09T01:46:40Z" "it says whom it waits for before it gives up"
assert_contains "$out" "not pushed: waited 0 min for the ship lock; ship again" "it says it gave up waiting"
assert_contains "$(refs)" "1000000000000-1000-1" "the unreadable run's ticket is kept"
q 1001 leave >/dev/null

# The run's time budget: a deadline that has passed ends the wait with a "not pushed" line, not the job's time limit (after the
# one look at the queue every wait takes).
fresh deadline
run 1100 "in_progress 1 Ship first"
run 1101 "in_progress 1 Ship next"
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-1100-1"
q 1101 enter "$main" >/dev/null
status=0
out="$(SHIP_QUEUE_DEADLINE="$(date +%s)" q 1101 wait 2>&1)" || status=$?
assert_eq 1 "$status" "the wait ends at the run's deadline"
assert_contains "$out" "waiting for ship lock: Ship first 2001-09-09T01:46:40Z" "after one look at the queue"
assert_contains "$out" "not pushed: waited 0 min for the ship lock; ship again" "with a clear line"
q 1101 leave >/dev/null

# A ticket someone removed is taken again at the same place.
fresh lost-ticket
run 1201 "in_progress 1 Ship next"
q 1201 enter "$main" >/dev/null
rm -f "$FAKE_GH_STATE"/refs/heads/ship-queue/*
out="$(q 1201 wait 2>&1)"
assert_contains "$out" "ship ticket taken again: " "a lost ticket is taken again"
assert_contains "$out" "ship lock: held by this run" "and the ship goes on"
out="$(q 1201 leave 2>&1)"
assert_eq "ship lock: released" "$out" "leave gives the ticket back"
assert_eq "" "$(q 1201 leave 2>&1)" "leave without a ticket does nothing"

# GitHub refuses the ticket: the step fails.
fresh refused
touch "$FAKE_GH_STATE/refuse-refs"
status=0
out="$(q 1300 enter "$main" 2>&1)" || status=$?
assert_eq 1 "$status" "a refused ticket fails the step"
assert_contains "$out" "not pushed: the ship ticket could not be taken (GitHub API)" "and says so"

# A local ship (ship.sh's fallback, SHIP_QUEUE_LOCAL=1) takes the same queue: a ticket with run id 0 whose first heartbeat ref
# comes before it; leave gives back the ticket and every heartbeat.
fresh local-enter
lq() { SHIP_QUEUE_LOCAL=1 SHIP_TICKET_FILE="$work/ticket-local" bash "$queue" "$@"; }
out="$(lq enter "$main" 2>&1)"
local_ticket="$(cut -d' ' -f1 "$work/ticket-local")"
if [[ "$local_ticket" =~ ^[0-9]{13}-0-[0-9]+$ ]]; then pass "a local ticket carries run id 0"; else fail "a local ticket carries run id 0 (got '$local_ticket')"; fi
assert_contains "$(refs)" "refs/heads/ship-beat/$local_ticket/" "it has a heartbeat ref"
assert_contains "$(grep 'POST' "$FAKE_GH_STATE/calls.log" | head -1)" "ref=refs/heads/ship-beat/$local_ticket/" "made before the ticket"
out="$(lq wait 2>&1)"
assert_contains "$out" "ship lock: held by this run" "a local ship holds the lock like a run"
lq leave >/dev/null
assert_eq "" "$(refs)" "leave gives back its ticket, lock and heartbeats"

# A run behind a local ship whose heartbeat is fresh waits for it ("local ship"); one whose heartbeat stopped ten minutes
# ago is stale: its ticket, lock ref and heartbeats are removed and the run goes on.
fresh local-alive
run 1401 "in_progress 1 Ship next"
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue" "$FAKE_GH_STATE/refs/heads/ship-beat/1000000000000-0-77"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-0-77"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-beat/1000000000000-0-77/$(date -u +%s)"
q 1401 enter "$main" >/dev/null
status=0
out="$(SHIP_QUEUE_MAX_WAIT_SECONDS=0 q 1401 wait 2>&1)" || status=$?
assert_eq 1 "$status" "a run behind a local ship with a fresh heartbeat does not take the lock"
assert_contains "$out" "waiting for ship lock: local ship 2001-09-09T01:46:40Z" "it says it waits for a local ship"
assert_contains "$(refs)" "refs/heads/ship-queue/1000000000000-0-77" "the local ticket is kept"
q 1401 leave >/dev/null

fresh local-stale
run 1501 "in_progress 1 Ship next"
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue" "$FAKE_GH_STATE/refs/heads/ship-lock" "$FAKE_GH_STATE/refs/heads/ship-beat/1000000000000-0-78"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-0-78"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-lock/1000000000000-0-78"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-beat/1000000000000-0-78/$(( $(date -u +%s) - 601 ))"
ship 1501 "$work/local-stale.log"
assert_contains "$(cat "$work/out-1501")" "removing stale ship-queue ref: 1000000000000-0-78" "a local ticket whose heartbeat stopped is removed"
assert_contains "$(cat "$work/out-1501")" "removing stale ship-lock ref: 1000000000000-0-78" "and its lock ref"
assert_contains "$(cat "$work/local-stale.log")" "start 1501" "the ship behind it went on"
assert_eq "" "$(refs)" "its heartbeats went too"

# A local ticket without any heartbeat is stale.
fresh local-none
run 1601 "in_progress 1 Ship next"
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-0-79"
ship 1601 "$work/local-none.log"
assert_contains "$(cat "$work/out-1601")" "removing stale ship-queue ref: 1000000000000-0-79" "a local ticket without a heartbeat is stale"

# A waiting ship reads the state of the first live ticket ahead only: not of the tickets behind that one, nor of newer ones
# (one API read per ticket and pass, for every waiting ship, otherwise).
fresh reads
for id in 1701 1702 1703 1704; do run "$id" "in_progress 1 Ship topic-$id"; done
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000000-1701-1"
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-queue/1000000000001-1702-1"
q 1703 enter "$main" >/dev/null
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-queue/9999999999999-1704-1"
runs_read() { grep -oE 'actions/runs/[0-9]+' "$FAKE_GH_STATE/calls.log" | sort -u | tr '\n' ' ' || true; }
out="$(SHIP_QUEUE_MAX_WAIT_SECONDS=0 q 1703 wait 2>&1)" || true
assert_contains "$out" "waiting for ship lock: Ship topic-1701" "a ship behind two others waits for the oldest"
assert_eq "actions/runs/1701 " "$(runs_read)" "and reads only that one's state"
rm -f "$FAKE_GH_STATE"/refs/heads/ship-queue/100000000000* "$FAKE_GH_STATE/calls.log"
out="$(q 1703 wait 2>&1)"
assert_contains "$out" "ship lock: held by this run" "with only a newer ticket behind it, it takes the lock"
assert_eq "" "$(runs_read)" "without reading the newer one's state"
q 1703 leave >/dev/null

# How often ships that wait together ask GitHub, at the default intervals: the calls of one hour while every ship's own Validate
# still runs (the most they ask). Every run of the repository shares one hourly limit, so the intervals must not shrink unseen.
fresh hour
sha="89abcdef0123456789abcdef0123456789abcdef"
hour_calls() { # hour_calls <name> <command...>: runs it with the default intervals on a clock of its own, prints its call count
  local name="$1"
  shift
  rm -f "$FAKE_GH_STATE/calls.log"
  date +%s > "$work/clock-$name"
  FAKE_CLOCK="$work/clock-$name" env -u SHIP_QUEUE_POLL_SECONDS -u SHIP_QUEUE_CONFIRM_SECONDS "$@" > "$work/out-$name" 2>&1 || true
  wc -l < "$FAKE_GH_STATE/calls.log"
}
mkdir -p "$FAKE_GH_STATE/answers" "$FAKE_GH_STATE/refs/heads/ship-lock"
for n in 1 2 3; do
  run "180$n" "in_progress 1 Ship t$n"
  run "189$n" "in_progress 1 Validate"
  printf '{"workflow_runs":[{"id":189%s,"name":"Validate"}]}\n' "$n" \
    > "$FAKE_GH_STATE/answers/GET_actions_runs_branch_codex_t${n}_head_sha_${sha}_per_page_10.1"
  q "180$n" enter "$main" >/dev/null
done
tickets=("$FAKE_GH_STATE"/refs/heads/ship-queue/*)
tickets=("${tickets[@]##*/}")
echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-lock/${tickets[0]}"
# Every second look at the train's Validate reads its jobs instead of the run: no more calls than before.
echo '{"jobs":[{"id":1,"run_id":1891,"name":"plan","status":"in_progress","conclusion":null,"run_attempt":1}]}' \
  > "$FAKE_GH_STATE/answers/GET_actions_runs_1891_jobs_per_page_100.1"
train="$repository_root/.github/ship/train.sh"
waiter() {
  hour_calls "wait-$1" env GITHUB_RUN_ID="180$1" GITHUB_RUN_ATTEMPT=1 SHIP_TICKET_FILE="$work/ticket-180$1" \
    SHIP_QUEUE_MAX_WAIT_SECONDS=3600 bash "$train" wait "$sha" "codex/t$1"
}
second="$(waiter 2)"
third="$(waiter 3)"
assert_contains "$(cat "$work/out-wait-3")" "not pushed: waited 60 min for the ship lock" "a ship waited an hour behind two others"
# The first one holds the lock and watches its train's Validate with the other two on board (134 looks: every 30 s, every 10 s from 3.5 to 7 minutes).
cat > "$work/hold.sh" <<EOF
source "$train"
ship_sha=$sha ship_branch=codex/t1 own_ticket=${tickets[0]} train_vid=1891
m_ticket=(${tickets[1]} ${tickets[2]}) m_sha=($sha $sha) m_branch=(codex/t2 codex/t3) included=(0 1)
SHIP_VALIDATE_FIND_TRIES=0 SHIP_VALIDATE_WAIT_TRIES=134 watch_train $sha codex/train-x
EOF
holder="$(hour_calls hold env SHIP_TICKET_FILE="$work/ticket-1801" bash "$work/hold.sh")"
assert_contains "$(cat "$work/out-hold")" "validate result unknown" "the ship that holds the lock watched its train for an hour"
echo "  GitHub calls in an hour: a waiting ship $second, another $third, the one that holds the lock $holder"
if ((second <= 140 && third <= 140)); then pass "a waiting ship asks GitHub at most 140 times an hour"; else fail "a waiting ship asks GitHub at most 140 times an hour ($second, $third)"; fi
total=$((second + third + holder))
if ((total <= 500)); then pass "three ships together ask at most 500 times an hour"; else fail "three ships together ask at most 500 times an hour ($total)"; fi

# Ten together: the calls of an hour must stay under the 1,000 the workflow's token has for the whole repository.
for n in 4 5 6 7 8 9 10; do
  run "180$n" "in_progress 1 Ship t$n"
  run "189$n" "in_progress 1 Validate"
  printf '{"workflow_runs":[{"id":189%s,"name":"Validate"}]}\n' "$n" \
    > "$FAKE_GH_STATE/answers/GET_actions_runs_branch_codex_t${n}_head_sha_${sha}_per_page_10.1"
  q "180$n" enter "$main" >/dev/null
done
tickets=("$FAKE_GH_STATE"/refs/heads/ship-queue/*)
tickets=("${tickets[@]##*/}")
total=0 each=""
for n in 2 3 4 5 6 7 8 9 10; do
  calls="$(waiter "$n")"
  each+=" $calls"
  total=$((total + calls))
done
assert_contains "$(cat "$work/out-wait-10")" "not pushed: waited 60 min for the ship lock" "the last of ten waits no longer than its deadline"
cat > "$work/hold.sh" <<EOF
source "$train"
ship_sha=$sha ship_branch=codex/t1 own_ticket=${tickets[0]} train_vid=1891
m_ticket=(${tickets[*]:1}) included=(0 1 2 3 4 5 6 7 8)
for n in 2 3 4 5 6 7 8 9 10; do m_sha+=($sha) m_branch+=("codex/t\$n"); done
SHIP_VALIDATE_FIND_TRIES=0 SHIP_VALIDATE_WAIT_TRIES=134 watch_train $sha codex/train-x
EOF
for n in "${!tickets[@]}"; do
  mkdir -p "$FAKE_GH_STATE/refs/heads/ship-train/${tickets[$n]}/want/$sha"
  echo "$main" > "$FAKE_GH_STATE/refs/heads/ship-train/${tickets[$n]}/want/$sha/t$((n + 1))"
done
holder="$(hour_calls hold env SHIP_TICKET_FILE="$work/ticket-1801" bash "$work/hold.sh")"
assert_contains "$(cat "$work/out-hold")" "validate result unknown" "the ship that holds the lock watched a train of ten for an hour"
echo "  GitHub calls in an hour, ten ships: waiting$each, the one that holds the lock $holder, together $((total + holder))"
if ((total + holder < 1000)); then pass "ten ships together ask less than 1000 times an hour"; else fail "ten ships together ask less than 1000 times an hour ($((total + holder)))"; fi
# The same after that train was red early, while the branch Validates of all ten still run.
sed -i 's/^SHIP_VALIDATE_FIND_TRIES=0 .*/SHIP_VALIDATE_WAIT_TRIES=120 bisect/' "$work/hold.sh"
holder="$(hour_calls bisect env SHIP_TICKET_FILE="$work/ticket-1801" bash "$work/hold.sh")"
echo "  GitHub calls in an hour of looking for the guilty one of ten: $holder"
if ((holder > 100 && total + holder < 1000)); then pass "nor does looking for the guilty one of a red train"; else fail "nor does looking for the guilty one of a red train ($holder, $((total + holder)))"; fi

# How late a ship far back hears that the queue moved, on the same clock: ten ships, the first one pushes main 125 s after the others
# began to wait and gives its ticket and lock back. The eighth ship (seven tickets ahead) was in the train, or it was not and every
# ship ahead of it left. One interval (120 s) is the limit, as for a ship with one ticket ahead.
git init --quiet --bare --initial-branch=main "$work/late.git"
git clone --quiet "$work/late.git" "$work/late" 2>/dev/null
(cd "$work/late" && git -c user.name=ops-test -c user.email=ops-test@example.invalid commit --quiet --allow-empty -m "Ship train: codex/t1 codex/t8" \
  && git push --quiet origin HEAD:main)
train_commit="$(git -C "$work/late" rev-parse HEAD)"
eighth="${tickets[7]}"
late() { # late <name> <event> <seconds to wait>: the eighth ship waits; prints the seconds from the event to its end.
  # Its commit is late_sha when set; the exit status goes to rc-late-<name>, the step outputs to kv-late-<name>.
  local start status=0 clock="$work/clock-late-$1"
  cp -R "$FAKE_GH_STATE" "$work/state-late-$1"
  printf '%s\n' "cd '$work/state-late-$1/refs/heads'" "$2" > "$work/event-$1"
  start="$(date +%s)"
  echo "$start" > "$clock"
  (cd "$work/late" && FAKE_GH_STATE="$work/state-late-$1" FAKE_CLOCK="$clock" FAKE_EVENT="$work/event-$1" FAKE_EVENT_AT=$((start + 125)) \
    env -u SHIP_QUEUE_POLL_SECONDS -u SHIP_QUEUE_CONFIRM_SECONDS GITHUB_RUN_ID=1808 GITHUB_RUN_ATTEMPT=1 SHIP_TICKET_FILE="$work/ticket-1808" \
    SHIP_QUEUE_MAX_WAIT_SECONDS="$3" SHIP_TRAIN_MAX=0 SHIP_VALIDATE_WAIT_TRIES=1 GITHUB_OUTPUT="$work/kv-late-$1" \
    bash "$train" wait "${late_sha:-$sha}" codex/t8 > "$work/out-late-$1" 2>&1) || status=$?
  echo "$status" > "$work/rc-late-$1"
  echo $(($(cat "$clock") - start - 125))
}
gone="rm ship-lock/* 'ship-queue/${tickets[0]}'"
pushed="mkdir -p 'ship-train/$eighth/pushed'; echo $main > 'ship-train/$eighth/pushed/$train_commit'"
took="$(late member "$pushed; $gone" 3600)"
assert_contains "$(cat "$work/out-late-member")" "pushed (train: codex/t1 codex/t8)" "a ship far back that a train took along hears it"
if ((took <= 120)); then pass "within one interval ($took s)"; else fail "within one interval ($took s)"; fi
ahead_gone="$(printf "rm 'ship-queue/%s'; " "${tickets[@]:0:7}")"
took="$(late behind "rm ship-lock/*; $ahead_gone" 3600)"
assert_contains "$(cat "$work/out-late-behind")" "ship lock: held by this run" "a ship far back takes the lock once every ship ahead left"
# The interval and the second look before the lock.
if ((took <= 120 + 15)); then pass "within one interval and the second look ($took s)"; else fail "within one interval and the second look ($took s)"; fi
# Its wait ends right after the train reached main: it says so instead of asking to ship again.
late over "$pushed; $gone" 130 > /dev/null
assert_contains "$(cat "$work/out-late-over")" "pushed (train: codex/t1 codex/t8)" "a ship whose wait ended just after its train reached main says it is on main"
assert_not_contains "$(cat "$work/out-late-over")" "not pushed" "and is not told to ship again"

# The train took the ship to main but could not write its mark (no pushed/<sha>): main itself tells. new_member makes the ship's own
# commit, $late_sha, and the train commit that carries it, $on_main_now; the event moves main there.
new_member() {
  late_sha="$(cd "$work/late" && git fetch --quiet origin && git -c user.name=ops-test -c user.email=ops-test@example.invalid \
    commit-tree "origin/main^{tree}" -p origin/main -m "change $1")"
  on_main_now="$(cd "$work/late" && git -c user.name=ops-test -c user.email=ops-test@example.invalid \
    commit-tree "origin/main^{tree}" -p origin/main -p "$late_sha" -m "Ship train: codex/t1 codex/t8")"
  # The ship's own clone has not seen it: it has to fetch.
  main_moves="git -C '$work/late' push --quiet origin $on_main_now:refs/heads/main; git -C '$work/late' update-ref refs/remotes/origin/main $late_sha^"
}
late_main() { git --git-dir="$work/late.git" rev-parse main; }
new_member unmarked-over
late unmarked-over "$main_moves; $gone" 130 > /dev/null
assert_eq "0 mode=carried sha=$late_sha" "$(cat "$work/rc-late-unmarked-over") $(paste -sd' ' "$work/kv-late-unmarked-over")" \
  "a ship whose wait ends before its turn finds its commit on main without a mark"
assert_contains "$(cat "$work/out-late-unmarked-over")" "pushed (main already carries $late_sha)" "and says so"
assert_not_contains "$(cat "$work/out-late-unmarked-over")" "not pushed" "it is not told to ship again"
new_member unmarked-turn
late unmarked-turn "$main_moves; rm ship-lock/*; $ahead_gone" 3600 > /dev/null
assert_eq "0 mode=carried sha=$late_sha" "$(cat "$work/rc-late-unmarked-turn") $(paste -sd' ' "$work/kv-late-unmarked-turn")" \
  "a ship without a mark whose turn comes finds its commit on main"
assert_contains "$(cat "$work/out-late-unmarked-turn")" "ship lock: held by this run" "(it held the lock)"
assert_eq "$on_main_now" "$(late_main)" "and nothing is pushed a second time"
# Main cannot be read: nothing is claimed on a doubt.
new_member unread
late unread "$main_moves; mv '$work/late.git' '$work/late.away'; $gone" 130 > /dev/null
mv "$work/late.away" "$work/late.git"
assert_eq 1 "$(cat "$work/rc-late-unread")" "a wait that ends while main cannot be read stops as before"
assert_contains "$(cat "$work/out-late-unread")" "not pushed: waited" "and says that it waited"

finish "ship actions queue"
