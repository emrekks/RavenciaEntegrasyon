#!/usr/bin/env bash
# Takes the committed change of a Claude Code cloud session to live with one command (docs/CI-CD-DEPLOY.md "Bulut oturumları"):
#   bash .claude/scripts/cloud-ship.sh <topic>            check, push codex/<topic>, start the Ship workflow for this commit,
#                                                         follow its run, then read the live server (Live check: status, errors)
#   bash .claude/scripts/cloud-ship.sh --follow <run id>  go on following a Ship run after the command was cut off
#   --no-ready                                            leave out ready.sh --ship (the static checks before the push)
# Exit 0 only when the commit is live; 1 when it is not (the last lines say why); 2 for a wrong call.
# A commit is never dispatched twice while a run of it is alive: the run started for a commit is kept in
# ~/.cache/ravencia-cloud/ship/, so the same command, run again after a cut, follows that run or prints its result; without that
# record a run of the same topic that is still going on is followed, and its own log says which commit it shipped.
# GitHub's REST API only (`gh api`): GraphQL and the `gh run` commands do not work behind the cloud proxy. JSON is read with gh's own
# --jq. The Ship workflow does the shipping (queue, train, Validate, main, Deploy, live); this script never pushes main.
set -uo pipefail

repo="${GH_REPO:-emrekks/RavenciaEntegrasyon}"
self=".claude/scripts/cloud-ship.sh"
records="${HOME:-/root}/.cache/ravencia-cloud/ship"
poll="${CLOUD_SHIP_POLL_SECONDS:-30}"
short_poll="${CLOUD_SHIP_SHORT_POLL_SECONDS:-6}"
work="$(mktemp -d)" || exit 1
trap 'rm -rf -- "$work"' EXIT

usage() { sed -n '3,6s/^# \{0,1\}//p' "${BASH_SOURCE[0]}" >&2; exit 2; }
stop() { printf '%s\n' "$*"; exit 1; }

# ask <gh api arguments>: the answer on stdout. A failure prints nothing (gh writes the error body to stdout too) and leaves
# gh's message in $work/error; status 4 when GitHub said "not found". One try: the callers decide what a missing answer means.
ask() {
  local out
  if out="$(gh api "$@" 2>"$work/error")"; then printf '%s' "$out"; return 0; fi
  grep -q 'HTTP 404' "$work/error" && return 4
  return 1
}
# ask_again: ask, up to three times: for the few reads a decision hangs on.
ask_again() {
  local try status=1
  for try in 1 2 3; do
    ask "$@" && return 0
    status=$?
    ((status == 4)) && return 4
    ((try < 3)) && sleep "$short_poll"
  done
  return "$status"
}
error_text() { tr '\n' ' ' <"$work/error" | cut -c1-300; }
is_id() { [[ "${1:-}" =~ ^[0-9]+$ ]]; }

# The record of a topic's last ship: "<sha> <run id or -> <highest Ship run id before the dispatch> <open|done>". It is "open" from
# just before the dispatch until the run's result was printed.
record_file() { printf '%s/%s' "$records" "${1//\//__}"; }
write_record() { mkdir -p -- "$records" && printf '%s %s %s %s\n' "$2" "$3" "$4" "$5" >"$(record_file "$1")"; }

# The Ship runs of the last hours, newest first: "<id> <status> <title>".
ship_runs() {
  ask_again "repos/$repo/actions/workflows/ship.yml/runs?event=workflow_dispatch&branch=main&per_page=50" \
    --jq '.workflow_runs[] | "\(.id) \(.status) \(.display_title)"'
}
# find_run <topic> <run id>: the first Ship run of the topic that is newer than that run. Run ids only grow, so neither an earlier
# ship of the topic nor another topic's ship is ever taken for this one, whatever this machine's clock says.
find_run() {
  local found
  for _ in $(seq 1 "${CLOUD_SHIP_FIND_TRIES:-10}"); do
    found="$(ship_runs | awk -v title="Ship $1" -v after="$2" \
      '{ id = $1; sub(/^[^ ]+ [^ ]+ /, "") } $0 == title && id + 0 > after + 0 { best = id } END { print best }')"
    is_id "$found" && { echo "$found"; return 0; }
    sleep "$short_poll"
  done
  return 1
}
# waiting_commit <run id>: the commit a Ship run offers to a train while it is in the queue (.github/ship/train.sh, the mark "want").
waiting_commit() {
  ask "repos/$repo/git/matching-refs/heads/ship-train/" --jq '.[].ref' \
    | sed -nE "s#^refs/heads/ship-train/[0-9]+-$1-[0-9]+/want/([0-9a-f]{40})/.*#\1#p" | head -n 1
}

