#!/usr/bin/env bash
# Ships HEAD: codex/<topic> branch -> Validate -> fast-forward main (only when main is its ancestor) -> live images.
# One queue for main: every ship, from this computer or from GitHub, waits its turn in the GitHub queue of the Ship workflow
# (.github/ship/queue.sh: ship-queue/* tickets, ship-lock/* lock refs), so two ships never race for main.
# By default this script runs check:fast, pushes codex/<topic>, dispatches the Ship workflow (.github/workflows/ship.yml) for
# that commit, follows the run to its end and prints the run's result lines (the same lines as below; SKILL.md). Ship runs that
# wait in the queue together go as one train (.github/ship/train.sh); SHIP_TRAIN=0 asks the run to ship alone (train=false).
# Local fallback, only when the dispatch is refused (gh cannot reach GitHub, no permission) or SHIP_LOCAL=1: the ship runs
# here. A lock shared by every worktree of this repository orders the local ships; the ship that holds it then takes the
# GitHub queue's lock too (queue.sh, a local ticket with a heartbeat) before it touches main. Holding both, a ship whose main
# moved merges origin/main, validates that merge and pushes it; no other ship can move main meanwhile.
# Train (local fallback): ships that wait for the local lock with a validated commit register in a queue beside it. The ship
# that gets the lock takes the waiting ones along: one commit merges origin/main with all of them, one Validate, one push to
# main, one deploy, and every ship prints its own live line. A conflict, a red Validate or a stopped ship disbands the train
# and every ship goes on alone as before. SHIP_TRAIN=0 ships alone.
# Read-only on the server (docker inspect). Usage: ship.sh [topic]
set -u
# The address is not in this public repository (.claude/scripts/live-host.sh); without one only the live wait below stops.
host="$(bash "$(dirname -- "${BASH_SOURCE[0]}")/../../scripts/live-host.sh" 2>/dev/null)" || host=""
# Default: the read-only ravencia-ro login (key without passphrase, forced command on the server).
# RAVENCIA_SSH_KEY picks another key; another RAVENCIA_SSH_HOST without a key uses the Windows ssh-agent,
# which only Windows OpenSSH can reach (the request then runs through the same ravencia-ro command).
# A stalled connection ends instead of blocking the live wait (15 s to connect, 30 s without an answer).
alive=(-o ConnectTimeout=15 -o ServerAliveInterval=10 -o ServerAliveCountMax=3)
if [ -n "${RAVENCIA_SSH_KEY:-}" ] || [[ "$host" == ravencia-ro@* ]]; then
  sshx=(ssh -i "${RAVENCIA_SSH_KEY:-$HOME/.ssh/ravencia_ro}" -o IdentitiesOnly=yes -o BatchMode=yes "${alive[@]}")
elif [ -x /c/Windows/System32/OpenSSH/ssh.exe ]; then sshx=(/c/Windows/System32/OpenSSH/ssh.exe -o BatchMode=yes "${alive[@]}")
else sshx=(ssh -o BatchMode=yes "${alive[@]}"); fi
topic="${1:-$(git rev-parse --abbrev-ref HEAD)}"
branch="codex/${topic#codex/}"
common_dir="$(git rev-parse --path-format=absolute --git-common-dir)"
lock="$common_dir/ship.lock"
lock_stale_min=60
# The waiting ships of the train: one directory each (branch, sha, a heartbeat; boarded, result or solo when set).
queue="$common_dir/ship.queue"
poll="${SHIP_POLL_SECONDS:-15}"
validate_poll="${SHIP_VALIDATE_POLL_SECONDS:-30}"
train_on="${SHIP_TRAIN:-1}"
train_max="${SHIP_TRAIN_MAX:-5}"
ship_id="$(date -u +%Y%m%dT%H%M%SZ)-$$-$RANDOM"
# The GitHub queue's script, from this script's own checkout.
queue_sh="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../../.." && pwd -P)/.github/ship/queue.sh"
run_poll="${SHIP_RUN_POLL_SECONDS:-30}"
full=$(git rev-parse HEAD)
echo "sha=$full branch=$branch"

if ! git diff --quiet || ! git diff --cached --quiet; then echo "uncommitted changes: commit first"; exit 1; fi

# Before every push: the quick source checks of Validate's frontend job (npm run check:fast, about two seconds: size, CSS
# counts, platform branches, release notes, api-types.ts, layout exceptions, test code in the source). A failure is printed
# and nothing is pushed: it would only come back red from CI half an hour later. A checkout without the web's packages
# (node_modules, see .claude/scripts/link-web-deps.sh) skips it and says so; Validate runs every check anyway.
fast_check() {
  local web
  web="$(git rev-parse --show-toplevel)/src/MarketplaceHub.Web"
  if [[ ! -d "$web/node_modules" ]]; then
    echo "check:fast skipped: no node_modules in src/MarketplaceHub.Web (bash .claude/scripts/link-web-deps.sh)"
    return 0
  fi
  (cd "$web" && node scripts/check-fast.mjs) && return 0
  echo "not pushed: check:fast failed (above); fix it, commit and ship again"
  return 1
}

