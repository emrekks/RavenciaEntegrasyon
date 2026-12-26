#!/usr/bin/env bash
# .claude/skills/ship/ship.sh and the one queue for main. By default ship.sh pushes codex/<topic>, dispatches the Ship workflow
# for that commit, follows the run and prints the run's result lines (the same lines as its local path, so sessions read them
# as before); it never pushes main itself. Only when the dispatch is refused, or with SHIP_LOCAL=1, it ships from here, and
# then it takes the GitHub queue's lock (.github/ship/queue.sh: a local ticket with a heartbeat) before it touches main, so it
# waits for a Ship run that holds the lock. The whole script runs in a throwaway repository whose origin is a local bare
# repository; gh (ship-gh-fake.sh) and ssh are stand-ins on PATH: nothing reaches GitHub or the server.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
ship="$repository_root/.claude/skills/ship/ship.sh"
queue_sh="$repository_root/.github/ship/queue.sh"
echo "ship dispatch"

work="$(mktemp -d)"
pids=()
cleanup() {
  local pid
  for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
  rm -rf -- "$work"
}
trap cleanup EXIT
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1
export GH_REPO=owner/repo SHIP_API_RETRY_SECONDS=0
export SHIP_RUN_POLL_SECONDS=0 SHIP_RUN_FIND_POLL_SECONDS=0 SHIP_RUN_FIND_TRIES=3
export SHIP_POLL_SECONDS=1 SHIP_VALIDATE_POLL_SECONDS=0 SHIP_LIVE_TRIES=4 SHIP_LIVE_POLL_SECONDS=1 SHIP_KEEP_SECONDS=1
export SHIP_QUEUE_POLL_SECONDS=0.2 SHIP_QUEUE_CONFIRM_SECONDS=0.3 SHIP_QUEUE_BEAT_SECONDS=1 SHIP_IDLE_POLL_SECONDS=0.5
export SHIP_TEST_STATE="$work/state" SHIP_TEST_REMOTE="$work/remote.git"
unset SHIP_LOCAL GITHUB_STEP_SUMMARY GITHUB_OUTPUT
mkdir -p "$work/bin"
ln -s "$tests_dir/ship-gh-fake.sh" "$work/bin/gh"
# ssh (ravencia-ro images): the server runs whatever main is now, edge, api and worker alike.
cat > "$work/bin/ssh" <<'STUB'
#!/usr/bin/env bash
short="$(git --git-dir="$SHIP_TEST_REMOTE" rev-parse main)"
short="${short:0:12}"
printf 'marketplacehub-edge:manual-%s\nmarketplacehub-app:manual-%s\nmarketplacehub-app:manual-%s\n' "$short" "$short" "$short"
STUB
chmod +x "$work/bin/ssh"
export RAVENCIA_SSH_HOST=ravencia-ro@203.0.113.9
export PATH="$work/bin:$PATH"