# job_log <job id> <file>: a finished job's log without GitHub's times, its echoed scripts and colour codes. Newer gh versions refuse a
# log that holds colour codes unless told otherwise; older ones do not know the option. A log can lag a few seconds behind its job.
job_log() {
  : >"$2"
  for _ in 1 2 3; do
    if gh api --allow-escape-sequences "repos/$repo/actions/jobs/$1/logs" >"$work/raw" 2>/dev/null \
      || gh api "repos/$repo/actions/jobs/$1/logs" >"$work/raw" 2>/dev/null; then
      sed -e 's/^\xEF\xBB\xBF//' -e 's/\r$//' -e 's/^[0-9]\{4\}-[0-9][0-9]-[0-9][0-9]T[0-9:.]*Z \{0,1\}//' \
        -e '/^\x1b\[36;1m/d' -e 's/\x1b\[[0-9;]*[A-Za-z]//g' "$work/raw" >"$2"
      [[ -s "$2" ]] && return 0
    fi
    sleep "$short_poll"
  done
  return 1
}
# The result lines of a Ship run, by the words they begin with: the same pattern as ship.sh (tests/ops/test-cloud-ship.sh compares them).
result_pattern='^(sha=|validate|train|failed job: |waiting for ship lock: |ship lock: |ship ticket|removing stale |main moved|main has not moved|not pushed|pushed|not shipped|dry run|deploy|images: |live: |live \(deploy verified|live check |not live yet|web-only release: |the release )'
failing_lines='\[FAIL\]|^ *FAIL |^ *Failed |^Failed: |Error Message|AssertionError|error (CS|TS|NU|MSB|IDE|CA)[0-9]+'

# failing_part <log file>: what a failed job said: its failing lines with what follows them, else the last lines before the error.
failing_part() {
  local before="$work/before"
  sed -e '/^##\[error\]/q' -e '/^  ok   /d' "$1" | cut -c1-300 >"$before"
  if grep -qE "$failing_lines" "$before"; then grep -E -A 6 "$failing_lines" "$before" | head -n 45
  else tail -n 25 "$before"; fi | sed 's/^/    /'
}
# failed_jobs <run id>: every failed job of a run by name, with the failing part of the first four logs.
failed_jobs() {
  local jobs id name shown=0
  jobs="$(ask_again "repos/$repo/actions/runs/$1/jobs?per_page=100" \
    --jq '.jobs[] | select(.conclusion == "failure" or .conclusion == "timed_out") | "\(.id) \(.name)"')" || jobs=""
  if [[ -z "$jobs" ]]; then echo "no failed job could be read of run $1: https://github.com/$repo/actions/runs/$1"; return; fi
  # The job "gate" only repeats that another one failed.
  if grep -qv ' gate$' <<<"$jobs"; then jobs="$(grep -v ' gate$' <<<"$jobs")"; fi
  while read -r id name; do
    echo "failed: $name (https://github.com/$repo/actions/runs/$1/job/$id)"
    ((shown++ < 4)) || continue
    if job_log "$id" "$work/job.log"; then failing_part "$work/job.log"; else echo "    (its log could not be read)"; fi
  done <<<"$jobs"
}

