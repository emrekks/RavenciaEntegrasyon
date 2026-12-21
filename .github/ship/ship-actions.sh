#!/usr/bin/env bash
# The steps of the Ship workflow (.github/workflows/ship.yml), which ship.sh (.claude/skills/ship/ship.sh) dispatches and follows:
#   forward                         a push of ship/<topic> or ship-dry/<topic>: dispatches the workflow on main for that commit
#                                   (the ship itself only runs from main, where its secrets are) and removes the request branch
#   request                         the dispatch's inputs (topic, sha, dry_run): writes topic, branch, sha, dry_run and
#                                   queue_deadline to $GITHUB_OUTPUT
#   validate <sha> <branch>         waits for the Validate run of that commit on that branch: green or the ship stops
#   merge <sha> <branch>            main moved: merges origin/main into the branch (pushed unless a dry run); output sha
#   push-main <sha>                 pushes the commit to main only when main is its ancestor (not in a dry run)
#   deploy-wait <sha>               waits for the Deploy run of the commit; reruns it once when its SSH never connected
# Run from a full clone of the repository (fetch-depth 0) whose origin pushes with SHIP_TOKEN: a push with the workflow's own
# GITHUB_TOKEN starts no Validate and no Deploy. Never force-pushes. Only in ship.sh's local path: the train (here each request
# ships on its own, in turn), check:fast before a push (ship.sh runs it before it dispatches; Validate runs it too) and
# generating openapi.v1.json, the service snapshot and api-types.ts again after a merge that conflicts only in them (such a
# merge stops here; SHIP_LOCAL=1 ship.sh does it).
set -u
# shellcheck source=.github/ship/common.sh
source "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)/common.sh"

validate_poll="${SHIP_VALIDATE_POLL_SECONDS:-30}"
deploy_poll="${SHIP_DEPLOY_POLL_SECONDS:-30}"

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
  local topic="${INPUT_TOPIC:-}" sha="${INPUT_SHA:-}" dry="${INPUT_DRY_RUN:-false}"
  topic="${topic#codex/}"
  valid_topic "$topic" || { say "not shipped: bad topic"; return 1; }
  [[ "$dry" == true ]] || dry=false
  local branch="codex/$topic" tip
  git fetch -q origin "+refs/heads/$branch:refs/remotes/origin/$branch" 2>/dev/null || { say "not shipped: no branch $branch"; return 1; }
  tip="$(git rev-parse "origin/$branch")"
  if [[ -n "$sha" ]]; then
    valid_sha "$sha" || { say "not shipped: bad sha"; return 1; }
    [[ "$sha" == "$tip" ]] || { say "not shipped: $sha is not the tip of $branch ($tip); push the branch and ask again"; return 1; }
  fi
  say "sha=$tip branch=$branch$([[ "$dry" == true ]] && echo " (dry run)")"
  out_kv topic "$topic"; out_kv branch "$branch"; out_kv sha "$tip"; out_kv dry_run "$dry"
  # The queue's share of the job's time (timeout-minutes 350), counted from here: after the lock the merge Validate (up to
  # 90 min), Deploy (60) and the live images (15) still have to fit, with a margin.
  out_kv queue_deadline "$(($(date +%s) + ${SHIP_QUEUE_BUDGET_MINUTES:-170} * 60))"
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

validate() {
  local sha="$1" ref="$2" id="" out conclusion=""
  if ! valid_sha "$sha" || ! valid_topic "${ref#codex/}"; then say "validate result unknown: bad sha or branch"; return 1; fi
  for _ in $(seq 1 "${SHIP_VALIDATE_FIND_TRIES:-20}"); do
    id="$(validate_run_id "$sha" "$ref")" && break
    id=""
    sleep "$validate_poll"
  done
  [[ -n "$id" ]] || { say "validate run not found"; return 1; }
  echo "validate run: $id"
  # Up to 90 minutes.
  for _ in $(seq 1 "${SHIP_VALIDATE_WAIT_TRIES:-180}"); do
    out="$(ship_api "repos/$(ship_repo)/actions/runs/$id")" \
      && [[ "$(jq -r '.status' <<<"$out")" == completed ]] \
      && conclusion="$(jq -r '.conclusion // ""' <<<"$out")" && [[ "$conclusion" =~ ^[a-z_]+$ ]] && break
    conclusion=""
    sleep "$validate_poll"
  done
  [[ -n "$conclusion" ]] || { say "validate=1"; say "validate result unknown: no answer from GitHub"; return 1; }
  if [[ "$conclusion" == success ]]; then say "validate=0 ($conclusion)"; return 0; fi
  say "validate=1 ($conclusion)"
  # The failed jobs by name (Validate's own logs are on its run page).
  ship_api "repos/$(ship_repo)/actions/runs/$id/jobs?per_page=100" \
    | jq -r '.jobs[] | select(.conclusion=="failure") | "failed job: " + .name' 2>/dev/null | head -20
  return 1
}