# Pushes $full to the codex branch and waits for its Validate run. Returns the run's exit status.
# Many ships poll GitHub at once and share one API rate limit, so it asks the REST API directly, once every 30 s
# (`gh run list` / `gh run watch` also fetch the workflow list on every call), and a poll that fails on an API error
# is retried instead of being taken for a failed Validate.
# validate [<sha> <branch> [nofast]]: another commit and branch (the train's); nofast leaves out check:fast, which reads this
# worktree, not that commit.
validate() {
  [[ "${3:-}" == nofast ]] || fast_check || return 1
  local sha="${1:-$full}" ref="${2:-$branch}"
  git push -q origin "$sha:refs/heads/$ref" || { echo "push to $ref failed"; return 1; }
  local id="" status conclusion="" out
  # On an API error gh prints the error body to stdout, so only a well-formed answer counts.
  for _ in $(seq 1 20); do
    out=$(gh api "repos/{owner}/{repo}/actions/runs?branch=$ref&head_sha=$sha&per_page=10" \
      -q '.workflow_runs[] | select(.name=="Validate") | .id' 2>/dev/null) && id=$(echo "$out" | head -1)
    [[ "$id" =~ ^[0-9]+$ ]] && break
    id=""
    # GitHub's filtered index (branch=/head_sha=) can lag by 30+ minutes for new branches while the unfiltered list
    # already shows the run: fall back to it and match name, full sha and branch on the client. Only characters that
    # are safe inside a jq string are interpolated.
    if [[ "$sha" =~ ^[0-9a-f]{40}$ && "$ref" =~ ^[A-Za-z0-9/_.-]+$ ]]; then
      out=$(gh api "repos/{owner}/{repo}/actions/runs?per_page=50" \
        -q ".workflow_runs[] | select(.name==\"Validate\" and .head_sha==\"$sha\" and .head_branch==\"$ref\") | .id" 2>/dev/null) \
        && id=$(echo "$out" | head -1)
      [[ "$id" =~ ^[0-9]+$ ]] && break
      id=""
    fi
    sleep "${validate_poll:-30}"
  done
  [ -z "$id" ] && { echo "validate run not found"; return 1; }
  # Up to 90 minutes.
  for _ in $(seq 1 180); do
    out=$(gh api "repos/{owner}/{repo}/actions/runs/$id" -q 'select(.status=="completed") | .conclusion' 2>/dev/null) \
      && [[ "$out" =~ ^[a-z_]+$ ]] && { conclusion=$out; break; }
    sleep "${validate_poll:-30}"
  done
  [ "$conclusion" = "success" ] && status=0 || status=1
  echo "validate=$status${conclusion:+ ($conclusion)}"
  [ -z "$conclusion" ] && { echo "validate result unknown: no answer from GitHub"; return 1; }
  [ "$status" = "0" ] && return 0
  gh run view "$id" --log-failed 2>/dev/null | grep -E "FAIL |AssertionError|\[FAIL\]| error |Error Message" | head -20
  return 1
}

held=""
entry=""        # this ship's queue entry while it waits for the lock
solo=""         # set after a disbanded train: this ship goes alone and takes nobody along
no_rerun=""     # a ship shipped by another's train leaves the deploy rerun to that ship
boarded=()      # the queue entries of the ships this one took along
keep_pid=""     # the loop that keeps the held local lock fresh
beat_pid=""     # the GitHub queue heartbeat of this ship's ticket
ticket_file="$common_dir/ship-ticket-$ship_id"
# On any exit: ships taken along whose train did not end hear that it disbanded; the local lock, the GitHub queue ticket and
# lock, and this ship's entry go.
release() {
  local e
  if [ -n "$held" ]; then
    for e in "${boarded[@]}"; do [[ -d "$e" && ! -f "$e/result" ]] && answer "$e" disband - "the ship that took it along stopped"; done
    boarded=()
    stop_bg "$keep_pid"
    keep_pid=""
    rm -rf "$lock"
  fi
  held=""
  github_unlock
}
leave_queue() { [[ -n "$entry" ]] && rm -rf "$entry"; entry=""; }
# stop_bg <pid>: stops a background loop of this script (nothing when the pid is empty).
stop_bg() {
  [[ -n "$1" ]] || return 0
  kill "$1" 2>/dev/null
  wait "$1" 2>/dev/null
  return 0
}
trap 'release; leave_queue' EXIT
trap 'release; leave_queue; exit 130' INT TERM