# A repository with one topic worktree, a commit ahead of main; a fresh fake GitHub.
setup() {
  rm -rf "$work/remote.git" "$work/repo" "$work/wt" "$SHIP_TEST_STATE"
  mkdir -p "$SHIP_TEST_STATE/ship-run"
  git init --quiet --bare --initial-branch=main "$work/remote.git"
  git init --quiet --initial-branch=main "$work/repo"
  cd "$work/repo"
  git config core.autocrlf false
  mkdir -p deploy/scripts
  cp "$repository_root/deploy/scripts/release-scope.sh" deploy/scripts/
  printf 'one\n' > a.txt
  git add --all
  git commit --quiet -m base
  git remote add origin "$work/remote.git"
  git push --quiet origin main
  git fetch --quiet origin
  base="$(git rev-parse HEAD)"
  git worktree add --quiet -b topic "$work/wt" main
  printf 'two\n' >> "$work/wt/a.txt"
  git -C "$work/wt" commit --quiet --all -m "topic"
  sha="$(git -C "$work/wt" rev-parse HEAD)"
  common="$(git rev-parse --path-format=absolute --git-common-dir)"
}
run_ship() { code=0; (cd "$work/wt" && bash "$ship" topic) > "$work/out" 2>&1 || code=$?; out="$(cat "$work/out")"; }
remote_main() { git --git-dir="$work/remote.git" rev-parse main; }
remote_branch() { git --git-dir="$work/remote.git" rev-parse --verify --quiet "refs/heads/$1" || echo none; }
has_line() { if grep -qxF -- "$2" <<<"$1"; then pass "$3"; else fail "$3 (no line '$2' in: ${1:0:600})"; fi; }
# A Ship job log as GitHub serves it: a BOM, "<time> <text>" lines, its own markers and the step scripts it echoes (colour
# codes first; this one holds a result line's words inside its script text).
log_of() {
  local t="2026-12-21T10:00:00.1234567Z" line
  printf '\xEF\xBB\xBF%s Current runner version: 2.338.2\r\n' "$t"
  # shellcheck disable=SC2016 # the literal script text GitHub echoes
  printf '%s ##[group]Run bash .github/ship/ship-actions.sh validate "$SHA" "$BRANCH"\n' "$t"
  # shellcheck disable=SC2016 # the literal script text GitHub echoes
  printf '%s \033[36;1mbash .github/ship/ship-actions.sh validate "$SHA" "$BRANCH" || { echo "not pushed: the merge with main failed Validate"; exit 1; }\033[0m\n' "$t"
  printf '%s ##[endgroup]\n' "$t"
  for line in "$@"; do printf '%s %s\n' "$t" "$line"; done
}

echo "dispatch: a green run"
setup
printf 'queued -\nin_progress -\nin_progress -\nin_progress -\ncompleted success\n' > "$SHIP_TEST_STATE/ship-run/states"
printf 'Validate\nQueue for main\nPush main\n' > "$SHIP_TEST_STATE/ship-run/steps"
log_of "sha=$sha branch=codex/topic" "validate run: 4242" "validate=0 (success)" "ship ticket: 1797809887542-777-1" \
  "ship lock: held by this run" "main has not moved" "pushed" "ship lock: released" "deploy: run 9 succeeded" \
  "live: marketplacehub-edge:manual-${sha:0:12} marketplacehub-app:manual-${sha:0:12} marketplacehub-app:manual-${sha:0:12}" \
  > "$SHIP_TEST_STATE/ship-run/log"
run_ship
assert_eq 0 "$code" "a green Ship run ends well"
assert_eq "$sha" "$(remote_branch codex/topic)" "the branch is pushed first"
assert_contains "$(cat "$SHIP_TEST_STATE/calls.log")" "workflow run ship.yml --ref main -f topic=topic -f sha=$sha" \
  "the Ship workflow is dispatched on main for the topic and the commit"
assert_eq "$base" "$(remote_main)" "ship.sh never pushes main itself: the run does"
has_line "$out" "check:fast skipped: no node_modules in src/MarketplaceHub.Web (bash .claude/scripts/link-web-deps.sh)" "check:fast runs before the push"
has_line "$out" "ship run: 777 https://github.com/owner/repo/actions/runs/777" "the run it follows is named"
has_line "$out" "ship run step: Queue for main" "the step in progress is said"
has_line "$out" "validate=0 (success)" "the run's validate line is printed as ship.sh prints it"
has_line "$out" "ship lock: held by this run" "the queue lines too"
has_line "$out" "pushed" "and its pushed line, without the log's time"
has_line "$out" "live: marketplacehub-edge:manual-${sha:0:12} marketplacehub-app:manual-${sha:0:12} marketplacehub-app:manual-${sha:0:12}" "and its live line"
assert_not_contains "$out" "the merge with main failed Validate" "a step script GitHub echoes never passes for a result line"
assert_not_contains "$out" "Current runner version" "neither does the runner's own output"
assert_not_contains "$out" "2026-12-21T10:00:00" "no line keeps the log's time"
assert_not_contains "$(cat "$SHIP_TEST_STATE/calls.log")" "actions/runs?branch=" "the run waits for Validate, not ship.sh"
assert_eq "" "$(cat "$SHIP_TEST_STATE/refs.log" 2>/dev/null)" "ship.sh takes no queue ref of its own: the run does"
assert_not_contains "$(cat "$SHIP_TEST_STATE/calls.log")" "train=false" "a ship rides in a train unless asked otherwise"