# live_check <preset>...: starts the read-only Live check workflow for each preset, as it is, and prints what it says. The commit is
# live already, so a check that fails or does not answer is said and changes nothing about the result.
live_check() {
  local preset before id job state line runs=()
  for preset in "$@"; do
    before="$(ask_again "repos/$repo/actions/workflows/live-check.yml/runs?per_page=1" --jq '.workflow_runs[0].id // 0')"
    id="$(ask -X POST "repos/$repo/actions/workflows/live-check.yml/dispatches" -H "X-GitHub-Api-Version: 2026-03-10" \
      -f ref=main -f "inputs[preset]=$preset" --jq '.workflow_run_id // empty')" \
      || { echo "live check ($preset): could not be started ($(error_text))"; continue; }
    if ! is_id "$id" && is_id "$before"; then
      for _ in 1 2 3 4 5; do
        sleep "$short_poll"
        id="$(ask "repos/$repo/actions/workflows/live-check.yml/runs?event=workflow_dispatch&per_page=20" \
          --jq ".workflow_runs[] | select(.display_title == \"Live check ($preset)\" and .id > $before) | .id" | tail -n 1)"
        is_id "$id" && break
      done
    fi
    if is_id "$id"; then runs+=("$preset $id"); else echo "live check ($preset): started, but its run was not found"; fi
  done
  for line in ${runs[@]+"${runs[@]}"}; do
    read -r preset id <<<"$line"
    state=""
    for _ in $(seq 1 "${CLOUD_SHIP_CHECK_TRIES:-100}"); do
      state="$(ask "repos/$repo/actions/runs/$id" --jq 'select(.status == "completed") | .conclusion')" || state=""
      [[ -n "$state" ]] && break
      sleep "$short_poll"
    done
    echo "live check ($preset): ${state:-no result yet} https://github.com/$repo/actions/runs/$id"
    [[ -n "$state" ]] || continue
    # A runner that did not reach the server hands over to the next job: the last one that ran has the answer.
    job="$(ask_again "repos/$repo/actions/runs/$id/jobs" --jq '[.jobs[] | select(.conclusion != "skipped") | .id] | max // empty')"
    if is_id "$job" && job_log "$job" "$work/check.log"; then
      grep -E '^(container=|status: |errors |live check )' "$work/check.log" | sed 's/^/  /'
    else
      echo "  (its log could not be read)"
    fi
  done
}

