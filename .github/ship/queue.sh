#!/usr/bin/env bash
# The ship lock of the Ship workflow (.github/workflows/ship.yml): one ship at a time moves main, every request is served,
# oldest first. GitHub's own `concurrency` keeps one pending run per group and cancels the older pending one, so it would
# drop ships; this queue replaces it, as ship.sh's lock (<git-common-dir>/ship.lock) does on one computer.
#   queue.sh enter <sha>   take a ticket: the branch ref ship-queue/<epoch ms>-<run id>-<run attempt> (pointing at the commit;
#                          made with the workflow's GITHUB_TOKEN, so it starts no workflow, and gone again when the ship leaves)
#   queue.sh wait          wait until no live ticket is older than this run's: this run then holds the lock
#   queue.sh leave         give the ticket back (the workflow does it in an always() step, right after the push to main)
# A ticket whose run has ended (a cancelled or killed run that never left) or was rerun as a newer attempt is stale and is
# removed by the next ship that finds it ahead of itself. A run whose state cannot be read counts as alive: it is never
# skipped on a doubt. Needs GH_TOKEN with contents: write (the refs) and GITHUB_RUN_ID / GITHUB_RUN_ATTEMPT.
set -u
# shellcheck source=.github/ship/common.sh
source "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)/common.sh"

queue_prefix="heads/ship-queue"
poll="${SHIP_QUEUE_POLL_SECONDS:-30}"
max_wait_seconds="${SHIP_QUEUE_MAX_WAIT_SECONDS:-$(( ${SHIP_QUEUE_MAX_WAIT_MINUTES:-240} * 60 ))}"
# The ticket is written to a file between the steps of one job.
ticket_file="${SHIP_TICKET_FILE:-${RUNNER_TEMP:-/tmp}/ship-ticket}"

now_ms() { date -u +%s%3N; }

# Tickets sort by time, then run id, then attempt (numerically).
sorted_tickets() {
  local body
  body="$(ship_api "repos/$(ship_repo)/git/matching-refs/$queue_prefix/")" || return 1
  jq -r '.[].ref' <<<"$body" | sed -n "s#^refs/$queue_prefix/##p" | grep -E '^[0-9]{13}-[0-9]+-[0-9]+$' | sort -t- -k1,1n -k2,2n -k3,3n
}

# alive <ticket>: 0 when its run still runs this attempt, 1 when it ended (stale), 2 when that could not be read.
alive() {
  local run attempt body status latest code
  IFS=- read -r _ run attempt <<<"$1"
  body="$(ship_api "repos/$(ship_repo)/actions/runs/$run")"
  code=$?
  ((code == 4)) && return 1
  ((code == 0)) || return 2
  status="$(jq -r '.status // ""' <<<"$body")"
  latest="$(jq -r '.run_attempt // 0' <<<"$body")"
  [[ "$status" =~ ^[a-z_]+$ && "$latest" =~ ^[0-9]+$ ]] || return 2
  [[ "$status" == completed ]] && return 1
  ((latest > attempt)) && return 1
  return 0
}

# A label for log lines: the run's title (Ship <topic>) and when it took its ticket; titles are only printed when they are
# made of the characters a topic may hold.
label() {
  local run title
  IFS=- read -r _ run _ <<<"$1"
  title="$(ship_api "repos/$(ship_repo)/actions/runs/$run" | jq -r '.display_title // ""' 2>/dev/null)"
  [[ "$title" =~ ^[A-Za-z0-9\ ._/()-]{1,120}$ ]] || title="run $run"
  printf '%s %s' "$title" "$(date -u -d "@$((${1%%-*} / 1000))" +%FT%TZ)"
}

enter() {
  local sha="$1" ticket
  valid_sha "$sha" || { say "not pushed: bad commit for the ship ticket"; return 1; }
  ticket="$(now_ms)-${GITHUB_RUN_ID:?}-${GITHUB_RUN_ATTEMPT:-1}"
  if ! ship_api -X POST "repos/$(ship_repo)/git/refs" -f "ref=refs/$queue_prefix/$ticket" -f "sha=$sha" >/dev/null; then
    say "not pushed: the ship ticket could not be taken (GitHub API)"
    return 1
  fi
  printf '%s %s\n' "$ticket" "$sha" > "$ticket_file"
  echo "ship ticket: $ticket"
}

wait_turn() {
  local ticket sha start waited tickets other ahead state said="" said_at=0
  read -r ticket sha < "$ticket_file" || { say "not pushed: no ship ticket"; return 1; }
  start="$(date +%s)"
  while true; do
    waited=$(($(date +%s) - start))
    if ! tickets="$(sorted_tickets)"; then
      ((waited >= max_wait_seconds)) && { say "not pushed: the ship queue could not be read for $((waited / 60)) min"; return 1; }
      sleep "$poll"; continue
    fi
    if ! grep -qxF "$ticket" <<<"$tickets"; then
      # Someone removed it (it is never stale while this run runs): take the same place again.
      ship_api -X POST "repos/$(ship_repo)/git/refs" -f "ref=refs/$queue_prefix/$ticket" -f "sha=$sha" >/dev/null \
        && echo "ship ticket taken again: $ticket"
      sleep "$poll"; continue
    fi
    ahead=""
    while IFS= read -r other; do
      [[ "$other" == "$ticket" ]] && break
      alive "$other"
      state=$?
      if ((state == 1)); then
        echo "removing stale ship ticket: $other"
        ship_api -X DELETE "repos/$(ship_repo)/git/refs/$queue_prefix/$other" >/dev/null || true
        continue
      fi
      ahead="$other"
      break
    done <<<"$tickets"
    if [[ -z "$ahead" ]]; then
      echo "ship lock: held by this run"
      return 0
    fi
    # Said when the ship ahead changes, and again every five minutes.
    if [[ "$ahead" != "$said" ]] || (($(date +%s) - said_at >= 300)); then
      say "waiting for ship lock: $(label "$ahead")"
      said="$ahead"; said_at="$(date +%s)"
    fi
    if ((waited >= max_wait_seconds)); then
      say "not pushed: waited $((waited / 60)) min for the ship lock"
      return 1
    fi
    sleep "$poll"
  done
}

leave() {
  local ticket
  [[ -f "$ticket_file" ]] || return 0
  read -r ticket _ < "$ticket_file"
  ship_api -X DELETE "repos/$(ship_repo)/git/refs/$queue_prefix/$ticket" >/dev/null 2>&1 || true
  rm -f "$ticket_file"
  echo "ship lock: released"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  case "${1:-}" in
    enter) enter "${2:?sha}" ;;
    wait) wait_turn ;;
    leave) leave ;;
    *) echo "usage: queue.sh enter <sha> | wait | leave" >&2; exit 2 ;;
  esac
fi