echo "dispatch: a run another ship's train took along"
setup
printf 'in_progress -\ncompleted success\n' > "$SHIP_TEST_STATE/ship-run/states"
printf 'Queue for main\nWait for Deploy\n' > "$SHIP_TEST_STATE/ship-run/steps"
train_sha="$(printf 'e%.0s' {1..40})"
log_of "sha=$sha branch=codex/topic" "ship ticket: 1797809887542-777-1" "train: codex/other took this commit along" "sha=$train_sha" \
  "pushed (train: codex/other codex/topic)" "ship lock: released" "deploy: run 9 succeeded" "the release ${train_sha:0:12} carries ${train_sha:0:12}" \
  "live: marketplacehub-edge:manual-${train_sha:0:12} marketplacehub-app:manual-${train_sha:0:12} marketplacehub-app:manual-${train_sha:0:12}" \
  > "$SHIP_TEST_STATE/ship-run/log"
SHIP_TRAIN=0 run_ship
assert_eq 0 "$code" "a run taken along by a train ends well on its live line"
has_line "$out" "train: codex/other took this commit along" "the train lines pass as result lines"
has_line "$out" "pushed (train: codex/other codex/topic)" "with the train's push"
assert_contains "$(cat "$SHIP_TEST_STATE/calls.log")" "workflow run ship.yml --ref main -f topic=topic -f sha=$sha -f train=false" \
  "SHIP_TRAIN=0 asks the run to ship alone"

echo "dispatch: a red Validate"
setup
printf 'in_progress -\ncompleted failure\n' > "$SHIP_TEST_STATE/ship-run/states"
printf 'Validate\n' > "$SHIP_TEST_STATE/ship-run/steps"
log_of "sha=$sha branch=codex/topic" "validate run: 4242" "validate=1 (failure)" "failed job: backend (unit-2)" \
  "##[error]Process completed with exit code 1." > "$SHIP_TEST_STATE/ship-run/log"
printf 'backend\tTest\t  Failed MarketplaceHub.Tests.OrderTests.Totals [FAIL]\nbackend\tTest\tsome other output\n' > "$SHIP_TEST_STATE/validate-failed-log"
run_ship
assert_eq 1 "$code" "a red Validate fails the ship"
has_line "$out" "validate=1 (failure)" "with ship.sh's validate line"
has_line "$out" "failed job: backend (unit-2)" "and the failed job"
assert_contains "$out" "Failed MarketplaceHub.Tests.OrderTests.Totals [FAIL]" "and the failing tests of the Validate run the Ship run named"
assert_not_contains "$out" "some other output" "only the failing test lines"
assert_not_contains "$out" "ship run 777 ended" "no extra line: the validate line explains it"
assert_not_contains "$out" "Process completed" "GitHub's error marker does not pass"
assert_eq "$base" "$(remote_main)" "main is untouched"

echo "dispatch: a Validate that was red early"
# The Ship run stopped at the first failed job; that Validate is still ending, and gh refuses --log-failed for it.
setup
printf 'in_progress -\ncompleted failure\n' > "$SHIP_TEST_STATE/ship-run/states"
printf 'Validate\n' > "$SHIP_TEST_STATE/ship-run/steps"
log_of "sha=$sha branch=codex/topic" "validate run: 4242" "validate=1 (failure)" "failed job: backend (unit-2)" \
  "validate: the rest of run 4242 is not waited for" "not pushed: the release failed Validate" > "$SHIP_TEST_STATE/ship-run/log"