# follow <run id> <the commit it should ship, or empty>: waits for the run, one request a look, and prints its result. 0 only when live.
follow() {
  local id="$1" expected="$2" line title status="" conclusion job="" step="" said="" misses=0 lines shipped run code
  line="$(ask_again "repos/$repo/actions/runs/$id" --jq '"\(.path) \(.display_title)"')"
  code=$?
  ((code == 4)) && { echo "not live yet: no run $id in $repo"; return 1; }
  ((code == 0)) || stop "not live yet: GitHub did not answer ($(error_text)); go on with: bash $self --follow $id"
  read -r _ title <<<"$line"
  [[ "$line" == .github/workflows/ship.yml* ]] || stop "run $id is not a Ship run: $title"
  echo "ship run: $id https://github.com/$repo/actions/runs/$id ($title)"
  echo "cut off? go on with: bash $self --follow $id"
  for _ in $(seq 1 "${CLOUD_SHIP_FOLLOW_TRIES:-760}"); do
    if line="$(ask "repos/$repo/actions/runs/$id/jobs" --jq '.jobs[] | select(.name == "ship")
        | "\(.id) \(.status) \(.conclusion // "-") \([.steps[]? | select(.status == "in_progress") | .name][0] // "")"')"; then
      misses=0
      read -r job status conclusion step <<<"$line"
      [[ "$status" == completed ]] && break
      # No job yet (or never, for a run that was cancelled at once): the run itself says whether it ended.
      if ! is_id "$job"; then
        line="$(ask "repos/$repo/actions/runs/$id" --jq '"\(.status) \(.conclusion // "-")"')" && read -r status conclusion <<<"$line"
        [[ "$status" == completed ]] && break
      fi
      if [[ -n "$step" && "$step" != "$said" ]]; then echo "ship run step: $step"; said="$step"; fi
    elif ((++misses == 1)); then
      echo "GitHub did not answer ($(error_text)); still following"
    elif ((misses >= 20)); then
      stop "not live yet: GitHub did not answer $misses times in a row; the run goes on; go on with: bash $self --follow $id"
    fi
    sleep "$poll"
  done
  [[ "$status" == completed ]] || stop "not live yet: the run has not ended; go on with: bash $self --follow $id"

  lines=""
  if is_id "$job" && job_log "$job" "$work/ship.log"; then
    # A long wait in the queue repeats its line.
    lines="$(grep -E "$result_pattern" "$work/ship.log" | uniq)"
    [[ -n "$lines" ]] && printf '%s\n' "$lines"
  fi
  # The run's first result line names the commit it was asked for; a train's own "sha=" line has no branch.
  shipped="$(sed -nE 's/^sha=([0-9a-f]{40}) branch=.*/\1/p' <<<"$lines" | head -n 1)"
  if [[ -n "$expected" && -n "$shipped" && "$shipped" != "$expected" ]]; then
    echo "not live yet: that run shipped ${shipped:0:12}, not this commit (${expected:0:12}); it has ended, run the same command again"
    return 1
  fi
  if [[ "$conclusion" == success ]]; then
    if grep -qE '^live(: | \(deploy verified)' <<<"$lines"; then return 0; fi
    # Without its log the run's own step answers: a dry run skips Live, a ship fails with it.
    if [[ -z "$lines" ]] && [[ "$(ask_again "repos/$repo/actions/jobs/$job" --jq '.steps[] | select(.name == "Live") | .conclusion')" == success ]]; then
      echo "live: the Live step of ship run $id passed (its log could not be read)"
      return 0
    fi
    echo "not live yet: ship run $id succeeded without a live line"
    return 1
  fi
  # Red: the last line that says why names the run that failed (a Validate, a Deploy); without such a line it is the Ship run itself.
  line="$(grep -E '^(validate=1|deploy failed: run|not live yet: |not pushed|not shipped)' <<<"$lines" \
    | grep -vE '^not pushed: .*failed Validate' | tail -n 1)"
  case "$line" in
    validate=1*) run="$(sed -nE 's/^validate run: ([0-9]+)$/\1/p' <<<"$lines" | tail -n 1)" ;;
    *"deploy failed: run "* | *": deploy run "*) run="$(grep -oE 'run [0-9]+' <<<"$line" | head -n 1 | cut -d' ' -f2)" ;;
    "") run="$id" ;;
    *) run="" ;;
  esac
  # A line that says it all is the last word.
  [[ -n "$line" && -z "$run" ]] && return 1
  [[ "$conclusion" == cancelled ]] || failed_jobs "$run"
  if grep -q '^pushed' <<<"$lines"; then echo "not live yet: ship run $id ended $conclusion after the push to main"
  else echo "not pushed: ship run $id ended $conclusion"; fi
  return 1
}
# finish_ship <run id> <commit or empty> <topic or empty> <run id before>: follow, close the record, read the live server.
finish_ship() {
  local code=0
  follow "$1" "$2" || code=1
  [[ -n "$3" ]] && write_record "$3" "$2" "$1" "$4" "done"
  ((code == 0)) || exit 1
  live_check status errors
  exit 0
}

topic="" run_id="" ready=1
while (($#)); do
  case "$1" in
    --follow) run_id="${2:-}"; is_id "$run_id" || usage; shift 2 ;;
    --no-ready) ready=""; shift ;;
    -*) usage ;;
    *) [[ -z "$topic" ]] || usage; topic="${1#codex/}"; shift ;;
  esac
done
command -v gh >/dev/null 2>&1 || stop "gh not found"

if [[ -n "$run_id" ]]; then
  [[ -z "$topic" ]] || usage
  # The record of that run, when this machine started it, names the commit it has to ship.
  for file in "$records"/*; do
    [[ -f "$file" ]] || continue
    read -r sha recorded before _ <"$file"
    if [[ "$recorded" == "$run_id" ]]; then
      topic="${file##*/}"
      finish_ship "$run_id" "$sha" "${topic//__//}" "$before"
    fi
  done
  finish_ship "$run_id" "" "" ""
fi

[[ "$topic" =~ ^[A-Za-z0-9][A-Za-z0-9._/-]{0,99}$ && "$topic" != *..* ]] || usage
branch="codex/$topic"
root="$(git rev-parse --show-toplevel 2>/dev/null)" || stop "not pushed: not in a git clone"
cd -- "$root" || exit 1
current="$(git symbolic-ref --quiet --short HEAD)" || current="(no branch)"
[[ "$current" != main ]] || stop "not pushed: this is main; commit on $branch (git switch -c $branch)"
[[ "$current" == "$branch" ]] || stop "not pushed: the clone is on $current, not on $branch"
dirty="$(git status --porcelain)" || stop "not pushed: git status failed"
[[ -z "$dirty" ]] || stop "not pushed: uncommitted files; commit or remove them first:"$'\n'"$(head -n 20 <<<"$dirty")"
sha="$(git rev-parse HEAD)" || exit 1
echo "sha=$sha branch=$branch"

