#!/usr/bin/env bash
# .claude/skills/ship/ship.sh deploy_failure_check: while it waits for the live images, a failed Deploy run of the shipped
# commit is rerun with `gh run rerun --failed`, at most once, and only when the run's step list (`gh run view --json jobs`)
# shows the step "SSH never connected" failed (the SSH connection never reached the server, so nothing ran there). Every other
# failure is only reported. Not log text: the log masks secret values inside words ("re***" for "redeploy", "***" for the job
# name; real run 47663749603) and `--log-failed` prints each failed step's script source, so a marker written in a script
# would match any failure of that step. The function is cut out of the script (the script itself ships) and run against a
# fake gh: nothing reaches GitHub.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "ship deploy rerun"

definition="$(sed -n '/^deploy_failure_check() {/,/^}/p' "$repository_root/.claude/skills/ship/ship.sh")"
[[ -n "$definition" ]] || { echo "deploy_failure_check not found in ship.sh" >&2; exit 1; }
eval "$definition"

# shellcheck disable=SC2034 # read by the function eval'd above
full="0123456789abcdef0123456789abcdef01234567"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

# A fake gh. `gh api ...` answers with $run_line (the line the real jq filter would print: "<id> <status> <conclusion> <attempt>"),
# or, when $run_json is set, with what the function's own filter makes of it;
# `gh run view <id> --attempt N --json jobs --jq ...` with $run_steps (the "step name|conclusion" lines that jq prints);
# `gh run rerun <id> --failed` is recorded and exits with $rerun_status.
run_line=""
run_json=""
run_steps=""
rerun_status=0
# shellcheck disable=SC2317,SC2329 # called by deploy_failure_check, defined by the eval above
gh() {
  case "$1 $2" in
    "api repos/{owner}/{repo}/actions/workflows/deploy.yml/runs?branch=main&per_page=30")
      if [[ -n "$run_json" ]]; then jq -r "$4" <<<"$run_json"; else printf '%s\n' "$run_line"; fi ;;
    "run view") [[ "$4 $5 $6" == "--attempt ${run_line##* } --json" ]] || { echo "unexpected gh run view: $*" >&2; return 1; }
                printf '%s' "$run_steps" ;;
    "run rerun") printf '%s\n' "$*" >> "$work/reruns"; return "$rerun_status" ;;
    *) echo "unexpected gh call: $*" >&2; return 1 ;;
  esac
}

# shellcheck disable=SC2034 # read by the function eval'd above
reset() { rerun_attempt=""; failure_seen=""; rm -f "$work/reruns"; rerun_status=0; run_steps=""; run_line=""; run_json=""; }
reruns() { if [[ -f "$work/reruns" ]]; then wc -l < "$work/reruns" | tr -d ' '; else echo 0; fi; }

# Step lists in the form the real `--jq '.jobs[].steps[] | [.name, .conclusion] | join("|")'` prints.
# Real run 47663749603 (a deploy whose "Deploy to server" step failed after the connection was made): job "deploy" only.
real_failed_deploy='Set up job|success
Resolve revision|success
Deploy to server|failure
Verify production|skipped
Notify failure|success
Complete job|success'
# The three rounds never connected: round 1 and 2 hand over (green), round 3 fails in its own step.
unreachable_steps='Set up job|success
Check alert channel|success
Resolve revision|success
Deploy to server|success
Verify production|skipped
Complete job|success
Set up job|success
Deploy to server|success
Verify production|skipped
Complete job|success
Set up job|success
Deploy to server|success
SSH never connected|failure
Verify production|skipped
Complete job|success'

# The function keeps state (the rerun already made), so it is called in this shell with its output in a file, never in $(...).
reset
run_line="4242 completed failure 1"; run_steps="$unreachable_steps"
deploy_failure_check > "$work/out1"
assert_contains "$(cat "$work/out1")" "deploy rerun: run 4242 requested" "an SSH connection failure is rerun and the line says so"
assert_eq "1" "$(reruns)" "the rerun is requested once"
assert_contains "$(cat "$work/reruns")" "run rerun 4242 --failed" "with --failed on that run"
deploy_failure_check > "$work/out2"
assert_eq "1" "$(reruns)" "the same stale failure is not rerun on the next poll"
assert_eq "" "$(cat "$work/out2")" "and is not announced twice"

# The rerun is attempt 2; while it runs nothing happens, and when it fails too there is no second rerun.
run_line="4242 in_progress - 2"
deploy_failure_check > "$work/out3"
assert_eq "" "$(cat "$work/out3")" "a rerun in progress prints nothing"
run_line="4242 completed failure 2"; run_steps="$unreachable_steps"
deploy_failure_check > "$work/out4"
assert_eq "1" "$(reruns)" "a rerun that fails again is not rerun a second time"
assert_contains "$(cat "$work/out4")" "deploy rerun: run 4242 failed again (attempt 2); not rerun again" "and says so"
deploy_failure_check > "$work/out5"
assert_eq "" "$(cat "$work/out5")" "reported once"

