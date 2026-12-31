#!/usr/bin/env bash
# The steps of the Ship workflow (.github/workflows/ship.yml), which ship.sh (.claude/skills/ship/ship.sh) dispatches and follows:
#   forward                         a push of ship/<topic> or ship-dry/<topic>: dispatches the workflow on main for that commit
#                                   (the ship itself only runs from main, where its secrets are) and removes the request branch
#   request                         the dispatch's inputs (topic, sha, dry_run, train): writes topic, branch, sha, dry_run,
#                                   train, queue_deadline and train_deadline to $GITHUB_OUTPUT
#   validate <sha> <branch>         waits for the Validate run of that commit on that branch: green or the ship stops
#   validate-release <sha>          a ship alone: pushes the commit to a codex/train-alone-* branch, where Validate runs every check
#                                   (a push of codex/<topic> leaves the heavy ones out), and waits for that run, at most until its
#                                   first job that failed for good (validate_look)
#   merge <sha> <branch>            main moved: merges origin/main into the branch (pushed unless a dry run); output sha
#   push-main <sha>                 pushes the commit to main only when main is its ancestor (not in a dry run)
#   deploy-wait <sha>               waits for the Deploy run that carries the commit; reruns it once when its SSH never
#                                   connected (not with SHIP_DEPLOY_RERUN=0: a ship a train took along leaves that to the train)
# The train (ships that wait together are validated and pushed once) is .github/ship/train.sh, which uses these steps.
# Run from a full clone of the repository (fetch-depth 0) whose origin pushes with SHIP_TOKEN: a push with the workflow's own
# GITHUB_TOKEN starts no Validate and no Deploy. Never force-pushes. Only in ship.sh's local path: check:fast before a push
# (ship.sh runs it before it dispatches; Validate runs it too) and
# generating openapi.v1.json, the service snapshot and api-types.ts again after a merge that conflicts only in them (such a
# merge stops here; SHIP_LOCAL=1 ship.sh does it).
set -u
# shellcheck source=.github/ship/common.sh
source "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)/common.sh"

validate_poll="${SHIP_VALIDATE_POLL_SECONDS:-30}"
deploy_poll="${SHIP_DEPLOY_POLL_SECONDS:-10}"