mkdir -p "$SHIP_TEST_STATE/validate-job-log"
printf '51\n52\n53\n' > "$SHIP_TEST_STATE/validate-failed-jobs"
printf '2026-12-26T10:00:00Z   Failed MarketplaceHub.Tests.OrderTests.Totals [FAIL]\n2026-12-26T10:00:01Z some other output\n' > "$SHIP_TEST_STATE/validate-job-log/52"
{
  for n in $(seq 1 25); do echo "2026-12-26T10:00:00Z   ok   ssh error class $n"; done
  printf '2026-12-26T10:00:02Z %s\n' "Measurement family grew" "##[error]Measurement code may not grow" "Post job cleanup, no error here"
} > "$SHIP_TEST_STATE/validate-job-log/53"
run_ship
assert_eq 1 "$code" "a Validate that was red early fails the ship"
has_line "$out" "validate: the rest of run 4242 is not waited for" "the run says that it did not wait"
assert_contains "$out" "Failed MarketplaceHub.Tests.OrderTests.Totals [FAIL]" "and the failing tests come from the failed jobs' own logs"
assert_not_contains "$out" "some other output" "only the failing test lines"
assert_not_contains "$out" "ssh error class" "a check that passed is no failing test, whatever words it holds"
has_line "$out" "Measurement family grew" "a job without a failing test shows the last lines before its error"
has_line "$out" "##[error]Measurement code may not grow" "and the error"
assert_not_contains "$out" "Post job cleanup" "but not what came after"
assert_not_contains "$out" "Not Found" "a job without a log is passed over"

echo "dispatch: gh names no run"
setup
touch "$SHIP_TEST_STATE/ship-run/no-url"
# Another run of the same topic a minute before the dispatch, then this dispatch's run and a later one.
printf '%s %s\n' 700 "$(date -u -d '-60 seconds' +%FT%TZ)" 778 "$(date -u -d '+40 seconds' +%FT%TZ)" \
  777 "$(date -u -d '+30 seconds' +%FT%TZ)" > "$SHIP_TEST_STATE/ship-run/listed"
printf 'completed success\n' > "$SHIP_TEST_STATE/ship-run/states"
printf 'Live\n' > "$SHIP_TEST_STATE/ship-run/steps"
log_of "pushed" "live: marketplacehub-edge:manual-${sha:0:12}" > "$SHIP_TEST_STATE/ship-run/log"
run_ship
assert_eq 0 "$code" "the run is found in the list"
has_line "$out" "ship run: 777 https://github.com/owner/repo/actions/runs/777" "the earliest run after the dispatch, not an earlier one of the same topic"
setup
touch "$SHIP_TEST_STATE/ship-run/no-url"
printf '%s %s\n' 700 "$(date -u -d '-60 seconds' +%FT%TZ)" > "$SHIP_TEST_STATE/ship-run/listed"
run_ship
assert_eq 1 "$code" "a dispatch whose run never appears fails"
assert_contains "$out" "not pushed: ship run not found: the dispatch was accepted but no Ship run of codex/topic appeared" "and says so"
assert_not_contains "$out" "local fallback" "it does not ship from here as well: the run may still come"

