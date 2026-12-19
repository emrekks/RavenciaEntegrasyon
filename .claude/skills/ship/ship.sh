#!/usr/bin/env bash
# Ships HEAD: codex/<topic> branch -> Validate -> fast-forward main (only when main is its ancestor) -> live images.
# Many sessions ship at once and main moves faster than a Validate run, so the step that reaches main is queued:
# one ship at a time holds a lock shared by every worktree of this repository. Holding it, a ship whose main moved
# merges origin/main, validates that merge and pushes it; no other ship can move main meanwhile.
# Read-only on the server (docker inspect). Usage: ship.sh [topic]
set -u
host="${RAVENCIA_SSH_HOST:-ravencia-ro@187.126.24.163}"
# Default: the read-only ravencia-ro login (key without passphrase, forced command on the server).
# RAVENCIA_SSH_KEY picks another key; another RAVENCIA_SSH_HOST without a key uses the Windows ssh-agent,
# which only Windows OpenSSH can reach (the request then runs through the same ravencia-ro command).
if [ -n "${RAVENCIA_SSH_KEY:-}" ] || [[ "$host" == ravencia-ro@* ]]; then
  sshx=(ssh -i "${RAVENCIA_SSH_KEY:-$HOME/.ssh/ravencia_ro}" -o IdentitiesOnly=yes -o BatchMode=yes)
elif [ -x /c/Windows/System32/OpenSSH/ssh.exe ]; then sshx=(/c/Windows/System32/OpenSSH/ssh.exe -o BatchMode=yes)
else sshx=(ssh -o BatchMode=yes); fi
topic="${1:-$(git rev-parse --abbrev-ref HEAD)}"
branch="codex/${topic#codex/}"
lock="$(git rev-parse --path-format=absolute --git-common-dir)/ship.lock"
lock_stale_min=60
full=$(git rev-parse HEAD)
echo "sha=$full branch=$branch"

git diff --quiet && git diff --cached --quiet || { echo "uncommitted changes: commit first"; exit 1; }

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
validate() {
  fast_check || return 1
  git push -q origin "$full:refs/heads/$branch" || { echo "push to $branch failed"; return 1; }
  local id="" status conclusion="" out
  # On an API error gh prints the error body to stdout, so only a well-formed answer counts.
  for _ in $(seq 1 20); do
    out=$(gh api "repos/{owner}/{repo}/actions/runs?branch=$branch&head_sha=$full&per_page=10" \
      -q '.workflow_runs[] | select(.name=="Validate") | .id' 2>/dev/null) && id=$(echo "$out" | head -1)
    [[ "$id" =~ ^[0-9]+$ ]] && break
    id=""
    # GitHub's filtered index (branch=/head_sha=) can lag by 30+ minutes for new branches while the unfiltered list
    # already shows the run: fall back to it and match name, full sha and branch on the client. Only characters that
    # are safe inside a jq string are interpolated.
    if [[ "$full" =~ ^[0-9a-f]{40}$ && "$branch" =~ ^[A-Za-z0-9/_.-]+$ ]]; then
      out=$(gh api "repos/{owner}/{repo}/actions/runs?per_page=50" \
        -q ".workflow_runs[] | select(.name==\"Validate\" and .head_sha==\"$full\" and .head_branch==\"$branch\") | .id" 2>/dev/null) \
        && id=$(echo "$out" | head -1)
      [[ "$id" =~ ^[0-9]+$ ]] && break
      id=""
    fi
    sleep 30
  done
  [ -z "$id" ] && { echo "validate run not found"; return 1; }
  # Up to 90 minutes.
  for _ in $(seq 1 180); do
    out=$(gh api "repos/{owner}/{repo}/actions/runs/$id" -q 'select(.status=="completed") | .conclusion' 2>/dev/null) \
      && [[ "$out" =~ ^[a-z_]+$ ]] && { conclusion=$out; break; }
    sleep 30
  done
  [ "$conclusion" = "success" ] && status=0 || status=1
  echo "validate=$status${conclusion:+ ($conclusion)}"
  [ -z "$conclusion" ] && { echo "validate result unknown: no answer from GitHub"; return 1; }
  [ "$status" = "0" ] && return 0
  gh run view "$id" --log-failed 2>/dev/null | grep -E "FAIL |AssertionError|\[FAIL\]| error |Error Message" | head -20
  return 1
}

