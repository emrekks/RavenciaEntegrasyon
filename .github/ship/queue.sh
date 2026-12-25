#!/usr/bin/env bash
# The ship lock: one ship at a time moves main, every request is served, oldest first. It is the one queue of both ship paths:
# the Ship workflow (.github/workflows/ship.yml) and the local fallback of ship.sh (.claude/skills/ship/ship.sh, SHIP_LOCAL=1 or
# a refused dispatch) take the same refs, so they never race for main. GitHub's own `concurrency` keeps one pending run per
# group and cancels the older pending one, so it would drop ships; this queue replaces it.
#   queue.sh enter [<sha>]  take a ticket: the branch ref ship-queue/<epoch ms>-<run id>-<run attempt>
#   queue.sh wait           wait for this run's turn, then hold the lock
#   queue.sh beat <pid>     a local ship's heartbeat while process <pid> lives (ship.sh runs it in the background); it ends
#                           when <ticket file>.stop appears and removes a heartbeat it made after that
#   queue.sh held           0 when this ship's lock ref is still there and still its own (ship.sh asks right before a push)
#   queue.sh leave          give the ticket and the lock back (the workflow does it in an always() step, right after the push),
#                           with the ship's train marks (ship-train/<ticket>/*, .github/ship/train.sh)
# A script that sources this file may define queue_wait_hook: wait_turn calls it on every pass before it looks at the queue;
# a status other than 0 ends the wait with that status (train.sh: this ship's Validate turned red, or a train took it along). It is
# called with "now" for a last look when the wait is over, so a ship that is already on main is not told to ship again.
# Every ref points at main's commit (default origin/main), never at the commit being shipped: the refs are made with the
# workflow's GITHUB_TOKEN, which may not create a ref that brings in a change to .github/workflows, and they add no commit
# main does not have. No workflow listens to their names, and they are gone when the ship leaves.
# The order: a ticket's time is the runner's clock, but never older than the newest ticket already in the queue, so a runner
# whose clock is behind does not jump ahead. The lock: a run that finds no live ticket older than its own and no other
# run's lock ref, twice, SHIP_QUEUE_CONFIRM_SECONDS (15) apart, announces itself with the ref ship-lock/<ticket> and lists the
# lock refs again. Alone, it holds the lock. If another run announced too, the newer ticket takes its ref back and waits, the
# older one waits until the other's ref is gone (that run may already be shipping). So two runs never hold the lock at once,
# even when a late ticket with an older time shows up while another run ships.
# A ticket or lock ref whose run has ended (a cancelled or killed run that never left) or was rerun as a newer attempt is
# stale and is removed by the next ship that finds it. A run whose state cannot be read counts as alive: it is never skipped
# on a doubt. The wait ends at SHIP_QUEUE_DEADLINE (epoch seconds; the workflow sets it from the run's start, so a long wait
# ends with a "not pushed" line instead of the job's time limit) or after SHIP_QUEUE_MAX_WAIT_SECONDS, never before one look at
# the queue.
# A local ship (SHIP_QUEUE_LOCAL=1) has no workflow run: its ticket carries run id 0 (<ms>-0-<random>), and it proves it is
# alive with heartbeat refs ship-beat/<ticket>/<epoch s>, a new one every SHIP_QUEUE_BEAT_SECONDS (60), the previous one
# removed. Its ticket and lock ref are stale once its newest heartbeat is older than SHIP_QUEUE_BEAT_STALE_SECONDS (600) or
# it has none; when its heartbeats cannot be listed it counts as alive.
# How often a waiting ship looks: every SHIP_QUEUE_POLL_SECONDS (120), so it learns that its turn came at most that much later.
# Each look costs up to four API calls, and every run of the repository shares one hourly limit of the workflow's token (1,000),
# so a ship far back looks less often: with 2, 4 or 6 older tickets ahead every 2nd, 3rd or 4th interval (at most the 4th). At the
# intervals between it reads the refs once (far_pause), so it still learns within one interval that a train took it or the queue moved.
# test-ship-actions-queue.sh pins the calls of an hour for three and for ten ships that wait together.
# JSON is read with `gh api --jq` (gh's own jq), so the script needs no jq binary: the owner's computer has none.
# Needs GH_TOKEN (or gh's own login) with contents: write (the refs) and, in a workflow, GITHUB_RUN_ID / GITHUB_RUN_ATTEMPT.
set -u
# shellcheck source=.github/ship/common.sh
source "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)/common.sh"