# The GitHub queue (.github/ship/queue.sh), the lock the Ship workflow takes as well: a local ticket (run id 0) with a
# heartbeat while this script lives. Returns 0 holding it; on a failure queue.sh prints the "not pushed: …" line.
github_lock() {
  export SHIP_QUEUE_LOCAL=1 SHIP_TICKET_FILE="$ticket_file"
  if [[ -z "${GH_REPO:-}" ]]; then
    GH_REPO="$(gh repo view --json nameWithOwner --jq .nameWithOwner 2>/dev/null)"
    export GH_REPO
  fi
  [[ "$GH_REPO" =~ ^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$ ]] || { echo "not pushed: the GitHub repository could not be read for the ship queue"; return 1; }
  rm -f "$ticket_file.stop"
  bash "$queue_sh" enter || return 1
  # Its output is this ship's: a heartbeat that keeps failing is said here.
  bash "$queue_sh" beat "$$" &
  beat_pid=$!
  bash "$queue_sh" wait
}
# The heartbeat stops through its stop file (queue.sh beat): the loop removes a heartbeat it made after the file appeared,
# so no ship-beat ref outlives it; it ends within a second or one GitHub call (killed after 30 s). Then leave drops the
# ticket, the lock ref and every heartbeat ref.
github_unlock() {
  if [[ -n "$beat_pid" ]]; then
    touch "$ticket_file.stop"
    for _ in $(seq 1 60); do kill -0 "$beat_pid" 2>/dev/null || break; sleep 0.5; done
    stop_bg "$beat_pid"
    beat_pid=""
  fi
  [[ -f "$ticket_file" ]] && SHIP_QUEUE_LOCAL=1 SHIP_TICKET_FILE="$ticket_file" bash "$queue_sh" leave
  rm -f "$ticket_file.stop"
  return 0
}
# Right before a push to main: this ship's GitHub lock ref is still there and still ours. A ship whose heartbeat stopped for
# ten minutes (the computer slept, the network was down) may have lost it to a Ship run; on a doubt nothing is pushed.
github_lock_held() {
  SHIP_QUEUE_LOCAL=1 SHIP_TICKET_FILE="$ticket_file" bash "$queue_sh" held && return 0
  echo "not pushed: lost the ship lock (another ship took it)"
  return 1
}
# Before the local fallback enters the GitHub queue it waits until no Ship run is queued or running (runs older than the
# job's 350-minute limit are left out): a Ship run that started from an older main has a queue.sh that does not know a local
# ticket and would remove it as stale.
wait_ship_runs_idle() {
  local out id created now ids start said_at=0 unread=0
  start="$(date -u +%s)"
  while true; do
    if out="$(gh run list --workflow ship.yml -L 50 --json status,databaseId,createdAt \
        --jq '.[] | select(.status != "completed") | "\(.databaseId) \(.createdAt)"' 2>/dev/null)"; then
      unread=0 ids="" now="$(date -u +%s)"
      while read -r id created; do
        [[ "$id" =~ ^[0-9]+$ ]] || continue
        created="$(date -u -d "$created" +%s 2>/dev/null)" || continue
        ((now - created > ${SHIP_RUN_MAX_AGE_MINUTES:-350} * 60)) && continue
        ids+=" $id"
      done <<<"$out"
      [[ -z "$ids" ]] && return 0
      if (($(date -u +%s) - said_at >= 300)); then echo "waiting for Ship runs to finish before the GitHub queue:$ids"; said_at="$(date -u +%s)"; fi
    else
      unread=$((unread + 1))
      ((unread >= 3)) && { echo "not pushed: the Ship runs could not be listed (GitHub API)"; return 1; }
    fi
    if (($(date -u +%s) - start >= ${SHIP_IDLE_MAX_MINUTES:-240} * 60)); then
      echo "not pushed: waited $((($(date -u +%s) - start) / 60)) min for Ship runs to finish; ship again"
      return 1
    fi
    sleep "${SHIP_IDLE_POLL_SECONDS:-30}"
  done
}
# While this ship holds the local lock (also while it waits in the GitHub queue, which can take long), the lock's time is
# renewed every minute, so the 60-minute takeover never takes a lock whose ship still runs.
keep_lock() {
  while kill -0 "$1" 2>/dev/null && [[ "$(cat "$lock/id" 2>/dev/null)" == "$ship_id" ]]; do
    touch "$lock"
    sleep "${SHIP_KEEP_SECONDS:-60}"
  done
}

# Writes a queue entry's result in one rename, so the waiting ship never reads half of it.
answer() {
  local e="$1"
  shift
  printf '%s\n' "$*" > "$e/result.tmp" && mv -f "$e/result.tmp" "$e/result"
}

# Waits for the lock in the queue. Returns 0 holding the lock, 2 when another ship's train took this commit to main (full is
# then the train's commit). A train that disbanded leaves this ship waiting again, alone (solo).
acquire() {
  local waited=0 conductor kind sha rest
  mkdir -p "$queue"
  entry="$queue/$ship_id"
  mkdir "$entry"
  printf '%s\n' "$branch" > "$entry/branch"
  printf '%s\n' "$full" > "$entry/sha"
  [[ "$train_on" == 1 ]] || : > "$entry/solo"   # SHIP_TRAIN=0: never taken along either
  while true; do
    touch "$entry/alive"
    if [[ -f "$entry/result" ]]; then
      read -r kind sha rest < "$entry/result"
      if [[ "$kind" == pushed && "$sha" =~ ^[0-9a-f]{40}$ ]]; then
        echo "train: $(cat "$entry/boarded" 2>/dev/null | cut -d' ' -f2-) took this commit along"
        full="$sha"
        no_rerun=1
        echo "sha=$full"
        echo "pushed (train: $rest)"
        leave_queue
        return 2
      fi
      echo "train disbanded ($rest): shipping alone"
      solo=1
      rm -f "$entry/boarded" "$entry/result"
      : > "$entry/solo"
      continue
    fi
    if [[ -f "$entry/boarded" ]]; then
      # Taken along: wait for the answer. A conductor that no longer holds the lock without answering has stopped.
      conductor="$(cut -d' ' -f1 < "$entry/boarded")"
      if [[ "$(cat "$lock/id" 2>/dev/null)" != "$conductor" && ! -f "$entry/result" ]]; then
        echo "train: the ship that took this one along stopped; waiting for the lock again"
        rm -f "$entry/boarded"
      fi
      sleep "$poll"
      continue
    fi
    if mkdir "$lock" 2>/dev/null; then
      held=1
      printf '%s\n' "$ship_id" > "$lock/id"
      echo "$branch $(date -u +%FT%TZ)" > "$lock/owner"
      keep_lock "$$" > /dev/null 2>&1 &
      keep_pid=$!
      leave_queue
      return 0
    fi
    if [ -n "$(find "$lock" -maxdepth 0 -mmin +"$lock_stale_min" 2>/dev/null)" ]; then
      echo "removing stale ship lock: $(cat "$lock/owner" 2>/dev/null)"
      rm -rf "$lock"
      continue
    fi
    [ $((waited % 300)) -lt "$poll" ] && echo "waiting for ship lock: $(cat "$lock/owner" 2>/dev/null)"
    sleep "$poll"
    waited=$((waited + poll))
  done
}