forward() {
  local ref="${REF:?}" sha="${PUSHED_SHA:-}" topic dry request status=0
  request="${ref#refs/heads/}"
  case "$ref" in
    refs/heads/ship/*) topic="${ref#refs/heads/ship/}"; dry=false ;;
    refs/heads/ship-dry/*) topic="${ref#refs/heads/ship-dry/}"; dry=true ;;
    *) say "not shipped: $ref is not a ship request"; return 1 ;;
  esac
  if ! valid_topic "$topic" || ! valid_sha "$sha"; then
    say "not shipped: bad request branch"
    status=1
  elif ship_api -X POST "repos/$(ship_repo)/actions/workflows/ship.yml/dispatches" -f ref=main \
      -f "inputs[topic]=$topic" -f "inputs[sha]=$sha" -f "inputs[dry_run]=$dry" >/dev/null; then
    say "ship requested on main: topic=$topic sha=$sha$([[ "$dry" == true ]] && echo " (dry run)")"
  else
    say "not shipped: the Ship workflow could not be started on main (GitHub API)"
    status=1
  fi
  # The request branch has done its job either way; only a name a topic may have is put into the API path.
  if valid_topic "$topic"; then
    ship_api -X DELETE "repos/$(ship_repo)/git/refs/heads/$request" >/dev/null && echo "request branch removed: $request"
  fi
  return "$status"
}

request() {
  local topic="${INPUT_TOPIC:-}" sha="${INPUT_SHA:-}" dry="${INPUT_DRY_RUN:-false}" train="${INPUT_TRAIN:-true}"
  topic="${topic#codex/}"
  valid_topic "$topic" || { say "not shipped: bad topic"; return 1; }
  [[ "$dry" == true ]] || dry=false
  [[ "$train" == false ]] || train=true
  local branch="codex/$topic" tip
  git fetch -q origin "+refs/heads/$branch:refs/remotes/origin/$branch" 2>/dev/null || { say "not shipped: no branch $branch"; return 1; }
  tip="$(git rev-parse "origin/$branch")"
  if [[ -n "$sha" ]]; then
    valid_sha "$sha" || { say "not shipped: bad sha"; return 1; }
    [[ "$sha" == "$tip" ]] || { say "not shipped: $sha is not the tip of $branch ($tip); push the branch and ask again"; return 1; }
  fi
  say "sha=$tip branch=$branch$([[ "$dry" == true ]] && echo " (dry run)")$([[ "$train" == false ]] && echo " (no train)")"
  out_kv topic "$topic"; out_kv branch "$branch"; out_kv sha "$tip"; out_kv dry_run "$dry"; out_kv train "$train"
  # The queue's share of the job's time (timeout-minutes 350), counted from here: after the lock one Validate (up to 90 min),
  # Deploy (60) and the live images (15) still have to fit, with a margin.
  out_kv queue_deadline "$(($(date +%s) + ${SHIP_QUEUE_BUDGET_MINUTES:-170} * 60))"
  # The last moment a train may start a Validate round: that round (90), Deploy (60) and the live images (15) must still fit.
  out_kv train_deadline "$(($(date +%s) + ${SHIP_TRAIN_BUDGET_MINUTES:-175} * 60))"
  # A real ship needs the push token and the read-only login; a dry run says what is missing and goes on. The workflow
  # passes whether each secret is set (HAS_*), not the secret.
  local missing=()
  [[ "${HAS_SHIP_TOKEN:-false}" == true ]] || missing+=(SHIP_TOKEN)
  [[ "${HAS_RO_KEY:-false}" == true ]] || missing+=(RAVENCIA_RO_SSH_KEY)
  [[ "${HAS_RO_HOSTS:-false}" == true ]] || missing+=(RAVENCIA_RO_KNOWN_HOSTS)
  if ((${#missing[@]})); then
    if [[ "$dry" == true ]]; then say "dry run: secret(s) not set: ${missing[*]} (environment ship, docs/CI-CD-DEPLOY.md)"
    else say "not shipped: secret(s) not set: ${missing[*]} (environment ship, docs/CI-CD-DEPLOY.md)"; return 1; fi
  fi
}

# The Validate run of <sha> on <branch>, as ship.sh finds it: the filtered list, then (its index can lag) the unfiltered one.
validate_run_id() {
  local sha="$1" ref="$2" out id
  out="$(ship_api "repos/$(ship_repo)/actions/runs?branch=$ref&head_sha=$sha&per_page=10")" \
    && id="$(jq -r '[.workflow_runs[] | select(.name=="Validate")][0].id // ""' <<<"$out")" \
    && [[ "$id" =~ ^[0-9]+$ ]] && { echo "$id"; return 0; }
  out="$(ship_api "repos/$(ship_repo)/actions/runs?per_page=50")" \
    && id="$(jq -r --arg sha "$sha" --arg ref "$ref" \
      '[.workflow_runs[] | select(.name=="Validate" and .head_sha==$sha and .head_branch==$ref)][0].id // ""' <<<"$out")" \
    && [[ "$id" =~ ^[0-9]+$ ]] && { echo "$id"; return 0; }
  return 1
}

# validate_pause <epoch the wait began> <seconds>: sleeps between two looks at a Validate. In the minutes in which one usually ends
# (3.5 to 7 after its push) it looks every 10 s, so a green run is not noticed up to half a minute late; before and after that
# every 30 s, because all ships share the hourly limit of the workflow's token (tests/ops/test-ship-actions-queue.sh counts).
validate_pause() {
  local took=$(($(date +%s) - $1)) pause="$2"
  if [[ "$pause" == 30 ]] && ((took >= 210 && took < 420)); then pause=10; fi
  sleep "$pause"
}

# validate <sha> <branch> [early]: with "early" (a run this ship started itself) a red run is not waited for to its end: validate_look.
validate() {
  local sha="$1" ref="$2" early="${3:-}" id="" conclusion="" began
  look_failed=""
  began="$(date +%s)"
  if ! valid_sha "$sha" || ! valid_topic "${ref#codex/}"; then say "validate result unknown: bad sha or branch"; return 1; fi
  for _ in $(seq 1 "${SHIP_VALIDATE_FIND_TRIES:-20}"); do
    id="$(validate_run_id "$sha" "$ref")" && break
    id=""
    sleep "$validate_poll"
  done
  [[ -n "$id" ]] || { say "validate run not found"; return 1; }
  echo "validate run: $id"
  # Up to 90 minutes.
  for _ in $(seq 1 "${SHIP_VALIDATE_WAIT_TRIES:-194}"); do
    if [[ "$early" == early ]]; then validate_look "$id" "$sha"; conclusion="$look_conclusion"
    else conclusion="$(run_conclusion "$id")" || conclusion=""; fi
    [[ -n "$conclusion" ]] && break
    validate_pause "$began" "$validate_poll"
  done
  [[ -n "$conclusion" ]] || { say "validate=1"; say "validate result unknown: no answer from GitHub"; return 1; }
  if [[ "$conclusion" == success ]]; then say "validate=0 ($conclusion)"; return 0; fi
  validate_red "$id" "$conclusion"
  return 1
}

# spare_branch_run <sha> <branch>: the full Validate of a ship that goes alone runs every check of the branch's own Validate on the same
# commit (or its merge with main), so the branch's one, still running a minute after the push, only takes the runners the full one waits
# for (40 at a time in the account: jobs waited up to 90 s, 31 Dec 2026). It is cancelled as the owner (SHIP_CANCEL_TOKEN; the job's own
# token only reads Actions). The run is the one of that sha: a later push to the branch keeps its own. Never fails: nothing depends on it.
spare_branch_run() {
  local id conclusion
  [[ -n "${SHIP_CANCEL_TOKEN:-}" ]] && valid_sha "$1" && valid_topic "${2#codex/}" || return 0
  id="$(validate_run_id "$1" "$2")" && conclusion="$(run_conclusion "$id")" && [[ -z "$conclusion" ]] || return 0
  GH_TOKEN="$SHIP_CANCEL_TOKEN" ship_api -X POST "repos/$(ship_repo)/actions/runs/$id/cancel" >/dev/null 2>&1 \
    && echo "validate: run $id of $2 cancelled, the release runs its checks too"
  return 0
}

# validate_release <sha> [<branch sha> <branch>]: the full Validate of a ship that goes alone; the branch's own one ends
# (spare_branch_run). The release branch is recorded as a train's is (train.sh, train_file), so
# `train.sh drop` in the step "Leave the queue" removes it and cancels a run that still goes on (after the lock was given back), also
# what is left of a run that was red early.
validate_release() {
  local sha="$1" ref="codex/train-alone-${GITHUB_RUN_ID:-0}-${GITHUB_RUN_ATTEMPT:-1}"
  valid_sha "$sha" || { say "validate result unknown: bad sha"; return 1; }
  printf '%s %s\n' "$sha" "$ref" > "${SHIP_TICKET_FILE:-${RUNNER_TEMP:-/tmp}/ship-ticket}.train"
  if ! git push -q origin "$sha:refs/heads/$ref"; then
    say "not pushed: the branch for the full Validate could not be pushed; ship again"
    return 1
  fi
  say "validate: every check on $ref"
  if [[ -n "${2:-}" ]]; then
    spare_branch_run "$2" "${3:-}"
    # A merge with a moved main went to the branch a moment ago and started a Validate of its own there.
    [[ "$sha" == "$2" ]] || { sleep "${SHIP_SPARE_WAIT_SECONDS:-10}"; spare_branch_run "$sha" "${3:-}"; }
  fi
  validate "$sha" "$ref" early
}

# run_conclusion <run id>: prints the run's conclusion once it completed, nothing while it runs; status 1 without an answer.
run_conclusion() {
  local out status conclusion
  out="$(ship_api "repos/$(ship_repo)/actions/runs/$1")" || return 1
  status="$(jq -r '.status // ""' <<<"$out")"
  [[ "$status" =~ ^[a-z_]+$ ]] || return 1
  [[ "$status" == completed ]] || return 0
  conclusion="$(jq -r '.conclusion // ""' <<<"$out")"
  [[ "$conclusion" =~ ^[a-z_]+$ ]] || return 1
  echo "$conclusion"
}

# counting_jobs <sha>: the jobs whose failure makes the Validate run of that commit red, one per line: what the job "gate" of its own
# ci.yml needs, without a job that may fail (a job-level continue-on-error, whatever its value). Read from the commit, because a ship
# can change ci.yml. A file it cannot read this way names no job, and then nothing stops a ship early.
counting_jobs() {
  git show "$1:.github/workflows/ci.yml" 2>/dev/null | awk '
    /^[^ #]/ { on = /^jobs:/; next }
    on && /^  [A-Za-z0-9_-]+:/ { job = $1; sub(/:.*/, "", job) }
    on && /^    continue-on-error:/ { may_fail[job] = 1 }
    on && job == "gate" && /^    needs: \[.*\]/ { needs = $0; sub(/^[^[]*\[/, "", needs); sub(/\].*/, "", needs) }
    END { count = split(needs, names, /[ ,]+/); for (n = 1; n <= count; n++) if (names[n] != "" && !(names[n] in may_fail)) print names[n] }'
}