queue_prefix="heads/ship-queue"
lock_prefix="heads/ship-lock"
beat_prefix="heads/ship-beat"
train_prefix="heads/ship-train"
poll="${SHIP_QUEUE_POLL_SECONDS:-120}"
confirm="${SHIP_QUEUE_CONFIRM_SECONDS:-15}"
max_wait_seconds="${SHIP_QUEUE_MAX_WAIT_SECONDS:-$(( ${SHIP_QUEUE_MAX_WAIT_MINUTES:-240} * 60 ))}"
local_mode="${SHIP_QUEUE_LOCAL:-0}"
beat_every="${SHIP_QUEUE_BEAT_SECONDS:-60}"
beat_stale="${SHIP_QUEUE_BEAT_STALE_SECONDS:-600}"
# The ticket is written to a file between the steps of one job (a local ship gives each ship a file of its own).
ticket_file="${SHIP_TICKET_FILE:-${RUNNER_TEMP:-/tmp}/ship-ticket}"
ticket_pattern='^[0-9]{13}-[0-9]+-[0-9]+$'

now_ms() { date -u +%s%3N; }

# names <prefix>: the ticket names under refs/<prefix>/, sorted by time, then run id, then attempt (numerically).
names() {
  local body
  body="$(ship_api "repos/$(ship_repo)/git/matching-refs/$1/" --jq '.[].ref')" || return 1
  names_in "$1" "$body"
}
# names_in <prefix> <refs, one per line>: the same from a list already read.
names_in() { sed -n "s#^refs/$1/##p" <<<"$2" | { grep -E "$ticket_pattern" || true; } | sort -t- -k1,1n -k2,2n -k3,3n; }

# older <a> <b>: ticket a comes before ticket b.
older() { [[ "$(printf '%s\n%s\n' "$1" "$2" | sort -t- -k1,1n -k2,2n -k3,3n | head -1)" == "$1" && "$1" != "$2" ]]; }

# make_ref <ref under refs/> <sha>: creates it. A POST whose answer was lost may have worked (its retry then finds the ref
# already there), so a failure is checked against the ref itself.
make_ref() {
  local sha
  ship_api -X POST "repos/$(ship_repo)/git/refs" -f "ref=refs/$1" -f "sha=$2" >/dev/null && return 0
  sha="$(ship_api "repos/$(ship_repo)/git/ref/$1" --jq '.object.sha // ""')" || return 1
  [[ "$sha" == "$2" ]]
}

drop_ref() { ship_api -X DELETE "repos/$(ship_repo)/git/refs/$1" >/dev/null 2>&1; }

# drop_train_refs <ticket>: removes the ship's train marks (refs/heads/ship-train/<ticket>/..., train.sh).
drop_train_refs() {
  local body ref
  body="$(ship_api "repos/$(ship_repo)/git/matching-refs/$train_prefix/$1/" --jq '.[].ref')" || return 0
  while IFS= read -r ref; do
    [[ "$ref" == "refs/$train_prefix/$1/"* ]] && drop_ref "${ref#refs/}"
  done <<<"$body"
  return 0
}

# A local ship's ticket: run id 0.
local_ticket() { [[ "$1" =~ ^[0-9]{13}-0-[0-9]+$ ]]; }

# beats <ticket>: the epochs of its heartbeat refs, oldest first.
beats() {
  local body
  body="$(ship_api "repos/$(ship_repo)/git/matching-refs/$beat_prefix/$1/" --jq '.[].ref')" || return 1
  sed -n "s#^refs/$beat_prefix/$1/##p" <<<"$body" | { grep -E '^[0-9]{9,11}$' || true; } | sort -n
}

# make_beat <ticket> <sha>: a heartbeat of this moment; prints its epoch.
make_beat() {
  local now
  now="$(date -u +%s)"
  make_ref "$beat_prefix/$1/$now" "$2" && echo "$now"
}

drop_beats() {
  local epoch list
  list="$(beats "$1")" || return 0
  while IFS= read -r epoch; do [[ -n "$epoch" ]] && drop_ref "$beat_prefix/$1/$epoch"; done <<<"$list"
}