held=""
release() { [ -n "$held" ] && rm -rf "$lock"; held=""; }
trap release EXIT
trap 'release; exit 130' INT TERM

acquire() {
  local waited=0
  until mkdir "$lock" 2>/dev/null; do
    if [ -n "$(find "$lock" -maxdepth 0 -mmin +"$lock_stale_min" 2>/dev/null)" ]; then
      echo "removing stale ship lock: $(cat "$lock/owner" 2>/dev/null)"
      rm -rf "$lock"
      continue
    fi
    [ $((waited % 300)) = 0 ] && echo "waiting for ship lock: $(cat "$lock/owner" 2>/dev/null)"
    sleep 15
    waited=$((waited + 15))
  done
  held=1
  echo "$branch $(date -u +%FT%TZ)" > "$lock/owner"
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

# 1. Validate the commit as it is, in parallel with other ships, so a failing test shows up without queueing.
validate || exit 1

# 2. Queue for main.
acquire
# Only main is needed here; a plain fetch also pulls the ~200 codex/** branches every ship.
git fetch -q origin main
if ! git merge-base --is-ancestor origin/main "$full"; then
  echo "main moved: merging origin/main"
  git log --oneline -3 origin/main
  merge_main || exit 1
  full=$(git rev-parse HEAD)
  echo "sha=$full"
  validate || { echo "not pushed: the merge with main failed Validate"; exit 1; }
  git fetch -q origin main
  git merge-base --is-ancestor origin/main "$full" || { echo "not pushed: main moved outside ship"; git log --oneline -3 origin/main; exit 1; }
fi
git push -q origin "$full:refs/heads/main" && echo "pushed" || { echo "not pushed"; exit 1; }
release

# Live: caddy runs the commit, and api and worker run it too, or (a web-only release, deploy/scripts/fast-deploy.sh)
# they still run one release whose distance to the commit is web-only (deploy/scripts/release-scope.sh).
# shellcheck source=/dev/null
source "$(git rev-parse --show-toplevel)/deploy/scripts/release-scope.sh"
is_live() {
  local edge api worker app_full short="${full:0:12}"
  read -r edge api worker _ <<<"$1"
  # A service running several copies (a rollover under way) is one comma-joined field: every copy must run the commit.
  all_new() { local image; [[ -n "$1" ]] || return 1; for image in ${1//,/ }; do [[ "$image" == *":manual-$short" ]] || return 1; done; }
  all_new "$edge" || return 1
  all_new "$api" && all_new "$worker" && return 0
  [[ "$api" == marketplacehub-app:manual-* && "$api" != *,* && "$api" == "$worker" ]] || return 1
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
  line=$(gh api "repos/{owner}/{repo}/actions/workflows/deploy.yml/runs?branch=main&per_page=30" \
    -q '.workflow_runs[] | select(.head_sha=="'"$full"'") | [.id,.status,(.conclusion // "-"),.run_attempt] | join(" ")' 2>/dev/null | head -1)
  read -r id status conclusion attempt <<<"$line"
  [[ "$id" =~ ^[0-9]+$ && "$attempt" =~ ^[0-9]+$ ]] || return 0
  [[ "$status" == completed && "$conclusion" == failure ]] || return 0
  [[ "$failure_seen" != "$id:$attempt" ]] || return 0
  steps=$(gh run view "$id" --attempt "$attempt" --json jobs --jq '.jobs[].steps[] | [.name, .conclusion] | join("|")' 2>/dev/null) || steps=""
  [[ -n "$steps" ]] || return 0   # the step list is not readable yet: look again on the next poll
  failure_seen="$id:$attempt"
  if [[ -n "$rerun_attempt" ]]; then
    echo "deploy rerun: run $id failed again (attempt $attempt); not rerun again"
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
for _ in $(seq 1 80); do
  images=$("${sshx[@]}" "$host" "ravencia-ro images" 2>/dev/null | tr '\n' ' ')
  is_live "$images" && { echo "live: $images"; exit 0; }
  deploy_failure_check
  sleep 30
done
echo "not live yet: $images"
exit 1