# read_jobs <run id> <sha>: reads the run's jobs (GitHub's JSON on stdin). First line: "running", or "ask" when the run itself has to be
# asked: every job ended, the gate did, or the answer is not this run's list of jobs. While it runs, a line "<job id> <name>" follows for
# every job that failed for good, first one first: it completed with "failure" (a failed try inside a job that goes on is none, nor is a
# cancelled or skipped job), it counts (counting_jobs; a matrix job is called "<job> (<part>)"), and the run is on its first attempt (a
# rerun by hand can still turn it green).
read_jobs() {
  jq -r --argjson run "$1" --arg counting "$(counting_jobs "$2")" '
    ($counting | split("\n") | map(select(. != ""))) as $counting
    | (.jobs | if type == "array" then . else [] end) as $jobs
    | if ($jobs | length) == 0 or any($jobs[]; .run_id != $run) or all($jobs[]; .status == "completed")
        or any($jobs[]; .name == "gate" and .status == "completed") then "ask"
      else "running",
        (if all($jobs[]; .run_attempt == 1) then $jobs else [] end
          | map(select(.status == "completed" and .conclusion == "failure"
              and (.name as $name | any($counting[]; . as $job | $name == $job or ($name | startswith($job + " ("))))))
          | sort_by(.completed_at)[] | "\(.id) \(.name)")
      end' 2>/dev/null
}