# alive <ticket>: 0 when its run still runs this attempt, 1 when it ended (stale), 2 when that could not be read.
alive() {
  local run attempt line status latest code list newest
  IFS=- read -r _ run attempt <<<"$1"
  if local_ticket "$1"; then
    list="$(beats "$1")" || return 2
    newest="$(tail -1 <<<"$list")"
    [[ "$newest" =~ ^[0-9]+$ ]] || return 1
    (($(date -u +%s) - newest <= beat_stale)) && return 0
    return 1
  fi
  line="$(ship_api "repos/$(ship_repo)/actions/runs/$run" --jq '"\(.status // "") \(.run_attempt // 0)"')"
  code=$?
  ((code == 4)) && return 1
  ((code == 0)) || return 2
  read -r status latest <<<"$line"
  [[ "${status:-}" =~ ^[a-z_]+$ && "${latest:-}" =~ ^[0-9]+$ ]] || return 2
  [[ "$status" == completed ]] && return 1
  ((latest > attempt)) && return 1
  return 0
}

# drop_stale <prefix> <ticket>: removes the ref of a ship that ended; status 1 when it is alive or could not be read.
drop_stale() {
  alive "$2"
  (($? == 1)) || return 1
  echo "removing stale ${1#heads/} ref: $2" >&2
  drop_ref "$1/$2"
  local_ticket "$2" && drop_beats "$2"
  [[ "$1" == "$queue_prefix" ]] && drop_train_refs "$2"
  return 0
}

# live_others <prefix> <own ticket>: the other live names under that prefix (stale ones are removed on the way).
live_others() {
  local list other
  list="$(names "$1")" || return 1
  while IFS= read -r other; do
    [[ -n "$other" && "$other" != "$2" ]] || continue
    drop_stale "$1" "$other" || echo "$other"
  done <<<"$list"
}

# A label for log lines: the run's title (Ship <topic>) and when it took its ticket; titles are only printed when they are
# made of the characters a topic may hold. A local ship has no run: "local ship".
label() {
  local run title=""
  IFS=- read -r _ run _ <<<"$1"
  if local_ticket "$1"; then
    title="local ship"
  else
    title="$(ship_api "repos/$(ship_repo)/actions/runs/$run" --jq '.display_title // ""' 2>/dev/null)"
    [[ "$title" =~ ^[A-Za-z0-9\ ._/()-]{1,120}$ ]] || title="run $run"
  fi
  printf '%s %s' "$title" "$(date -u -d "@$((${1%%-*} / 1000))" +%FT%TZ)"
}

enter() {
  local sha="${1:-}" ticket stamp newest run attempt
  [[ -n "$sha" ]] || sha="$(git rev-parse --verify --quiet origin/main)"
  valid_sha "$sha" || { say "not pushed: bad commit for the ship ticket"; return 1; }
  stamp="$(now_ms)"
  newest="$(names "$queue_prefix" | tail -1)"
  newest="${newest%%-*}"
  [[ "$newest" =~ ^[0-9]{13}$ ]] && ((newest >= stamp)) && stamp=$((newest + 1))
  if [[ "$local_mode" == 1 ]]; then
    run=0
    attempt="$$$RANDOM"
  else
    run="${GITHUB_RUN_ID:?}"
    attempt="${GITHUB_RUN_ATTEMPT:-1}"
  fi
  ticket="$stamp-$run-$attempt"
  # A local ticket's first heartbeat comes before the ticket, so no other ship ever sees it without one.
  if [[ "$local_mode" == 1 ]] && ! make_beat "$ticket" "$sha" >/dev/null; then
    say "not pushed: the ship ticket could not be taken (GitHub API)"
    return 1
  fi
  if ! make_ref "$queue_prefix/$ticket" "$sha"; then
    [[ "$local_mode" == 1 ]] && drop_beats "$ticket"
    say "not pushed: the ship ticket could not be taken (GitHub API)"
    return 1
  fi
  printf '%s %s\n' "$ticket" "$sha" > "$ticket_file"
  echo "ship ticket: $ticket"
}

# A local ship's heartbeat, while process <pid> lives and it holds a ticket: a new ref every SHIP_QUEUE_BEAT_SECONDS, the
# previous one removed. It looks for the stop file <ticket file>.stop every second and after every heartbeat it makes: one
# made after the file appeared is removed again, so no heartbeat ref outlives the loop. Two failed heartbeats in a row are
# said loudly: ten minutes after the last one a Ship run counts this ship stale and may take its lock.
beat() {
  local pid="$1" ticket sha last now step every="${beat_every%.*}" failed=0 stop="$ticket_file.stop"
  ((every >= 1)) || every=1
  read -r ticket sha < "$ticket_file" || return 1
  last="$(beats "$ticket" | tail -1)"
  while true; do
    for ((step = 0; step < every; step++)); do
      [[ -f "$stop" ]] && return 0
      kill -0 "$pid" 2>/dev/null && [[ -f "$ticket_file" ]] || return 0
      sleep 1
    done
    [[ -f "$stop" ]] && return 0
    if now="$(make_beat "$ticket" "$sha")"; then
      if [[ -f "$stop" ]]; then drop_ref "$beat_prefix/$ticket/$now"; return 0; fi
      [[ -n "$last" && "$last" != "$now" ]] && drop_ref "$beat_prefix/$ticket/$last"
      last="$now" failed=0
    else
      failed=$((failed + 1))
      ((failed >= 2)) && say "ship lock heartbeat failing: $failed in a row could not be written (GitHub API); a Ship run counts this ship stale $((beat_stale / 60)) min after its last heartbeat and may take the lock"
    fi
  done
}

# held: this ship's lock ref is still there and points where it made it. Gone (404) or unreadable: not held, so nothing is
# pushed on a doubt.
held() {
  local ticket sha now
  read -r ticket sha < "$ticket_file" 2>/dev/null || return 1
  now="$(ship_api "repos/$(ship_repo)/git/ref/$lock_prefix/$ticket" --jq '.object.sha // ""')"
  case $? in
    0) [[ "$now" == "$sha" ]] ;;
    4) return 1 ;;
    *) echo "ship lock: could not be confirmed (GitHub API)"; return 1 ;;
  esac
}
# blocker <own ticket> <the tickets, as names lists them>: what this run waits for: "ticket <name>" for the first live ticket
# older than its own, else "lock <name>" for another run's lock ref; nothing when the way is clear.
blocker() {
  local ticket="$1" tickets="$2" locks other
  # Oldest first, and only up to the first live one: a newer ticket never blocks this run, so its run is not read (one API
  # read per ticket and pass otherwise). Stale tickets ahead are removed on the way.
  while IFS= read -r other; do
    if [[ -z "$other" ]] || ! older "$other" "$ticket"; then break; fi
    drop_stale "$queue_prefix" "$other" || { echo "ticket $other"; return 0; }
  done <<<"$tickets"
  locks="$(live_others "$lock_prefix" "$ticket")" || return 1
  [[ -z "$locks" ]] || echo "lock $(head -1 <<<"$locks")"
}