echo "result lines of a run that ended without one"
definition="$(sed -n '/^result_pattern=/p; /^run_lines() {/,/^}/p; /^report_run() {/,/^}/p' "$ship")"
[[ "$definition" == *"report_run() {"* && "$definition" == *"run_lines() {"* ]] || { echo "report_run not found in ship.sh" >&2; exit 1; }
eval "$definition"
report() { local log="$work/report.log"; log_of "$@" > "$log"; code=0; out="$(report_run 777 "$conclusion" "$log")" || code=$?; }
conclusion=cancelled; report "sha=$sha branch=codex/topic" "validate=0 (success)" "ship ticket: 1-777-1"
assert_eq 1 "$code" "a run cancelled before the push fails"
has_line "$out" "not pushed: ship run 777 ended cancelled" "with a not pushed line"
conclusion=failure; report "validate=0 (success)" "pushed" "live check unavailable: the secrets must both be set"
has_line "$out" "not live yet: ship run 777 ended failure after the push" "a run that failed after the push says not live yet"
has_line "$out" "live check unavailable: the secrets must both be set" "after the live check's own line"
conclusion=failure; report "not pushed: main moved outside ship"
assert_eq "not pushed: main moved outside ship" "$out" "a run's own not pushed line is the last word"
conclusion=failure; report "sha=$sha branch=codex/topic" "main moved: merging origin/main" "sha=0123" "validate=1 (failure)" "not pushed: the merge with main failed Validate"
has_line "$out" "main moved: merging origin/main" "a moved main is said as ship.sh says it"
has_line "$out" "not pushed: the merge with main failed Validate" "so is a red merge"
conclusion=failure; report "not pushed: waited 170 min for the ship lock; ship again"
assert_eq "not pushed: waited 170 min for the ship lock; ship again" "$out" "a run that waited too long for the lock"
conclusion=success; report "pushed" "web-only release: api/worker keep 0123456789ab" "live: marketplacehub-edge:manual-${sha:0:12}"
assert_eq 0 "$code" "a green run with its live line is live"
has_line "$out" "web-only release: api/worker keep 0123456789ab" "the web-only line passes"
conclusion=success; report "pushed" "deploy: run 700 succeeded" "live check failed: the read-only request exited with 255 (connection timed out)" "live (deploy verified; read-only check unreachable: connection timed out)"
assert_eq 0 "$code" "a green run whose read-only check never reached the server but whose Deploy verified the release is live"
has_line "$out" "live (deploy verified; read-only check unreachable: connection timed out)" "its deploy-verified live line passes"
has_line "$out" "live check failed: the read-only request exited with 255 (connection timed out)" "with the class of each failed read"
conclusion=success; code=0; out="$(report_run 777 success "$work/missing.log")" || code=$?
assert_eq "0|live: ship run 777 succeeded (its log could not be read)" "$code|$out" "a green run whose log cannot be read is still live (its Live step passed)"

echo "fallback: the dispatch is refused, the local ship waits in the GitHub queue"
setup
touch "$SHIP_TEST_STATE/dispatch-refused"
# A Ship run holds the GitHub lock: its ticket and lock ref, both older than anything the local ship takes.
mkdir -p "$SHIP_TEST_STATE/gh-runs" "$SHIP_TEST_STATE/refs/heads/ship-queue" "$SHIP_TEST_STATE/refs/heads/ship-lock"
echo "in_progress 1 Ship cloud-topic" > "$SHIP_TEST_STATE/gh-runs/4242"
echo "$base" > "$SHIP_TEST_STATE/refs/heads/ship-queue/1000000000000-4242-1"
echo "$base" > "$SHIP_TEST_STATE/refs/heads/ship-lock/1000000000000-4242-1"
code=0
( (cd "$work/wt" && bash "$ship" topic) > "$work/out" 2>&1 || code=$?; echo "$code" > "$work/code" ) &
pids=("$!")
for _ in $(seq 1 120); do grep -q "waiting for ship lock" "$work/out" 2>/dev/null && break; sleep 0.5; done
sleep 3
assert_contains "$(cat "$work/out")" "waiting for ship lock: Ship cloud-topic" "the local ship waits for the Ship run that holds the lock"
assert_eq "$base" "$(remote_main)" "and does not touch main meanwhile"
waiting_refs="$(cat "$SHIP_TEST_STATE/refs.log")"
rm -f "$SHIP_TEST_STATE/refs/heads/ship-queue/1000000000000-4242-1" "$SHIP_TEST_STATE/refs/heads/ship-lock/1000000000000-4242-1"
for _ in $(seq 1 120); do [[ -f "$work/code" ]] && break; sleep 0.5; done
wait "${pids[@]}" 2>/dev/null || true
pids=()
out="$(cat "$work/out")" code="$(cat "$work/code" 2>/dev/null || echo none)"
assert_eq 0 "$code" "once the Ship run left, the local ship ends well"
assert_contains "$out" "ship workflow unavailable: the dispatch was refused (could not create workflow dispatch event" "it says why it ships from here"
has_line "$out" "local fallback: shipping from this computer, in the same GitHub queue" "and that it uses the same queue"
has_line "$out" "ship lock: held by this run" "it holds the GitHub lock"
has_line "$out" "pushed" "before it pushes main"
assert_eq "$sha" "$(remote_main)" "main is the commit (a fast-forward)"
assert_contains "$out" "live: marketplacehub-edge:manual-${sha:0:12}" "and it waits for the live images as before"
ticket="$(sed -n 's#^+ refs/heads/ship-queue/##p' "$SHIP_TEST_STATE/refs.log" | head -1)"
if [[ "$ticket" =~ ^[0-9]{13}-0-[0-9]+$ ]]; then pass "its ticket is a local one (run id 0)"; else fail "its ticket is a local one (got '$ticket')"; fi
first_beat="$(grep -n "^+ refs/heads/ship-beat/$ticket/" "$SHIP_TEST_STATE/refs.log" | head -1 | cut -d: -f1)"
ticket_line="$(grep -n "^+ refs/heads/ship-queue/$ticket\$" "$SHIP_TEST_STATE/refs.log" | cut -d: -f1)"
if [[ -n "$first_beat" && -n "$ticket_line" ]] && ((first_beat < ticket_line)); then pass "its first heartbeat comes before the ticket"; else fail "its first heartbeat comes before the ticket"; fi
if (($(grep -c "^+ refs/heads/ship-beat/$ticket/" <<<"$waiting_refs") >= 2)); then pass "the heartbeat is renewed while it waits"; else fail "the heartbeat is renewed while it waits"; fi
assert_not_contains "$waiting_refs" "+ refs/heads/ship-lock/" "it announced no lock ref while the Ship run held the lock"
assert_contains "$(cat "$SHIP_TEST_STATE/refs.log")" "+ refs/heads/ship-lock/$ticket" "it took the lock ref after the run left"
assert_eq "" "$(cd "$SHIP_TEST_STATE" && find refs -type f | tr '\n' ' ')" "every ticket, lock and heartbeat ref is given back"
if [[ ! -e "$common/ship.lock" ]]; then pass "the local lock is free afterwards"; else fail "the local lock is still held"; fi
assert_eq "" "$(find "$common" -maxdepth 1 -name 'ship-ticket-*')" "no ticket file is left behind"