# Tells every ship taken along that the train disbanded; they wait for the lock again and ship alone.
disband() {
  local e
  echo "train disbanded ($1): every ship goes on alone"
  for e in "${boarded[@]}"; do [[ -d "$e" ]] && answer "$e" disband - "$1"; done
  boarded=()
  solo=1
}

# The train, holding the lock with origin/main fetched: the other waiting ships (validated, alive, not alone after a disbanded
# train; at most SHIP_TRAIN_MAX, oldest first) are taken along. One commit with origin/main and every ship's commit as parents
# (the tree of merging them in turn, git merge-tree: nothing is checked out) is validated on its own codex/train-* branch and
# pushed to main. Returns 0 when the train reached main (full is its commit), 1 when there was nobody to take along or the
# train disbanded (this ship goes on alone), 3 when main moved outside ship or the push failed (this ship stops as before).
train() {
  [[ "$train_on" == 1 && -z "$solo" && -d "$queue" ]] || return 1
  local e sha tree tip current train_sha train_branch names="$branch" parents=() status
  # An entry whose heartbeat stopped an hour ago belongs to a ship that was killed without its exit trap: drop it.
  for e in "$queue"/*; do
    [[ -d "$e" && -z "$(find "$e/alive" -mmin -60 2>/dev/null)" && -n "$(find "$e" -maxdepth 0 -mmin +60 2>/dev/null)" ]] && rm -rf "$e"
  done
  for e in "$queue"/*; do
    [[ -d "$e" && -f "$e/sha" && ! -f "$e/boarded" && ! -f "$e/result" && ! -f "$e/solo" ]] || continue
    [[ -n "$(find "$e/alive" -mmin -2 2>/dev/null)" ]] || continue
    sha="$(cat "$e/sha")"
    [[ "$sha" =~ ^[0-9a-f]{40}$ ]] || continue
    git cat-file -e "$sha^{commit}" 2>/dev/null || continue
    ((${#boarded[@]} < train_max)) || break
    printf '%s %s\n' "$ship_id" "$branch" > "$e/boarded"
    boarded+=("$e")
  done
  ((${#boarded[@]})) || return 1
  for e in "${boarded[@]}"; do names+=" $(cat "$e/branch")"; done
  echo "train: $names"
  tip="$(git rev-parse origin/main)"
  current="$tip"
  tree="$(git rev-parse "$tip^{tree}")"
  for sha in "$full" $(for e in "${boarded[@]}"; do cat "$e/sha"; done); do
    git merge-base --is-ancestor "$sha" "$current" && continue
    if ! tree="$(git merge-tree --write-tree --no-messages "$current" "$sha" 2>/dev/null)"; then
      disband "merging $sha conflicts"
      return 1
    fi
    tree="$(head -n 1 <<<"$tree")"
    current="$(git commit-tree "$tree" -p "$current" -p "$sha" -m "train step")" || { disband "git commit-tree failed"; return 1; }
    parents+=(-p "$sha")
  done
  ((${#parents[@]})) || { disband "nothing new to merge"; return 1; }
  train_sha="$(git commit-tree "$tree" -p "$tip" "${parents[@]}" -m "Ship train: $names")" || { disband "git commit-tree failed"; return 1; }
  train_branch="codex/train-$(tr '/' '-' <<<"${branch#codex/}")-$(date -u +%Y%m%d%H%M%S)"
  echo "train: sha=$train_sha branch=$train_branch"
  validate "$train_sha" "$train_branch" nofast || { disband "the train failed Validate"; return 1; }
  for e in "${boarded[@]}"; do
    [[ -d "$e" && -n "$(find "$e/alive" -mmin -2 2>/dev/null)" ]] || { disband "$(cat "$e/branch" 2>/dev/null || echo a ship) stopped"; return 1; }
  done
  git fetch -q origin main
  if ! github_lock_held; then
    disband "lost the ship lock"
    return 3
  fi
  if ! git merge-base --is-ancestor origin/main "$train_sha"; then
    disband "main moved outside ship"
    echo "not pushed: main moved outside ship"
    git log --oneline -3 origin/main
    return 3
  fi
  git push -q origin "$train_sha:refs/heads/main"
  status=$?
  if ((status != 0)); then disband "the push to main failed"; echo "not pushed"; return 3; fi
  for e in "${boarded[@]}"; do answer "$e" pushed "$train_sha" "$names"; done
  boarded=()
  full="$train_sha"
  echo "sha=$full"
  echo "pushed (train: $names)"
  return 0
}

# Files generated from other sources. A merge with main that conflicts in nothing else is finished by generating them again
# from the merged sources instead of stopping the ship: two branches that each add an endpoint or a service conflict there
# every time, both sides already passed Validate, and the merge is validated again before it reaches main. Any other
# conflict stops the ship as before. openapi.v1.json and the service snapshot come from the test project (a build and one
# filtered test run), api-types.ts from openapi.v1.json (node only, no packages), so it follows a regenerated contract.
generated_files=(
  tests/MarketplaceHub.Application.Tests/ApiContract/openapi.v1.json
  tests/MarketplaceHub.Application.Tests/ServiceRegistrations.snapshot.txt
  src/MarketplaceHub.Web/src/shared/api/generated/api-types.ts
)
# One filtered test run with its update switch on; its log is shown only when it fails.
regen_test() {
  local log status=0
  log="$(mktemp)"
  (cd "$(git rev-parse --show-toplevel)" && env "$1=1" dotnet test tests/MarketplaceHub.Application.Tests --filter "$2" -m:1) > "$log" 2>&1 || status=$?
  ((status == 0)) || tail -20 "$log"
  rm -f "$log"
  return "$status"
}
regen_openapi() { regen_test MARKETPLACEHUB_UPDATE_OPENAPI "FullyQualifiedName~ApiOpenApiDocumentTests.TheContractFileIsTheGeneratedDocument"; }
regen_service_snapshot() { regen_test MARKETPLACEHUB_UPDATE_SERVICE_SNAPSHOT "FullyQualifiedName~ServiceRegistrationSnapshotTests"; }
regen_api_types() { (cd "$(git rev-parse --show-toplevel)" && node src/MarketplaceHub.Web/scripts/generate-api-types.mjs > /dev/null); }

# Merges origin/main into HEAD. Returns 0 with the merge committed, 1 with the merge aborted and the reason printed.
merge_main() {
  git merge --no-edit -q origin/main && return 0
  local conflicted=() regenerated=() file known need_openapi="" need_services="" need_types=""
  mapfile -t conflicted < <(git diff --name-only --diff-filter=U)
  if ((${#conflicted[@]} == 0)); then
    git merge --abort 2> /dev/null
    echo "not pushed: the merge with main failed, merge it by hand and ship again"
    return 1
  fi
  for file in "${conflicted[@]}"; do
    for known in "${generated_files[@]}"; do [[ "$file" == "$known" ]] && continue 2; done
    git merge --abort
    echo "not pushed: merge conflict with main, resolve it and ship again"
    return 1
  done
  echo "merge conflict only in generated files, generating them again: ${conflicted[*]}"
  for file in "${conflicted[@]}"; do
    case "$file" in
      */openapi.v1.json) need_openapi=1 need_types=1 ;;
      */ServiceRegistrations.snapshot.txt) need_services=1 ;;
      */api-types.ts) need_types=1 ;;
    esac
  done
  [[ -n "$need_openapi" ]] && regenerated+=("${generated_files[0]}")
  [[ -n "$need_services" ]] && regenerated+=("${generated_files[1]}")
  [[ -n "$need_types" ]] && regenerated+=("${generated_files[2]}")
  if { [[ -z "$need_openapi" ]] || regen_openapi; } && { [[ -z "$need_services" ]] || regen_service_snapshot; } \
    && { [[ -z "$need_types" ]] || regen_api_types; } && git add -- "${regenerated[@]}" \
    && [[ -z "$(git diff --name-only --diff-filter=U)" ]] \
    && ! (cd "$(git rev-parse --show-toplevel)" && grep -qE '^(<<<<<<<|>>>>>>>)( |$)' -- "${regenerated[@]}") \
    && git commit --no-edit -q; then
    echo "merge finished, generated again: ${regenerated[*]}"
    return 0
  fi
  git merge --abort
  echo "not pushed: generating ${regenerated[*]} again failed, resolve the merge by hand and ship again"
  return 1
}