# spread <count>: how many intervals pass between two looks when that many ships are ahead (queue) or on board (train.sh).
spread() { echo $(($1 < 6 ? 1 + $1 / 2 : 4)); }

# place <own ticket> <the tickets, as names lists them>: how many come before it; nothing when it is not among them.
place() { awk -v own="$1" '$0 == own { print NR - 1; exit }' <<<"$2"; }

# far_pause <own ticket> <the tickets, as names lists them>: the pause of a ship behind others, never past its deadline (the
# caller's) by more than one interval. After each interval one call reads every ship ref (ship-lock, -queue, -train); the pause ends
# early when a train took this ship to main, fewer tickets are ahead or its own is gone. It changes only when the ship looks again:
# the look itself decides, so neither the order nor the lock depends on this read, and a read without an answer changes nothing.
far_pause() {
  local n turns ahead now refs
  ahead="$(place "$1" "$2")"
  turns="$(spread "$ahead")"
  for ((n = 0; n < turns; n++)); do
    if ((n > 0)); then
      (($(date +%s) >= deadline)) && return 0
      if refs="$(ship_api "repos/$(ship_repo)/git/matching-refs/heads/ship-" --jq '.[].ref')"; then
        grep -q "^refs/$train_prefix/$1/pushed/" <<<"$refs" && return 0
        now="$(place "$1" "$(names_in "$queue_prefix" "$refs")")"
        [[ -n "$now" ]] && ((now >= ahead)) || return 0
      fi
    fi
    sleep "$poll"
  done
}

