#!/usr/bin/env bash
# .claude/skills/ship/ship.sh deploy_failure_check: while it waits for the live images, a failed Deploy run of the shipped
# commit is rerun with `gh run rerun --failed`, at most once, and only when its log carries deploy-ssh-unreachable (the SSH
# connection never reached the server, so nothing ran there). Every other failure is only reported. The function is cut out
# of the script (the script itself ships) and run against a fake gh: nothing reaches GitHub.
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

# A fake gh. `gh api ...` answers with $run_line (the line the real jq filter would print: "<id> <status> <conclusion> <attempt>");
# `gh run view <id> --log-failed` with $run_log; `gh run rerun <id> --failed` is recorded and exits with $rerun_status.
run_line=""
run_log=""
rerun_status=0
# shellcheck disable=SC2317,SC2329 # called by deploy_failure_check, defined by the eval above
gh() {
  case "$1 $2" in
    "api repos/{owner}/{repo}/actions/workflows/deploy.yml/runs?branch=main&per_page=30") printf '%s\n' "$run_line" ;;
    "run view") printf '%s' "$run_log" ;;
    "run rerun") printf '%s\n' "$*" >> "$work/reruns"; return "$rerun_status" ;;
    *) echo "unexpected gh call: $*" >&2; return 1 ;;
  esac
}

# shellcheck disable=SC2034 # read by the function eval'd above
reset() { rerun_attempt=""; failure_seen=""; rm -f "$work/reruns"; rerun_status=0; run_log=""; run_line=""; }
reruns() { if [[ -f "$work/reruns" ]]; then wc -l < "$work/reruns" | tr -d ' '; else echo 0; fi; }
ssh_log='deploy-ssh-unreachable: the SSH connection never reached the server (round 3, the last); nothing ran on the server.'

# The function keeps state (the rerun already made), so it is called in this shell with its output in a file, never in $(...).
reset
run_line="4242 completed failure 1"; run_log="$ssh_log"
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
run_line="4242 completed failure 2"; run_log="$ssh_log"
deploy_failure_check > "$work/out4"
assert_eq "1" "$(reruns)" "a rerun that fails again is not rerun a second time"
assert_contains "$(cat "$work/out4")" "deploy rerun: run 4242 failed again (attempt 2); not rerun again" "and says so"
deploy_failure_check > "$work/out5"
assert_eq "" "$(cat "$work/out5")" "reported once"

# Any other failure: reported, never rerun.
reset
run_line="4243 completed failure 1"; run_log='##[error]Process completed with exit code 1.
Migration rehearsal failed'
deploy_failure_check > "$work/out"
assert_eq "0" "$(reruns)" "a failed migration rehearsal is not rerun"
assert_contains "$(cat "$work/out")" "deploy failed: run 4243 is not an SSH connection failure; not rerun" "and is reported"

reset
run_line="4244 completed failure 1"; run_log='client_loop: send disconnect: Broken pipe
SSH connection attempt 1 did not reach the server; trying again in 20 s.'
deploy_failure_check > "$work/out"
assert_eq "0" "$(reruns)" "a session dropped after login (even after an earlier timeout) is not rerun"

# The rerun cannot be requested.
reset
rerun_status=1
run_line="4245 completed failure 1"; run_log="$ssh_log"
deploy_failure_check > "$work/out"
assert_contains "$(cat "$work/out")" "deploy rerun: run 4245 could not be requested" "a rerun gh refuses is reported"
deploy_failure_check > "$work/out"
assert_eq "1" "$(reruns)" "and not tried again"

# Nothing to do.
reset
for line in "" "4246 completed success 1" "4246 in_progress - 1" "4246 queued - 1" "4246 completed cancelled 1" "4246 completed skipped 1"; do
  run_line="$line"; run_log="$ssh_log"
  deploy_failure_check > "$work/out"
  assert_eq "0" "$(reruns)" "no rerun for: '${line:-no run yet}'"
  assert_eq "" "$(cat "$work/out")" "and no output for: '${line:-no run yet}'"
done

# A log that cannot be read yet is looked at again on the next poll, then handled.
reset
run_line="4247 completed failure 1"; run_log=""
deploy_failure_check > "$work/out"
assert_eq "0" "$(reruns)" "an unreadable log is not rerun"
run_log="$ssh_log"
deploy_failure_check > "$work/out"
assert_eq "1" "$(reruns)" "but is rerun once it can be read and is an SSH connection failure"

# The commit must be a full sha: nothing is asked of GitHub otherwise.
reset
# shellcheck disable=SC2034 # read by the function eval'd above
full="main"
run_line="4248 completed failure 1"; run_log="$ssh_log"
deploy_failure_check > "$work/out"
assert_eq "0" "$(reruns)" "a ref that is not a full sha is never matched"

finish "ship deploy rerun"