echo "fallback: it waits until no Ship run is queued or running"
setup
touch "$SHIP_TEST_STATE/dispatch-refused"
# A running Ship run (it may have the queue.sh of an older main) and one that started 400 minutes ago (past the job's limit).
printf '%s %s\n' 5151 "$(date -u +%FT%TZ)" 5150 "$(date -u -d '-400 minutes' +%FT%TZ)" > "$SHIP_TEST_STATE/active-ship-runs"
rm -f "$work/code"
( rc=0; (cd "$work/wt" && bash "$ship" topic) > "$work/out" 2>&1 || rc=$?; echo "$rc" > "$work/code" ) &
pids=("$!")
for _ in $(seq 1 120); do grep -q "waiting for Ship runs" "$work/out" 2>/dev/null && break; sleep 0.5; done
sleep 2
has_line "$(cat "$work/out")" "waiting for Ship runs to finish before the GitHub queue: 5151" "the local ship waits for the running Ship run, not the one past the job's limit"
assert_eq "" "$(grep 'ship-queue' "$SHIP_TEST_STATE/refs.log" 2>/dev/null)" "and takes no ticket meanwhile"
rm -f "$SHIP_TEST_STATE/active-ship-runs"
for _ in $(seq 1 120); do [[ -f "$work/code" ]] && break; sleep 0.5; done
wait "${pids[@]}" 2>/dev/null || true
pids=()
assert_eq 0 "$(cat "$work/code" 2>/dev/null || echo none)" "once the run ended, it ships"
assert_contains "$(cat "$SHIP_TEST_STATE/refs.log")" "+ refs/heads/ship-lock/" "through the GitHub lock"

