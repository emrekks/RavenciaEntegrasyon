#!/usr/bin/env bash
# A fake gh for the tests that run .claude/skills/ship/ship.sh whole (tests/ops/test-ship-train.sh, test-ship-dispatch.sh):
# GitHub kept as files under $SHIP_TEST_STATE, no jq needed (ship.sh and queue.sh filter with gh's own --jq; this fake prints
# what that filter would print). Every call is appended to calls.log; every ref made or removed to refs.log ("+ <ref>",
# "- <ref>").
#   runs/<id>                 a Validate run: "<branch> <sha>", made when ship.sh asks for the run of a branch and sha; it has
#                             passed unless its branch matches a glob pattern in the file fail
#   cancel                    present: every Validate run that did not fail was cancelled; with cancel-by-train by a ship train,
#                             whose pause mark names the run
#   refs/<ref>                a ref of the GitHub ship queue (ship-queue/*, ship-lock/*, ship-beat/*): its sha
#   gh-runs/<id>              a workflow run that holds a queue ticket: "<status> <run attempt> <title>"
#   dispatch-refused          present: `gh workflow run` fails, as without a token that may dispatch
#   ship-run/states           the dispatched Ship run (id 777): one "<status> <conclusion>" line per poll, the last repeating
#   ship-run/steps            the step in progress, one line per poll of its jobs, the last repeating
#   ship-run/log              the ship job's log
#   ship-run/no-url           present: `gh workflow run` names no run, so ship.sh looks for it in the list
#   ship-run/listed           that list: "<id> <created_at>" lines of the runs titled "Ship <topic>"
#   validate-failed-log       what `gh run view <id> --log-failed` prints
#   active-ship-runs          what `gh run list --workflow ship.yml` with ship.sh's filter prints: "<id> <createdAt>" of the
#                             Ship runs that are queued or running
#   drop-lock-on-validate     present: asking for the Validate run of a branch removes every ship-lock ref (another ship took
#                             the lock while this one validated its merge with main)
#   refuse-beats              present: every ship-beat ref POST answers HTTP 403
set -u
state="${SHIP_TEST_STATE:?}"
mkdir -p "$state/refs" "$state/runs"
printf '%s\n' "$*" >> "$state/calls.log"
fail_with() { echo "gh: $2 (HTTP $1)" >&2; exit 1; }
# next <file>: its next line on each call, the last one repeating.
next() {
  local n total
  n=$(( $(cat "$1.count" 2>/dev/null || echo 0) + 1 ))
  total="$(grep -c '' "$1")"
  ((n > total)) && n="$total"
  echo "$n" > "$1.count"
  sed -n "${n}p" "$1"
}

case "${1:-}" in
  workflow)
    [[ "${2:-}" == run ]] || exit 0
    [[ -f "$state/dispatch-refused" ]] && { echo "could not create workflow dispatch event: HTTP 403: Resource not accessible by personal access token" >&2; exit 1; }
    echo "Created workflow_dispatch event for ship.yml at main"
    [[ -f "$state/ship-run/no-url" ]] || echo "https://github.com/owner/repo/actions/runs/777"
    exit 0 ;;
  run)
    [[ "${2:-}" == view && " $* " == *" --log-failed "* ]] && cat "$state/validate-failed-log" 2>/dev/null
    [[ "${2:-}" == list && " $* " == *" --workflow ship.yml "* ]] && cat "$state/active-ship-runs" 2>/dev/null
    exit 0 ;;
  repo) echo "owner/repo"; exit 0 ;;
  api) shift ;;
  *) exit 0 ;;
esac

method=GET endpoint="" fields=() filter=""
while (($#)); do
  case "$1" in
    -X) method="$2"; shift 2 ;;
    -f) fields+=("$2"); shift 2 ;;
    -q|--jq) filter="$2"; shift 2 ;;
    --allow-escape-sequences) shift ;;
    *) endpoint="$1"; shift ;;
  esac