# Any other failure: reported, never rerun. The real run's list has the "Deploy to server" step failed, which is also the step
# whose script source carries the words of any marker: only the separate step counts.
reset
run_line="4243 completed failure 1"; run_steps="$real_failed_deploy"
deploy_failure_check > "$work/out"
assert_eq "0" "$(reruns)" "a deploy step that failed after the connection was made (real run 47663749603) is not rerun"
assert_contains "$(cat "$work/out")" "deploy failed: run 4243 is not an SSH connection failure; not rerun" "and is reported"

# Masked or odd text in a step list changes nothing: names are read whole, one per line.
reset
run_line="4244 completed failure 1"
run_steps='Set up job|success
***|failure
SSH never connected|skipped
Verify production|skipped'
deploy_failure_check > "$work/out"
assert_eq "0" "$(reruns)" "the marker step skipped (the connection was made) is not rerun"
reset
run_line="4244 completed failure 1"
run_steps='Deploy to server|failure
Run SSH never connected|failure
SSH never connected too|failure
SSH never connected|cancelled'
deploy_failure_check > "$work/out"
assert_eq "0" "$(reruns)" "only the exact step name with a failure counts"

# The rerun cannot be requested.
reset
rerun_status=1
run_line="4245 completed failure 1"; run_steps="$unreachable_steps"
deploy_failure_check > "$work/out"
assert_contains "$(cat "$work/out")" "deploy rerun: run 4245 could not be requested" "a rerun gh refuses is reported"
deploy_failure_check > "$work/out"
assert_eq "1" "$(reruns)" "and not tried again"

# A ship that another ship's train took to main leaves the rerun to that ship: several ships wait for the same deploy run.
reset
# shellcheck disable=SC2034 # read by the function eval'd above
no_rerun=1
run_line="4249 completed failure 1"; run_steps="$unreachable_steps"
deploy_failure_check > "$work/out"
assert_eq "0" "$(reruns)" "a ship taken along by a train does not rerun the deploy"
assert_contains "$(cat "$work/out")" "deploy rerun: run 4249 left to the ship whose train took this commit along" "and says who does"
# shellcheck disable=SC2034 # read by the function eval'd above
no_rerun=""

# Nothing to do.
reset
for line in "" "4246 completed success 1" "4246 in_progress - 1" "4246 queued - 1" "4246 completed cancelled 1" "4246 completed skipped 1"; do
  run_line="$line"; run_steps="$unreachable_steps"
  deploy_failure_check > "$work/out"
  assert_eq "0" "$(reruns)" "no rerun for: '${line:-no run yet}'"
  assert_eq "" "$(cat "$work/out")" "and no output for: '${line:-no run yet}'"
done

# A step list that cannot be read yet is looked at again on the next poll, then handled.
reset
run_line="4247 completed failure 1"; run_steps=""
deploy_failure_check > "$work/out"
assert_eq "0" "$(reruns)" "an unreadable step list is not rerun"
run_steps="$unreachable_steps"
deploy_failure_check > "$work/out"
assert_eq "1" "$(reruns)" "but is rerun once it can be read and is an SSH connection failure"

# The commit must be a full sha: nothing is asked of GitHub otherwise.
reset
# shellcheck disable=SC2034 # read by the function eval'd above
full="main"
run_line="4248 completed failure 1"; run_steps="$unreachable_steps"
deploy_failure_check > "$work/out"
assert_eq "0" "$(reruns)" "a ref that is not a full sha is never matched"

# Which run is this commit's: the one whose title names it ("Deploy <sha>"), not one GitHub gave this commit's head_sha while it
# deploys the commit before; a manual run (no sha in its title) by its head_sha.
full="0123456789abcdef0123456789abcdef01234567"
other="f123456789abcdef0123456789abcdef01234567"
json_run() { printf '{"id":%s,"head_sha":"%s","display_title":"%s","status":"completed","conclusion":"failure","run_attempt":1}' "$1" "$2" "$3"; }
reset
run_line="0 - - 1"; run_steps="$real_failed_deploy"
run_json="{\"workflow_runs\":[$(json_run 51 "$full" "Deploy $other")]}"
deploy_failure_check > "$work/out"
assert_eq "" "$(cat "$work/out")" "the failed run of the commit before is not reported as this commit's"
run_json="{\"workflow_runs\":[$(json_run 51 "$full" "Deploy $other"),$(json_run 50 "$other" "Deploy $full")]}"
deploy_failure_check > "$work/out"
assert_eq "deploy failed: run 50 is not an SSH connection failure; not rerun" "$(cat "$work/out")" "the run whose title names the commit is"
reset
run_line="0 - - 1"; run_steps="$real_failed_deploy"
run_json="{\"workflow_runs\":[$(json_run 52 "$full" "Deploy")]}"
deploy_failure_check > "$work/out"
assert_eq "deploy failed: run 52 is not an SSH connection failure; not rerun" "$(cat "$work/out")" "a manual run counts by its head_sha"

finish "ship deploy rerun"