# Default: the Ship workflow ships this commit and this script follows it. The run queues for main in the GitHub queue while
# its Validate runs, goes in one train with the ships waiting beside it (or alone: merges a moved main and validates that
# merge), pushes main only when main is its ancestor, waits for Deploy and the live images: the same rules as the local path
# below. Its result lines are read from the run's log at the end.
ship_topic="${branch#codex/}"
# A Ship run's log has "<time> <text>" lines. Only lines that begin with a result line's words pass, so the step scripts
# GitHub echoes (colour codes first), its own markers and anything else never do.
result_pattern='^(sha=|validate|train|failed job: |waiting for ship lock: |ship lock: |ship ticket|removing stale |main moved|main has not moved|not pushed|pushed|not shipped|dry run|deploy|images: |live: |live \(deploy verified|live check |not live yet|web-only release: |the release )'
run_lines() {
  sed -e 's/^\xEF\xBB\xBF//' -e 's/\r$//' -e 's/^[0-9]\{4\}-[0-9][0-9]-[0-9][0-9]T[0-9:.]*Z \{0,1\}//' "$1" | grep -E "$result_pattern" || true
}

# failing_lines <validate run id>: the failing tests in the logs of its failed jobs. A Ship run stops at the first job that failed, so its
# Validate can still be ending when it is read; `--log-failed` refuses such a run, the log of a job that ended is there. That is the whole
# job's log: read without the lines of passed checks and echoed scripts, up to its first error, whose last lines always follow (a word like
# "error" also stands in lines that say nothing).
failing_lines() {
  local found jobs job log words="FAIL |AssertionError|\[FAIL\]| error |Error Message"
  found="$(gh run view "$1" --log-failed 2>/dev/null | grep -E "$words" | head -20)"
  if [[ -z "$found" ]]; then
    jobs="$(gh api "repos/{owner}/{repo}/actions/runs/$1/jobs?per_page=100" \
      --jq '[.jobs[] | select(.conclusion == "failure" and .name != "gate") | .id][:4][]' 2>/dev/null)" || jobs=""
    for job in $jobs; do
      [[ "$job" =~ ^[0-9]+$ ]] || continue
      # Newer gh versions refuse a log with colour codes unless told otherwise; older ones do not know the option.
      log="$(gh api --allow-escape-sequences "repos/{owner}/{repo}/actions/jobs/$job/logs" 2>/dev/null)" \
        || log="$(gh api "repos/{owner}/{repo}/actions/jobs/$job/logs" 2>/dev/null)" || continue
      log="$(sed -e 's/^[0-9]\{4\}-[0-9][0-9]-[0-9][0-9]T[0-9:.]*Z \{0,1\}//' -e '/^  ok   /d' -e '/^\x1b\[36;1m/d' -e '/^##\[error\]/q' <<<"$log")"
      found+="$({ grep -E "$words" <<<"$log" | head -10; tail -n 5 <<<"$log"; } | awk '!seen[$0]++')"$'\n'
    done
  fi
  sed '/^$/d' <<<"$found" | head -60
}