# log_readable <job id>: GitHub hands out the job's log (it can come a little after the job's end). Newer gh versions refuse a log with
# colour codes unless told otherwise; older ones do not know the option.
log_readable() {
  local file status=1
  file="$(mktemp)" || return 1
  if timeout 60 gh api --allow-escape-sequences "repos/$(ship_repo)/actions/jobs/$1/logs" >"$file" 2>/dev/null </dev/null \
    || timeout 60 gh api "repos/$(ship_repo)/actions/jobs/$1/logs" >"$file" 2>/dev/null </dev/null; then
    [[ -s "$file" ]] && status=0
  fi
  rm -f "$file"
  return "$status"
}

# validate_look <run id> <sha>: one look at a Validate run this ship started. Sets look_conclusion: nothing while it runs, the run's own
# conclusion once it ended, "failure" (and look_failed, the names) as soon as a job failed for good (read_jobs) and its log can be read, so
# that the caller may stop waiting and cancel the rest. Green comes from the run's own conclusion alone. Every second look reads the jobs
# instead of the run (the ships share one hourly limit of requests), and asks the run too when the jobs do not say that it goes on: a
# green run is noticed as soon as before, one whose list of jobs lags behind one look later. One log is tried a look, and a job whose log
# did not come at three of them is passed over. Called directly, never in $(...): it counts.
look_conclusion="" look_failed="" look_count=0
declare -A log_tries=()
validate_look() {
  local jobs lines id _
  look_conclusion="" look_failed=""
  look_count=$((look_count + 1))
  if ((look_count % 2 == 0)) && jobs="$(ship_api "repos/$(ship_repo)/actions/runs/$1/jobs?per_page=100")" \
    && lines="$(read_jobs "$1" "$2" <<<"$jobs")" && [[ "${lines%%$'\n'*}" == running ]]; then
    lines="$(sed 1d <<<"$lines")"
    while read -r id _; do
      if [[ ! "$id" =~ ^[0-9]+$ ]] || ((${log_tries[$id]:-0} >= 3)); then continue; fi
      log_tries[$id]=$((${log_tries[$id]:-0} + 1))
      if log_readable "$id"; then
        look_failed="$(cut -d' ' -f2- <<<"$lines")"
        look_conclusion=failure
      fi
      return 0
    done <<<"$lines"
    return 0
  fi
  look_conclusion="$(run_conclusion "$1")" || look_conclusion=""
}