echo "fallback: the GitHub lock is lost before the push"
setup
touch "$SHIP_TEST_STATE/dispatch-refused" "$SHIP_TEST_STATE/drop-lock-on-validate"
# main moved: the ship merges it and validates the merge; meanwhile another ship takes the lock.
git -C "$work/repo" checkout --quiet main
printf 'other\n' > "$work/repo/b.txt"
git -C "$work/repo" add b.txt
git -C "$work/repo" commit --quiet -m other
git -C "$work/repo" push --quiet origin main
moved="$(remote_main)"
run_ship
assert_eq 1 "$code" "a ship whose GitHub lock went stops"
has_line "$out" "main moved: merging origin/main" "after merging the moved main"
has_line "$out" "not pushed: lost the ship lock (another ship took it)" "and says so before the push"
assert_not_contains "$out" $'\npushed\n' "nothing says pushed"
assert_eq "$moved" "$(remote_main)" "main is untouched"
assert_contains "$(cat "$SHIP_TEST_STATE/refs.log")" "(taken)" "the lock was taken while it validated (the fake did it)"
assert_eq "" "$(cd "$SHIP_TEST_STATE" && find refs -type f | tr '\n' ' ')" "its ticket and heartbeats are given back"

echo "heartbeat: failures are said, the stop file ends it"
setup
export SHIP_QUEUE_LOCAL=1 SHIP_TICKET_FILE="$work/beat-ticket"
bash "$queue_sh" enter "$base" > /dev/null
touch "$SHIP_TEST_STATE/refuse-beats"
sleep 300 &
holder=$!
bash "$queue_sh" beat "$holder" > "$work/beat.out" 2>&1 &
beat=$!
for _ in $(seq 1 60); do grep -q "heartbeat failing" "$work/beat.out" && break; sleep 0.5; done
assert_contains "$(cat "$work/beat.out")" "ship lock heartbeat failing: 2 in a row could not be written (GitHub API)" "two failed heartbeats in a row are said"
rm -f "$SHIP_TEST_STATE/refuse-beats"
before="$(grep -c '^+ refs/heads/ship-beat/' "$SHIP_TEST_STATE/refs.log")"
for _ in $(seq 1 60); do (($(grep -c '^+ refs/heads/ship-beat/' "$SHIP_TEST_STATE/refs.log") > before)) && break; sleep 0.5; done
touch "$work/beat-ticket.stop"
ended=no
for _ in $(seq 1 10); do kill -0 "$beat" 2>/dev/null || { ended=yes; break; }; sleep 0.5; done
assert_eq yes "$ended" "the stop file ends the heartbeat within seconds"
kill "$holder" 2>/dev/null || true
wait "$beat" 2>/dev/null || true
bash "$queue_sh" leave > /dev/null
assert_eq "" "$(cd "$SHIP_TEST_STATE" && find refs -type f | tr '\n' ' ')" "after leave no heartbeat ref is left"
unset SHIP_QUEUE_LOCAL SHIP_TICKET_FILE

echo "fallback: SHIP_LOCAL=1 never dispatches"
setup
code=0
(cd "$work/wt" && SHIP_LOCAL=1 bash "$ship" topic) > "$work/out" 2>&1 || code=$?
out="$(cat "$work/out")"
assert_eq 0 "$code" "a local ship ends well"
assert_not_contains "$(cat "$SHIP_TEST_STATE/calls.log")" "workflow run" "no dispatch"
assert_contains "$(cat "$SHIP_TEST_STATE/refs.log")" "+ refs/heads/ship-lock/" "it takes the GitHub lock all the same"
assert_eq "$sha" "$(remote_main)" "and ships"

echo "fallback: GitHub refuses the ticket"
setup
touch "$SHIP_TEST_STATE/dispatch-refused"
mkdir -p "$SHIP_TEST_STATE/refs/heads"
# A file where the ship-beat directory would be: every ref under it is refused.
touch "$SHIP_TEST_STATE/refs/heads/ship-beat"
run_ship
assert_eq 1 "$code" "without a ticket the local ship stops"
has_line "$out" "not pushed: the ship ticket could not be taken (GitHub API)" "with the queue's line"
assert_eq "$base" "$(remote_main)" "main is untouched"

echo "the real script"
script="$(cat "$ship")"
assert_not_contains "$script" "push -f" "nothing is force-pushed"
assert_not_contains "$script" "--force" "nothing is force-pushed"
# shellcheck disable=SC2016 # the literal text of ship.sh
assert_contains "$script" 'gh workflow run ship.yml --ref main -f "topic=$ship_topic" -f "sha=$full"' "the dispatch names the topic and the commit"
finish "test-ship-dispatch"