# report_run <run id> <conclusion> <log file, may be empty>: prints the run's result lines and, when the run ended without
# one that explains it, a last line of the same kind. Returns 0 only when the commit is live.
report_run() {
  local id="$1" conclusion="$2" log="$3" lines="" vid
  [[ -s "$log" ]] && lines="$(run_lines "$log")"
  [[ -n "$lines" ]] && printf '%s\n' "$lines"
  if [[ "$conclusion" == success ]]; then
    grep -qE '^live(: | \(deploy verified)' <<<"$lines" && return 0
    if [[ -z "$lines" ]]; then echo "live: ship run $id succeeded (its log could not be read)"; return 0; fi
    echo "not live yet: ship run $id succeeded without a live line"
    return 1
  fi
  if grep -q '^validate=1' <<<"$lines"; then
    # The failing tests, as the local path prints them: from the Validate run the Ship run named.
    vid="$(sed -n 's/^validate run: \([0-9][0-9]*\)$/\1/p' <<<"$lines" | tail -1)"
    [[ -n "$vid" ]] && failing_lines "$vid"
    return 1
  fi
  grep -qE '^(not pushed|not shipped|not live yet|validate result unknown|validate run not found)' <<<"$lines" && return 1
  if grep -q '^pushed' <<<"$lines"; then echo "not live yet: ship run $id ended $conclusion after the push"
  else echo "not pushed: ship run $id ended $conclusion"; fi
  return 1
}

# find_ship_run <dispatch epoch>: the Ship run of this dispatch when gh did not name it: the earliest workflow_dispatch run
# titled "Ship <topic>" created at or after the dispatch (SHIP_RUN_SKEW_SECONDS, 10, of clock difference allowed), so an
# earlier run of the same topic is never followed.
find_ship_run() {
  local started="$1" out id created best="" best_created=""
  [[ "$ship_topic" =~ ^[A-Za-z0-9][A-Za-z0-9._/-]*$ ]] || return 1
  for _ in $(seq 1 "${SHIP_RUN_FIND_TRIES:-20}"); do
    out="$(gh api "repos/{owner}/{repo}/actions/workflows/ship.yml/runs?event=workflow_dispatch&branch=main&per_page=30" \
      --jq ".workflow_runs[] | select(.display_title == \"Ship $ship_topic\") | \"\(.id) \(.created_at)\"" 2>/dev/null)" || out=""
    while read -r id created; do
      [[ "$id" =~ ^[0-9]+$ ]] || continue
      created="$(date -u -d "$created" +%s 2>/dev/null)" || continue
      ((created >= started - ${SHIP_RUN_SKEW_SECONDS:-10})) || continue
      if [[ -z "$best" ]] || ((created < best_created)); then best="$id" best_created="$created"; fi
    done <<<"$out"
    [[ -n "$best" ]] && { echo "$best"; return 0; }
    sleep "${SHIP_RUN_FIND_POLL_SECONDS:-15}"
  done
  return 1
}