# validate_red <run id> <conclusion>: the result lines of a red Validate.
validate_red() {
  local name
  say "validate=1 ($2)"
  if [[ -z "$look_failed" ]]; then failed_jobs "$1"; return; fi
  while IFS= read -r name; do echo "failed job: $name"; done <<<"$look_failed"
  say "validate: the rest of run $1 is not waited for"
}

# failed_jobs <run id>: the failed jobs of a Validate run by name (Validate's own logs are on its run page).
failed_jobs() {
  ship_api "repos/$(ship_repo)/actions/runs/$1/jobs?per_page=100" \
    | jq -r '.jobs[] | select(.conclusion=="failure") | "failed job: " + .name' 2>/dev/null | head -20
}

# refused_workflow <git push's output>: 0 when GitHub refused the push because its token may not change a workflow file; prints that
# file. GitHub's words: "refusing to allow a Personal Access Token to create or update workflow `<file>` without `workflow` scope".
refused_workflow() {
  local line
  line="$(grep -m1 -E 'refusing to allow .* to create or update workflow' <<<"$1")" || return 1
  if [[ "$line" =~ (\.github/workflows/[A-Za-z0-9._-]+) ]]; then echo "${BASH_REMATCH[1]}"; else echo "a file under .github/workflows"; fi
}
# refused_push <git push's output>: 0 when GitHub said no to the push itself (a protected branch, a rule, a missing permission, a token
# or repository it does not know), so that shipping again alone cannot help. A ref that was locked or an error on GitHub's side also comes
# as "[remote rejected]", a rate limit as a 403, but they pass by themselves; those, a connection that failed and every answer not known here are no refusal.
refused_push() {
  grep -qiE 'cannot lock ref|failed to update ref|internal server error|incorrect old value|fatal error in commit_refs|rate limit|abuse detection' <<<"$1" && return 1
  grep -qE '\[remote rejected\]|Permission (to .* )?denied|GH0[0-9]+:|error: 403|Authentication failed|Repository not found|could not read Username' <<<"$1"
}

merge() {
  local sha="$1" branch="$2" files merged tree refusal file
  git fetch -q origin main
  if git merge-base --is-ancestor origin/main "$sha"; then
    echo "main has not moved"
    out_kv sha "$sha"
    return 0
  fi
  say "main moved: merging origin/main"
  git log --oneline -3 origin/main
  # In a worktree of its own, so the job's checkout (main's scripts, which the later steps run) stays as it was.
  tree="$(mktemp -d)"
  git worktree add -q --detach "$tree" "$sha"
  if ! git -C "$tree" merge --no-edit -q -m "Merge remote-tracking branch 'origin/main' into $branch" origin/main >/dev/null 2>&1; then
    files="$(git -C "$tree" diff --name-only --diff-filter=U | head -20 | tr '\n' ' ')"
    git -C "$tree" merge --abort 2>/dev/null
    git worktree remove --force "$tree"
    say "not pushed: merge conflict with main (${files% }); merge it on the branch and ship again, or ship with SHIP_LOCAL=1 ship.sh"
    return 1
  fi
  merged="$(git -C "$tree" rev-parse HEAD)"
  git worktree remove --force "$tree"
  if [[ "${DRY_RUN:-false}" == true ]]; then
    say "dry run: the merge with main is clean ($merged); not pushed, so it is not validated"
    out_kv sha "$merged"
    return 0
  fi
  # A plain push: when someone moved the branch meanwhile it is refused, never overwritten.
  if ! refusal="$(git push -q origin "$merged:refs/heads/$branch" 2>&1)"; then
    printf '%s\n' "$refusal" >&2
    if file="$(refused_workflow "$refusal")"; then
      say "not pushed: the merge with main changes $file, which the ship token may not push; merge main into $branch by hand and ship again"
    elif grep -qE 'non-fast-forward|fetch first' <<<"$refusal"; then
      say "not pushed: $branch moved while shipping; ship again"
    elif refused_push "$refusal"; then
      say "not pushed: GitHub refused the push to $branch; its answer is in the log"
    else
      say "not pushed: the push to $branch failed; its answer is in the log; ship again"
    fi
    return 1
  fi
  say "sha=$merged"
  out_kv sha "$merged"
}