merge() {
  local sha="$1" branch="$2" files merged tree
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
  git push -q origin "$merged:refs/heads/$branch" || { say "not pushed: $branch moved while shipping; ship again"; return 1; }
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

# The Deploy run of <sha> on main. A failure only of its step "SSH never connected" (GitHub's runner never reached the server,
# so nothing ran there) is rerun once, as ship.sh does; any other failure is reported and not rerun. A run that Deploy's own
# concurrency cancelled because a later main commit queued behind it is superseded, not failed: when a newer Deploy run's
# commit carries this one, that run is followed instead.
deploy_wait() {
  local sha="$1" target="$1" out id status conclusion attempt steps rerun_done="" tries="${SHIP_DEPLOY_WAIT_TRIES:-120}" newer
  valid_sha "$sha" || { say "not live yet: bad sha"; return 1; }
  for _ in $(seq 1 "$tries"); do
    out="$(ship_api "repos/$(ship_repo)/actions/workflows/deploy.yml/runs?branch=main&per_page=30")" || { sleep "$deploy_poll"; continue; }
    read -r id status conclusion attempt < <(jq -r --arg sha "$target" \
      '[.workflow_runs[] | select(.head_sha==$sha)][0] | [(.id // ""), (.status // ""), (.conclusion // "-"), (.run_attempt // "")] | join(" ")' <<<"$out")
    if [[ ! "$id" =~ ^[0-9]+$ || "$status" != completed ]]; then sleep "$deploy_poll"; continue; fi
    if [[ "$conclusion" == success ]]; then say "deploy: run $id succeeded"; return 0; fi
    if [[ "$conclusion" == cancelled ]]; then
      if newer="$(covering_run "$out" "$id" "$target")"; then
        target="${newer#* }"
        say "deploy superseded: run $id was cancelled; run ${newer% *} deploys ${target:0:12}, which carries ${sha:0:12}"
        continue
      fi
      say "deploy cancelled: run $id; no newer Deploy run carries ${sha:0:12}"
      say "not live yet: deploy run $id was cancelled"
      return 1
    fi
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
  say "not live yet: no finished Deploy run of $sha after $((tries * deploy_poll / 60)) min"
  return 1
}

# covering_run <runs JSON> <cancelled run id> <sha>: "<run id> <sha>" of the oldest Deploy run listed after the
# cancelled one whose main commit carries <sha> (git fetches main for it).
covering_run() {
  local run head
  git fetch -q origin main 2>/dev/null
  while read -r run head; do
    if [[ ! "$run" =~ ^[0-9]+$ ]] || ! valid_sha "$head"; then continue; fi
    git merge-base --is-ancestor "$3" "$head" 2>/dev/null && { echo "$run $head"; return 0; }
  done < <(jq -r --argjson id "$2" '.workflow_runs | (map(.id) | index($id)) as $i | .[:$i] | reverse[] | "\(.id) \(.head_sha)"' <<<"$1")
  return 1
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  case "${1:-}" in
    forward) forward ;;
    request) request ;;
    validate) validate "${2:?sha}" "${3:?branch}" ;;
    merge) merge "${2:?sha}" "${3:?branch}" ;;
    push-main) push_main "${2:?sha}" ;;
    deploy-wait) deploy_wait "${2:?sha}" ;;
    *) echo "usage: ship-actions.sh forward | request | validate <sha> <branch> | merge <sha> <branch> | push-main <sha> | deploy-wait <sha>" >&2; exit 2 ;;
  esac
fi