# follow_run <run id>: waits for the run (up to 380 minutes: its job may take 350 after waiting for a runner), says which
# step it is in, then reads the ship job's log and reports it.
follow_run() {
  local id="$1" line status="" conclusion="-" url said="" said_step="" job="" step tries="${SHIP_RUN_WAIT_TRIES:-760}" log
  for _ in $(seq 1 "$tries"); do
    line="$(gh api "repos/{owner}/{repo}/actions/runs/$id" --jq '"\(.status) \(.conclusion // "-") \(.html_url)"' 2>/dev/null)" || line=""
    read -r status conclusion url <<<"$line"
    if [[ ! "${status:-}" =~ ^[a-z_]+$ ]]; then sleep "$run_poll"; continue; fi
    [[ -z "$said" ]] && { echo "ship run: $id ${url:-}"; said=1; }
    [[ "$status" == completed ]] && break
    line="$(gh api "repos/{owner}/{repo}/actions/runs/$id/jobs" \
      --jq '.jobs[] | select(.name == "ship") | "\(.id) \([.steps[]? | select(.status == "in_progress") | .name][0] // "")"' 2>/dev/null | head -1)"
    read -r job step <<<"$line"
    if [[ -n "${step:-}" && "$step" != "$said_step" ]]; then echo "ship run step: $step"; said_step="$step"; fi
    sleep "$run_poll"
  done
  if [[ "$status" != completed ]]; then
    echo "not live yet: ship run $id is still ${status:-unread} after $((tries * run_poll / 60)) min; it goes on in Actions (gh run watch $id)"
    return 1
  fi
  [[ "$conclusion" =~ ^[a-z_]+$ ]] || conclusion=unknown
  log="$(mktemp)"
  for _ in 1 2 3; do
    [[ "$job" =~ ^[0-9]+$ ]] || job="$(gh api "repos/{owner}/{repo}/actions/runs/$id/jobs" --jq '.jobs[] | select(.name == "ship") | .id' 2>/dev/null | head -1)"
    if [[ "$job" =~ ^[0-9]+$ ]]; then
      gh api --allow-escape-sequences "repos/{owner}/{repo}/actions/jobs/$job/logs" > "$log" 2>/dev/null \
        || gh api "repos/{owner}/{repo}/actions/jobs/$job/logs" > "$log" 2>/dev/null || : > "$log"
      [[ -s "$log" ]] && break
    fi
    sleep "$run_poll"
  done
  report_run "$id" "$conclusion" "$log"
  status=$?
  rm -f "$log"
  return "$status"
}

# Pushes the branch (after check:fast) and dispatches the Ship workflow for this commit. Returns 0 when it is live, 1 when the
# ship failed, 3 when the dispatch was refused (the local fallback then ships).
ship_by_workflow() {
  local out started id alone=()
  fast_check || return 1
  git push -q origin "$full:refs/heads/$branch" || { echo "push to $branch failed"; return 1; }
  started="$(date -u +%s)"
  [[ "$train_on" == 1 ]] || alone=(-f train=false)
  if ! out="$(gh workflow run ship.yml --ref main -f "topic=$ship_topic" -f "sha=$full" "${alone[@]}" 2>&1)"; then
    echo "ship workflow unavailable: the dispatch was refused ($(tr '\n' ' ' <<<"$out" | cut -c1-200))"
    return 3
  fi
  # gh names the run when GitHub returns it (a run URL, or a "gh run view <id>" hint).
  id="$(grep -oE '(/actions/runs/|gh run view )[0-9]+' <<<"$out" | head -1 | grep -oE '[0-9]+$')"
  if [[ -z "$id" ]] && ! id="$(find_ship_run "$started")"; then
    echo "not pushed: ship run not found: the dispatch was accepted but no Ship run of $branch appeared; look in Actions → Ship before shipping again"
    return 1
  fi
  follow_run "$id"
}

if [[ "${SHIP_LOCAL:-0}" != 1 ]]; then
  ship_by_workflow
  status=$?
  ((status == 3)) || exit "$status"
  echo "local fallback: shipping from this computer, in the same GitHub queue"
fi
# Local fallback.
# 1. Validate the commit as it is, in parallel with other ships, so a failing test shows up without queueing.
validate || exit 1

# 2. Alone: merge a moved main, validate the merge, push.
ship_alone() {
  # Only main is needed here; a plain fetch also pulls the ~200 codex/** branches every ship.
  git fetch -q origin main
  if ! git merge-base --is-ancestor origin/main "$full"; then
    echo "main moved: merging origin/main"
    git log --oneline -3 origin/main
    merge_main || exit 1
    full=$(git rev-parse HEAD)
    echo "sha=$full"
    fast_check || exit 1
    git push -q origin "$full:refs/heads/$branch" || { echo "push to $branch failed"; exit 1; }
  fi
  # Every check, as for a train: a push of codex/<topic> leaves the heavy ones out (ci.yml, plan).
  local alone_branch
  alone_branch="codex/train-alone-$(tr '/' '-' <<<"${branch#codex/}")-$(date -u +%Y%m%d%H%M%S)"
  validate "$full" "$alone_branch" nofast
  status=$?
  git push -q origin --delete "$alone_branch" 2>/dev/null
  ((status == 0)) || { echo "not pushed: the release failed Validate"; exit 1; }
  git fetch -q origin main
  git merge-base --is-ancestor origin/main "$full" || { echo "not pushed: main moved outside ship"; git log --oneline -3 origin/main; exit 1; }
  github_lock_held || exit 1
  if git push -q origin "$full:refs/heads/main"; then echo "pushed"; else echo "not pushed"; exit 1; fi
}

# 3. Queue for main: alone, as the train that takes the other waiting ships along, or taken along by another's train. The
# ship that holds the local lock takes the GitHub queue's lock before it touches main.
acquire
if (($? != 2)); then
  wait_ship_runs_idle || exit 1
  git fetch -q origin main
  github_lock || exit 1
  git fetch -q origin main
  train
  status=$?
  ((status == 3)) && exit 1
  ((status == 0)) || ship_alone
  release
fi

# Live: caddy runs the commit, and api and worker run it too, or (a web-only release, deploy/scripts/fast-deploy.sh)
# they still run one release, every copy, whose distance to the commit is web-only (deploy/scripts/release-scope.sh).
# shellcheck source=/dev/null
source "$(git rev-parse --show-toplevel)/deploy/scripts/release-scope.sh"
is_live() {
  local edge api worker app_full short="${full:0:12}"
  read -r edge api worker _ <<<"$1"
  # A service running several copies (a rollover under way) is one comma-joined field: every copy must run the commit.
  all_new() { local image; [[ -n "$1" ]] || return 1; for image in ${1//,/ }; do [[ "$image" == *":manual-$short" ]] || return 1; done; }
  all_new "$edge" || return 1
  all_new "$api" && all_new "$worker" && return 0
  # Web-only: every api and worker copy must still run one and the same release (two workers are "x,x").
  same_image() { local image; for image in ${1//,/ } ${2//,/ }; do [[ "$image" == "${1%%,*}" ]] || return 1; done; }
  [[ "$api" == marketplacehub-app:manual-* && -n "$worker" ]] && same_image "$api" "$worker" || return 1
  api="${api%%,*}"
  app_full="$(git rev-parse --verify --quiet "${api##*:manual-}^{commit}")" || return 1
  web_only_change "$app_full" "$full" && echo "web-only release: api/worker keep ${api##*:manual-}"
}

# A failed Deploy run of this commit. The run's SSH connection from GitHub's runner to the server sometimes never gets
# through (Connection timed out on every attempt, on every runner deploy.yml tries); a rerun then goes through. The deploy
# workflow ends the run in its own step "SSH never connected" only when no connection was made, so nothing ran on the
# server: that failure, and only that, is rerun with `gh run rerun --failed`, at most once per ship. Any other failure (a
# migration rehearsal, a health check, a session that dropped after login) is only reported: the deploy may be running or
# must not run twice. The signal is read from the run's job/step list (`--json jobs`: names and conclusions, unmasked), never
# from log text: the log masks secret values inside words and `--log-failed` also prints each failed step's script source.
rerun_attempt=""  # run_attempt of the failed run that was rerun
failure_seen=""   # "<run id>:<attempt>" of the failure already reported
deploy_failure_check() {
  local line id status conclusion attempt steps
  [[ "$full" =~ ^[0-9a-f]{40}$ ]] || return 0
  # The run's title names the commit it deploys (deploy.yml run-name; head_sha can be a later one), as ship-actions.sh
  # covering_runs reads it; a manual run has no sha there and counts by its head_sha.
  line=$(gh api "repos/{owner}/{repo}/actions/workflows/deploy.yml/runs?branch=main&per_page=30" \
    -q '.workflow_runs[] | select((((.display_title // "") | capture("^Deploy (?<sha>[0-9a-f]{40})$") | .sha) // .head_sha)=="'"$full"'") | [.id,.status,(.conclusion // "-"),.run_attempt] | join(" ")' 2>/dev/null | head -1)
  read -r id status conclusion attempt <<<"$line"
  [[ "$id" =~ ^[0-9]+$ && "$attempt" =~ ^[0-9]+$ ]] || return 0
  [[ "$status" == completed && "$conclusion" == failure ]] || return 0
  [[ "$failure_seen" != "$id:$attempt" ]] || return 0
  steps=$(gh run view "$id" --attempt "$attempt" --json jobs --jq '.jobs[].steps[] | [.name, .conclusion] | join("|")' 2>/dev/null) || steps=""
  [[ -n "$steps" ]] || return 0   # the step list is not readable yet: look again on the next poll
  failure_seen="$id:$attempt"
  if [[ -n "$rerun_attempt" ]]; then
    echo "deploy rerun: run $id failed again (attempt $attempt); not rerun again"
  elif grep -qxF 'SSH never connected|failure' <<<"$steps" && [[ -n "${no_rerun:-}" ]]; then
    echo "deploy rerun: run $id left to the ship whose train took this commit along"
  elif grep -qxF 'SSH never connected|failure' <<<"$steps"; then
    rerun_attempt="$attempt"
    if gh run rerun "$id" --failed >/dev/null 2>&1; then
      echo "deploy rerun: run $id requested (the SSH connection to the server never got through; nothing ran there)"
    else
      echo "deploy rerun: run $id could not be requested"
    fi
  else
    echo "deploy failed: run $id is not an SSH connection failure; not rerun"
  fi
}

images=""
[ -n "$host" ] || { echo "not live yet: the live check cannot read the server address (.claude/scripts/live-host.sh)"; exit 1; }
for _ in $(seq 1 "${SHIP_LIVE_TRIES:-80}"); do
  images=$("${sshx[@]}" "$host" "ravencia-ro images" 2>/dev/null | tr '\n' ' ')
  is_live "$images" && { echo "live: $images"; exit 0; }
  deploy_failure_check
  sleep "${SHIP_LIVE_POLL_SECONDS:-30}"
done
echo "not live yet: $images"
exit 1