push_main() {
  local sha="$1"
  valid_sha "$sha" || { say "not pushed: bad sha"; return 1; }
  git fetch -q origin main
  if [[ "$(git rev-parse origin/main)" == "$sha" ]]; then say "pushed (main already at $sha)"; return 0; fi
  if ! git merge-base --is-ancestor origin/main "$sha"; then
    say "not pushed: main moved outside ship"
    git log --oneline -3 origin/main
    return 1
  fi
  if [[ "${DRY_RUN:-false}" == true ]]; then say "dry run: main is an ancestor of $sha; would push it to main"; return 0; fi
  git push -q origin "$sha:refs/heads/main" && { say "pushed"; return 0; }
  say "not pushed"
  return 1
}

# The Deploy run that carries <sha>. A Deploy run starts when a main commit's Validate ends, but GitHub names it after the head
# of main at that moment (a workflow_run event), not after the commit it deploys: when the next ship pushed main meanwhile, no
# Deploy run's head_sha is this commit (21 Dec 2026: ships reported "not live yet" after 60 min while their code was live),
# and the next ship would take this one's run for its own. The run's title, "Deploy <sha>" (deploy.yml), names the commit it
# deploys and comes first; a manual run has no sha there and counts by its head_sha. So
# every Deploy run whose commit is this one or a later main commit that carries it counts, newest first: the newest decides
# once it ended, and an older one that succeeded deployed this commit as well (the live check then reads the images). A
# failure only of its step "SSH never connected" (GitHub's runner never reached the server, so nothing ran there) is rerun
# once, as ship.sh does, unless SHIP_DEPLOY_RERUN=0 (a ship a train took along: the train's own run reruns it); any other
# failure is reported and not rerun. A cancelled newest run that no other run makes good is reported as cancelled.
deploy_wait() {
  local sha="$1" out covering id head status conclusion attempt steps ok rerun_done="" left="" said="" tries="${SHIP_DEPLOY_WAIT_TRIES:-360}"
  valid_sha "$sha" || { say "not live yet: bad sha"; return 1; }
  for _ in $(seq 1 "$tries"); do
    out="$(ship_api "repos/$(ship_repo)/actions/workflows/deploy.yml/runs?branch=main&per_page=30")" || { sleep "$deploy_poll"; continue; }
    covering="$(covering_runs "$out" "$sha")"
    id="" head="" status="" conclusion="" attempt=""
    read -r id head status conclusion attempt <<<"$covering"
    if [[ ! "$id" =~ ^[0-9]+$ ]]; then sleep "$deploy_poll"; continue; fi
    if [[ "$head" != "$sha" && "$said" != "$id" ]]; then
      say "deploy superseded: run $id deploys ${head:0:12}, which carries ${sha:0:12}"
      said="$id"
    fi
    if [[ "$status" != completed ]]; then sleep "$deploy_poll"; continue; fi
    if [[ "$conclusion" == success ]]; then say "deploy: run $id succeeded"; return 0; fi
    ok="$(awk '$3 == "completed" && $4 == "success" { print $1; exit }' <<<"$covering")"
    if [[ -n "$ok" ]]; then say "deploy: run $ok succeeded (the newer run $id ended $conclusion)"; return 0; fi
    case "$conclusion" in
      cancelled)
        say "deploy cancelled: run $id; no newer Deploy run carries ${sha:0:12}"
        say "not live yet: deploy run $id was cancelled"
        return 1
        ;;
      failure|timed_out) ;;
      *)
        say "deploy failed: run $id ended $conclusion"
        say "not live yet: deploy run $id ended $conclusion"
        return 1
        ;;
    esac
    [[ "$left" == "$id/$attempt" ]] && { sleep "$deploy_poll"; continue; }
    steps="$(ship_api "repos/$(ship_repo)/actions/runs/$id/attempts/$attempt/jobs?per_page=100" \
      | jq -r '.jobs[].steps[] | [.name, (.conclusion // "")] | join("|")' 2>/dev/null)" || steps=""
    [[ -n "$steps" ]] || { sleep "$deploy_poll"; continue; }
    if [[ -n "$rerun_done" ]]; then
      [[ "$rerun_done" == "$id/$attempt" ]] && { sleep "$deploy_poll"; continue; }
      say "deploy rerun: run $id failed again (attempt $attempt); not rerun again"
      say "not live yet: deploy run $id failed"
      return 1
    fi
    if grep -qxF 'SSH never connected|failure' <<<"$steps"; then
      if [[ "${SHIP_DEPLOY_RERUN:-1}" == 0 ]]; then
        say "deploy rerun: run $id left to the ship whose train took this commit along"
        left="$id/$attempt"
        sleep "$deploy_poll"
        continue
      fi
      rerun_done="$id/$attempt"
      if [[ "${DRY_RUN:-false}" != true ]] && ship_api -X POST "repos/$(ship_repo)/actions/runs/$id/rerun-failed-jobs" >/dev/null; then
        say "deploy rerun: run $id requested (the SSH connection to the server never got through; nothing ran there)"
      else
        say "deploy rerun: run $id could not be requested"
        say "not live yet: deploy run $id failed"
        return 1
      fi
      sleep "$deploy_poll"
      continue
    fi
    say "deploy failed: run $id is not an SSH connection failure; not rerun"
    say "not live yet: deploy run $id failed"
    return 1
  done
  say "not live yet: no finished Deploy run that carries $sha after $((tries * deploy_poll / 60)) min"
  return 1
}