wait_turn() {
  local ticket sha start deadline waited ahead tickets locks other clear_since="" said="" said_at=0 back_off announced="" passes=0 hook title="" titled=""
  read -r ticket sha < "$ticket_file" || { say "not pushed: no ship ticket"; return 1; }
  start="$(date +%s)"
  deadline=$((start + max_wait_seconds))
  [[ "${SHIP_QUEUE_DEADLINE:-}" =~ ^[0-9]+$ ]] && ((SHIP_QUEUE_DEADLINE < deadline)) && deadline="$SHIP_QUEUE_DEADLINE"
  while true; do
    waited=$(($(date +%s) - start))
    # The first pass always looks at the queue (and says whom it waits for) before the deadline can end the wait.
    if ((passes++ > 0)) && (($(date +%s) >= deadline)); then
      # A train may have taken this ship to main since the last look.
      hook=0
      if declare -F queue_wait_hook >/dev/null; then queue_wait_hook now || hook=$?; fi
      if ((hook != 0)); then drop_ref "$lock_prefix/$ticket"; return "$hook"; fi
      drop_ref "$lock_prefix/$ticket"
      say "not pushed: waited $((waited / 60)) min for the ship lock; ship again"
      return 1
    fi
    if declare -F queue_wait_hook >/dev/null; then
      hook=0
      queue_wait_hook || hook=$?
      if ((hook != 0)); then drop_ref "$lock_prefix/$ticket"; return "$hook"; fi
    fi
    if ! tickets="$(names "$queue_prefix")"; then sleep "$poll"; continue; fi
    if ! grep -qxF "$ticket" <<<"$tickets"; then
      # Someone removed it (it is never stale while this run runs): take the same place again, a local one with a fresh
      # heartbeat first.
      [[ "$local_mode" == 1 ]] && make_beat "$ticket" "$sha" >/dev/null
      make_ref "$queue_prefix/$ticket" "$sha" && echo "ship ticket taken again: $ticket"
      clear_since=""
      sleep "$poll"; continue
    fi
    if ! ahead="$(blocker "$ticket" "$tickets")"; then sleep "$poll"; continue; fi
    if [[ -n "$ahead" ]]; then
      clear_since=""
      # Behind an older ticket (one that arrived late), this run's own lock ref goes: that ship waits for no lock ref of a
      # newer one. It stays only while this run, the older of two that announced together, waits for the other to step back.
      if [[ "$ahead" == ticket\ * && -n "$announced" ]]; then drop_ref "$lock_prefix/$ticket"; announced=""; fi
      ahead="${ahead#* }"
      # Said when the run waited for changes, and again every five minutes.
      if [[ "$ahead" != "$said" ]] || (($(date +%s) - said_at >= 300)); then
        # The title is asked for once for each ship waited for.
        [[ "$ahead" == "$titled" ]] || { title="$(label "$ahead")"; titled="$ahead"; }
        say "waiting for ship lock: $title"
        said="$ahead"; said_at="$(date +%s)"
      fi
      far_pause "$ticket" "$tickets"; continue
    fi
    # Nobody ahead: once more after a pause, so a ticket or lock ref that was still on its way is seen.
    if [[ -z "$clear_since" ]]; then clear_since="$(date +%s)"; sleep "$confirm"; continue; fi
    (($(date +%s) - clear_since >= ${confirm%.*})) || { sleep "$confirm"; continue; }
    if ! make_ref "$lock_prefix/$ticket" "$sha"; then sleep "$poll"; continue; fi
    announced=1
    if ! locks="$(live_others "$lock_prefix" "$ticket")"; then sleep "$poll"; continue; fi
    if [[ -z "$locks" ]]; then
      echo "ship lock: held by this run"
      return 0
    fi
    # Another run announced itself as well: the newer ticket steps back, the older one waits for the other's lock ref.
    back_off=""
    while IFS= read -r other; do older "$other" "$ticket" && back_off=1; done <<<"$locks"
    if [[ -n "$back_off" ]]; then
      drop_ref "$lock_prefix/$ticket"
      announced=""
      echo "ship lock: an older ship announced itself at the same time; waiting"
    else
      echo "ship lock: a newer ship announced itself at the same time; waiting until it steps back or ends"
    fi
    clear_since=""
    sleep "$poll"
  done
}

leave() {
  local ticket
  [[ -f "$ticket_file" ]] || return 0
  read -r ticket _ < "$ticket_file"
  # The train marks first: a mark is never left without its ticket (train.sh removes such marks as orphans).
  drop_train_refs "$ticket"
  drop_ref "$lock_prefix/$ticket"
  drop_ref "$queue_prefix/$ticket"
  local_ticket "$ticket" && drop_beats "$ticket"
  rm -f "$ticket_file"
  echo "ship lock: released"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  case "${1:-}" in
    enter) enter "${2:-}" ;;
    wait) wait_turn ;;
    beat) beat "${2:?pid}" ;;
    held) held ;;
    leave) leave ;;
    *) echo "usage: queue.sh enter [<sha>] | wait | beat <pid> | held | leave" >&2; exit 2 ;;
  esac
fi