done
field() { local f; for f in ${fields[@]+"${fields[@]}"}; do [[ "$f" == "$1="* ]] && { printf '%s' "${f#*=}"; return; }; done; }
# repos/<owner>/<repo>/<path>, with {owner}/{repo} as ship.sh writes it or owner/repo as queue.sh does.
path="${endpoint#repos/}" path="${path#*/}" path="${path#*/}"

case "$method $path" in
  "GET actions/runs?branch="*)
    branch="${path#*branch=}" branch="${branch%%&*}" sha="${path#*head_sha=}" sha="${sha%%&*}"
    id="$RANDOM$RANDOM$$"
    printf '%s %s\n' "$branch" "$sha" > "$state/runs/$id"
    if [[ -f "$state/drop-lock-on-validate" && -d "$state/refs/heads/ship-lock" ]]; then
      for lock in "$state"/refs/heads/ship-lock/*; do [[ -f "$lock" ]] && rm -f "$lock" && echo "- refs/heads/ship-lock/${lock##*/} (taken)" >> "$state/refs.log"; done
    fi
    echo "$id" ;;
  "GET actions/runs?"*) ;;
  "GET actions/runs/"*/jobs*)
    id="${path#actions/runs/}" id="${id%%/*}"
    [[ "$id" == 777 && -d "$state/ship-run" ]] || exit 0
    if [[ "$filter" == *steps* ]]; then echo "9001 $(next "$state/ship-run/steps" 2>/dev/null)"; else echo 9001; fi ;;
  "GET actions/runs/"*)
    id="${path#actions/runs/}"
    if [[ -f "$state/runs/$id" ]]; then
      read -r branch _ < "$state/runs/$id"
      while IFS= read -r pattern; do
        # shellcheck disable=SC2053 # a glob pattern on purpose
        [[ -n "$pattern" && "$branch" == $pattern ]] && { echo failure; exit 0; }
      done < <(cat "$state/fail" 2>/dev/null)
      if [[ -f "$state/cancel" ]]; then
        if [[ -f "$state/cancel-by-train" ]]; then
          mkdir -p "$state/refs/heads/ship-train/1-1-1/paused"
          echo 0 > "$state/refs/heads/ship-train/1-1-1/paused/$id-1"
        fi
        echo cancelled
        exit 0
      fi
      echo success
    elif [[ "$id" == 777 && -f "$state/ship-run/states" ]]; then
      echo "$(next "$state/ship-run/states") https://github.com/owner/repo/actions/runs/777"
    elif [[ -f "$state/gh-runs/$id" ]]; then
      read -r status attempt title < "$state/gh-runs/$id"
      if [[ "$filter" == *display_title* ]]; then echo "$title"; else echo "$status $attempt"; fi
    else
      fail_with 404 "Not Found"
    fi ;;
  "GET actions/jobs/9001/logs") cat "$state/ship-run/log" 2>/dev/null ;;
  "GET actions/workflows/ship.yml/runs"*) cat "$state/ship-run/listed" 2>/dev/null ;;
  "GET actions/workflows/"*) ;;
  "GET git/matching-refs/"*)
    prefix="${path#git/matching-refs/}"
    (cd "$state" && find "refs/${prefix%/}" -type f 2>/dev/null | sort) ;;
  "GET git/ref/"*)
    target="$state/refs/${path#git/ref/}"
    [[ -f "$target" ]] || fail_with 404 "Not Found"
    cat "$target" ;;
  "POST git/refs")
    ref="$(field ref)" sha="$(field sha)"
    [[ -f "$state/refuse-beats" && "$ref" == refs/heads/ship-beat/* ]] && fail_with 403 "Resource not accessible"
    mkdir -p "$(dirname -- "$state/$ref")"
    (set -o noclobber; printf '%s\n' "$sha" > "$state/$ref") 2>/dev/null || fail_with 422 "Reference already exists"
    echo "+ $ref" >> "$state/refs.log" ;;
  "DELETE git/refs/"*)
    target="$state/refs/${path#git/refs/}"
    [[ -f "$target" ]] || fail_with 422 "Reference does not exist"
    rm -f "$target"
    echo "- refs/${path#git/refs/}" >> "$state/refs.log" ;;
  *) fail_with 400 "fake gh: unhandled $method $path" ;;
esac