# covering_runs <runs JSON> <sha>: "<id> <commit> <status> <conclusion> <attempt>" of every listed Deploy run whose commit (its
# title's, else its head_sha) is <sha> or a main commit that carries it, newest first (git fetches main once when a commit is not known yet).
covering_runs() {
  local id head status conclusion attempt fetched=""
  while read -r id head status conclusion attempt; do
    if [[ ! "$id" =~ ^[0-9]+$ ]] || ! valid_sha "$head"; then continue; fi
    if [[ "$head" != "$2" ]]; then
      if [[ -z "$fetched" ]] && ! git cat-file -e "$head^{commit}" 2>/dev/null; then git fetch -q origin main 2>/dev/null; fetched=1; fi
      git merge-base --is-ancestor "$2" "$head" 2>/dev/null || continue
    fi
    echo "$id $head $status $conclusion $attempt"
  done < <(jq -r '.workflow_runs[] | "\(.id) \(((.display_title // "") | capture("^Deploy (?<sha>[0-9a-f]{40})$") | .sha) // .head_sha) \(.status) \(.conclusion // "-") \(.run_attempt // 1)"' <<<"$1")
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  case "${1:-}" in
    forward) forward ;;
    request) request ;;
    validate) validate "${2:?sha}" "${3:?branch}" ;;
    validate-release) validate_release "${2:?sha}" "${3:-}" "${4:-}" ;;
    merge) merge "${2:?sha}" "${3:?branch}" ;;
    push-main) push_main "${2:?sha}" ;;
    deploy-wait) deploy_wait "${2:?sha}" ;;
    *) echo "usage: ship-actions.sh forward | request | validate <sha> <branch> | validate-release <sha> [<branch sha> <branch>] | merge <sha> <branch> | push-main <sha> | deploy-wait <sha>" >&2; exit 2 ;;
  esac
fi