# An open record of this commit: the command was cut off after the dispatch, or just before its answer.
old_sha="" old_run="" state=""
if [[ -f "$(record_file "$topic")" ]]; then read -r old_sha old_run before state <"$(record_file "$topic")"; fi
if [[ "$old_sha" == "$sha" && "$state" == open ]]; then
  if ! is_id "$old_run"; then
    echo "this commit was being dispatched when the command stopped; looking for its run"
    old_run="$(find_run "$topic" "$before")" || old_run=""
    is_id "$old_run" && write_record "$topic" "$sha" "$old_run" "$before" open
  fi
  if is_id "$old_run"; then
    echo "a Ship run of this commit was started before; following it"
    finish_ship "$old_run" "$sha" "$topic" "$before"
  fi
  echo "no run of it was started"
fi

if [[ -z "$ready" ]]; then echo "ready.sh skipped (--no-ready): Validate checks everything"
elif [[ -f .claude/scripts/ready.sh ]]; then
  bash .claude/scripts/ready.sh --ship || stop "not pushed: ready.sh failed (above); fix it and commit, or ship without it: --no-ready"
else echo "ready.sh is not in this checkout: skipped"; fi

listed="$(ship_runs)" || stop "not pushed: GitHub did not answer ($(error_text)); run the same command again"
before="$(awk '$1 + 0 > max + 0 { max = $1 } END { print max == "" ? 0 : max }' <<<"$listed")"
# A run of this topic that has not ended: another commit's only when the record or its place in the queue says so, else it is followed.
while read -r id state title; do
  [[ "$title" == "Ship $topic" && "$state" != completed ]] || continue
  if [[ "$id" == "$old_run" ]]; then other="$old_sha"; else other="$(waiting_commit "$id")"; fi
  if [[ -n "$other" && "$other" != "$sha" ]]; then echo "ship run $id of this topic is still going on with an older commit (${other:0:12})"; continue; fi
  echo "a Ship run of this topic is still going on; following it instead of starting another"
  write_record "$topic" "$sha" "$id" "$before" open
  finish_ship "$id" "$sha" "$topic" "$before"
done <<<"$listed"

# A plain push: refused when the branch moved on GitHub, never overwritten.
if ! out="$(git push origin "$sha:refs/heads/$branch" 2>&1)"; then
  printf '%s\n' "$out" | tail -n 8
  if grep -qE 'non-fast-forward|fetch first' <<<"$out"; then
    stop "not pushed: $branch moved on GitHub (a ship merges main into it): git pull --no-rebase origin $branch, then run the same command again"
  fi
  stop "not pushed: the push of $branch failed (above)"
fi
echo "branch pushed: $branch"

write_record "$topic" "$sha" - "$before" open || stop "not pushed: $records cannot be written"
# This API version answers with the run's id; an answer without one, or none at all, leaves the list of runs.
if ! run_id="$(ask -X POST "repos/$repo/actions/workflows/ship.yml/dispatches" -H "X-GitHub-Api-Version: 2026-03-10" \
    -f ref=main -f "inputs[topic]=$topic" -f "inputs[sha]=$sha" --jq '.workflow_run_id // empty')"; then
  if grep -qE 'HTTP 4[0-9][0-9]' "$work/error"; then
    write_record "$topic" "$sha" - "$before" "done"
    stop "not pushed: GitHub refused to start the Ship workflow ($(error_text))"
  fi
  echo "no answer to the dispatch ($(error_text)); looking for its run"
fi
is_id "$run_id" || run_id="$(find_run "$topic" "$before")" \
  || stop "not pushed: no Ship run of $branch appeared; run the same command again: it looks for that run before it starts one"
write_record "$topic" "$sha" "$run_id" "$before" open
finish_ship "$run_id" "$sha" "$topic" "$before"
