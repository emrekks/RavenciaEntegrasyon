#!/usr/bin/env bash
# .claude/scripts/cloud-ship.sh, the one command that takes a cloud session's change to live: what it refuses, that it finds its own Ship
# run and no other ship's, that a command that was cut off goes on without a second dispatch, that a network error does not end the
# wait, what it prints of a red run, and that only a "live:" line ends it well. The whole script runs in a throwaway repository whose origin is
# a local bare repository; gh is a stand-in that keeps GitHub as files: nothing reaches GitHub or the server.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
script="$repository_root/.claude/scripts/cloud-ship.sh"
echo "cloud ship"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1 GH_REPO=owner/repo HOME="$work/home" FAKE="$work/gh"
export CLOUD_SHIP_POLL_SECONDS=0 CLOUD_SHIP_SHORT_POLL_SECONDS=0 CLOUD_SHIP_FIND_TRIES=3
mkdir -p "$work/bin" "$HOME"

# The fake prints what gh's --jq would print of GitHub's answer. Its files, under $FAKE:
#   ships              the Ship runs, newest first: "<id> <status> <title>"
#   dispatch           what a dispatch of ship.yml does: id (answers with run 600), silent (starts run 600, no answer with its id), lost
#                      (starts run 600, the connection breaks), nothing (breaks before it starts), refused
#   polls/<run>        the ship job, one "<job> <status> <conclusion> <step>" line a look, the last repeating; "error": no answer
#   failed/<run>       its failed jobs: "<job> <name>";  logs/<job>  a log;  want  the queue's train marks
cat >"$work/bin/gh" <<'SH'
#!/usr/bin/env bash
set -u
[[ "$1" == api ]] || { echo "unknown command: only gh api works in a cloud session" >&2; exit 1; }
shift
method=GET endpoint="" fields="" filter=""
while (($#)); do
  case "$1" in
    -X) method="$2"; shift 2 ;;
    -f) fields+=" $2"; shift 2 ;;
    -H) shift 2 ;;
    --jq) filter="$2"; shift 2 ;;
    --allow-escape-sequences) shift ;;
    *) endpoint="$1"; shift ;;
  esac
done
path="${endpoint#repos/owner/repo/}"
echo "$method $path$fields" >>"$FAKE/calls"
start_run() { local title; title="$(sed -nE 's/.*inputs\[topic\]=([^ ]+).*/\1/p' <<<"$fields")"; sed -i "1i 600 queued Ship $title" "$FAKE/ships"; }
broken() { echo "error connecting to api.github.com" >&2; exit 1; }
case "$method $path" in
  "POST actions/workflows/ship.yml/dispatches")
    case "$(cat "$FAKE/dispatch")" in
      id) start_run; echo 600 ;;
      silent) start_run ;;
      lost) start_run; broken ;;
      nothing) broken ;;
      refused) echo "gh: Resource not accessible (HTTP 403)" >&2; exit 1 ;;
    esac ;;
  "POST actions/workflows/live-check.yml/dispatches") if [[ "$fields" == *=status* ]]; then echo 801; else echo 802; fi ;;
  "GET actions/workflows/ship.yml/runs"*) cat "$FAKE/ships" ;;
  "GET actions/workflows/live-check.yml/runs"*) echo 700 ;;
  "GET git/matching-refs/heads/ship-train/") cat "$FAKE/want" 2>/dev/null ;;
  "GET actions/runs/80"[12]/jobs) echo "90${path:15:1}" ;;
  "GET actions/runs/80"[12]) echo success ;;
  "GET actions/runs/"*/jobs"?"*) id="${path#actions/runs/}"; cat "$FAKE/failed/${id%%/*}" 2>/dev/null ;;
  "GET actions/runs/"*/jobs)
    id="${path#actions/runs/}" id="${id%%/*}" file="$FAKE/polls/${id%%/*}"
    [[ -f "$file" ]] || exit 0
    line="$(head -n 1 "$file")"
    if (($(grep -c '' "$file") > 1)); then sed -i 1d "$file"; fi
    [[ "$line" != error ]] || broken
    echo "$line" ;;
  "GET actions/runs/"*)
    id="${path#actions/runs/}"
    title="$(sed -n "s/^$id [a-z_]* //p" "$FAKE/ships")"
    if [[ "$id" == 555 ]]; then echo ".github/workflows/ci.yml Validate"; exit 0; fi
    [[ -n "$title" ]] || { echo "gh: Not Found (HTTP 404)" >&2; exit 1; }
    if [[ "$filter" == *.path* ]]; then echo ".github/workflows/ship.yml $title"; else echo "in_progress -"; fi ;;
  "GET actions/jobs/"*/logs) id="${path#actions/jobs/}"; cat "$FAKE/logs/${id%%/*}" 2>/dev/null || { echo "gh: Not Found (HTTP 404)" >&2; exit 1; } ;;
  "GET actions/jobs/"*) echo "${FAKE_LIVE_STEP:-success}" ;;
  *) echo "fake gh: unhandled $method $path (HTTP 400)" >&2; exit 1 ;;
esac
SH
chmod +x "$work/bin/gh"
export PATH="$work/bin:$PATH"

# A log as GitHub serves it: a BOM, times, an echoed step script that holds a result line's words, colours.
log_of() {
  local t="2026-12-21T10:00:00.1234567Z" line
  printf '\xEF\xBB\xBF%s Current runner version: 2.338.2\r\n' "$t"
  printf '%s \033[36;1mlive: from an echoed script\033[0m\n' "$t"
  for line in "$@"; do printf '%s %s\n' "$t" "$line"; done
}
setup() {
  rm -rf "$work/remote.git" "$work/repo" "$FAKE" "$HOME/.cache"
  mkdir -p "$FAKE/polls" "$FAKE/failed" "$FAKE/logs"
  git init -q --bare --initial-branch=main "$work/remote.git"
  git init -q --initial-branch=main "$work/repo"
  cd "$work/repo"
  git config core.autocrlf false
  mkdir -p .claude/scripts
  # shellcheck disable=SC2016 # expanded when the stand-in runs
  printf 'echo "ready ran"; exit "${READY_STATUS:-0}"\n' >.claude/scripts/ready.sh
  git add -A && git commit -qm base
  git remote add origin "$work/remote.git"
  git push -q origin main
  git switch -qc codex/topic
  echo change >a.txt && git add a.txt && git commit -qm change
  sha="$(git rev-parse HEAD)"
  # An earlier ship of this topic, and other topics' ships before and after it.
  printf '%s\n' "590 in_progress Ship other" "580 completed Ship topic" "570 completed Ship topic-two" >"$FAKE/ships"
  echo id >"$FAKE/dispatch"
  echo "9001 completed success" >"$FAKE/polls/600"
  live="live: marketplacehub-edge:manual-${sha:0:12} marketplacehub-app:manual-${sha:0:12} marketplacehub-app:manual-${sha:0:12}"
  log_of "sha=$sha branch=codex/topic" "validate run: 77" "validate=0 (success)" "pushed" "$live" >"$FAKE/logs/9001"
  log_of "container=marketplacehub-api-7 image=marketplacehub-app:manual-0123 state=running health=healthy restarts=0" "status: 1 container(s)" >"$FAKE/logs/901"
  log_of "errors api since 30m: 0 line(s)" "some other output" >"$FAKE/logs/902"
}
run() { code=0; (cd "$work/repo" && bash "$script" "$@") >"$work/out" 2>&1 || code=$?; out="$(cat "$work/out")"; }
dispatches() { grep -c '^POST actions/workflows/ship.yml/' "$FAKE/calls" 2>/dev/null || true; }
remote_branch() { git --git-dir="$work/remote.git" rev-parse --verify --quiet "refs/heads/$1" || echo none; }

echo "what it refuses"
setup
echo loose >b.txt
run topic
assert_eq 1 "$code" "an uncommitted file stops it"
assert_contains "$out" "not pushed: uncommitted files" "and says so"
assert_contains "$out" "b.txt" "with the file"
rm b.txt
run other
assert_eq 1 "$code" "another topic's name stops it"
assert_contains "$out" "the clone is on codex/topic, not on codex/other" "with both branches named"
git switch -q main
run main
assert_contains "$out" "not pushed: this is main" "main is refused"
git switch -q codex/topic
for wrong in "" "--what" "topic extra" "--follow x"; do
  # shellcheck disable=SC2086 # the words are the arguments
  run $wrong
  assert_eq 2 "$code" "a wrong call ('$wrong') ends with 2"
done
READY_STATUS=1 run topic
assert_eq 1 "$code" "a red ready.sh stops it"
assert_contains "$out" "not pushed: ready.sh failed" "and says so"
assert_eq "none" "$(remote_branch codex/topic)" "none of these pushed the branch"
assert_eq "" "$(cat "$FAKE/calls" 2>/dev/null)" "or asked GitHub for anything"

echo "a green ship"
setup
printf '%s\n' "9001 queued - " "9001 in_progress - Queue for main" error error "9001 in_progress - Wait for Deploy" "9001 completed success" >"$FAKE/polls/600"
run codex/topic
assert_eq 0 "$code" "a live run ends with 0"
assert_contains "$out" "ready ran" "ready.sh runs first"
assert_eq "$sha" "$(remote_branch codex/topic)" "the branch is pushed"
assert_eq 1 "$(dispatches)" "one dispatch"
assert_contains "$(cat "$FAKE/calls")" "dispatches ref=main inputs[topic]=topic inputs[sha]=$sha" "on main, for this very commit"
assert_contains "$out" "ship run: 600 " "it follows the run GitHub named"
assert_contains "$out" "go on with: bash .claude/scripts/cloud-ship.sh --follow 600" "and says how to go on after a cut"
assert_contains "$out" "ship run step: Wait for Deploy" "the steps are said, also after network errors"
assert_eq 1 "$(grep -c 'GitHub did not answer' <<<"$out")" "the errors are said once"
assert_contains "$out" $'\npushed\n' "the run's own lines are printed"
assert_contains "$out" "$live" "with its live line"
assert_not_contains "$out" "from an echoed script" "a script GitHub echoes is no result line"
assert_contains "$(cat "$FAKE/calls")" "live-check.yml/dispatches ref=main inputs[preset]=status" "then the live check status"
assert_contains "$(cat "$FAKE/calls")" "live-check.yml/dispatches ref=main inputs[preset]=errors" "and errors are started, with no other input"
assert_contains "$out" "  container=marketplacehub-api-7 " "their results are printed"
assert_contains "$out" "  errors api since 30m: 0 line(s)" "both"
assert_not_contains "$out" "some other output" "and nothing else of their logs"
assert_not_contains "$(cat "$FAKE/calls")" "refs/heads/main" "main is never touched"

echo "without ready.sh"
setup
READY_STATUS=1 run topic --no-ready
assert_eq 0 "$code" "--no-ready leaves it out"
assert_contains "$out" "ready.sh skipped (--no-ready)" "and says so"
setup
git rm -q .claude/scripts/ready.sh && git commit -qm "no ready"
log_of "sha=$(git rev-parse HEAD) branch=codex/topic" "$live" >"$FAKE/logs/9001"
run topic
assert_eq 0 "$code" "a checkout without ready.sh ships"
assert_contains "$out" "ready.sh is not in this checkout" "and says so"

echo "its own run, when GitHub does not name it"
for how in silent lost; do
  setup
  echo "$how" >"$FAKE/dispatch"
  run topic
  assert_eq 0 "$code" "$how: the run is found in the list"
  assert_contains "$out" "ship run: 600 " "$how: the topic's new run, not its earlier one (580) nor another topic's (590)"
  assert_eq 1 "$(dispatches)" "$how: one dispatch"
done
setup
echo nothing >"$FAKE/dispatch"
sed -i '1i 599 queued Ship topic-two' "$FAKE/ships"
run topic
assert_eq 1 "$code" "a run that never appears is not taken for another ship's"
assert_contains "$out" "no Ship run of codex/topic appeared" "and says so"
echo id >"$FAKE/dispatch"
run topic
assert_eq 0 "$code" "the same command, run again, ships"
assert_contains "$out" "no run of it was started" "after it looked for that run"
setup
echo refused >"$FAKE/dispatch"
run topic
assert_eq 1 "$code" "a refused dispatch ends it"
assert_contains "$out" "GitHub refused to start the Ship workflow (gh: Resource not accessible (HTTP 403)" "with GitHub's words"

echo "cut off and taken up again"
setup
echo "9001 in_progress - Queue for main" >"$FAKE/polls/600"
(cd "$work/repo" && CLOUD_SHIP_POLL_SECONDS=0.2 exec bash "$script" topic) >"$work/cut" 2>&1 &
pid=$!
for _ in $(seq 1 150); do grep -q "ship run step" "$work/cut" && break; sleep 0.2; done
kill "$pid" && wait "$pid" 2>/dev/null || true
assert_contains "$(cat "$work/cut")" "ship run step: Queue for main" "the command is cut while its run goes on"
echo "9001 completed success" >"$FAKE/polls/600"
run topic
assert_eq 0 "$code" "the same command ends well"
assert_contains "$out" "a Ship run of this commit was started before; following it" "on the run that was started"
assert_eq 1 "$(dispatches)" "without a second dispatch"
assert_not_contains "$out" "ready ran" "or a second ready.sh"
run --follow 600
assert_eq 0 "$code" "--follow takes up the run by its id"
assert_contains "$out" "$live" "and prints its result"
assert_eq 1 "$(dispatches)" "without a dispatch"
run --follow 555
assert_contains "$out" "run 555 is not a Ship run" "another workflow's run is refused"
run --follow 12
assert_eq "1|not live yet: no run 12 in owner/repo" "$code|$out" "so is an unknown one"
setup
mkdir -p "$HOME/.cache/ravencia-cloud/ship"
echo "$sha - 590 open" >"$HOME/.cache/ravencia-cloud/ship/topic"
sed -i '1i 600 in_progress Ship topic' "$FAKE/ships"
run topic
assert_eq "0|0" "$code|$(dispatches)" "cut before GitHub's answer was read: the run is found, nothing is dispatched"

echo "a run of the topic that is still going on"
setup
sed -i '1i 600 in_progress Ship topic' "$FAKE/ships"
run topic
assert_eq "0|0" "$code|$(dispatches)" "no record (a new machine): it is followed, nothing is dispatched"
setup
sed -i '1i 600 in_progress Ship topic' "$FAKE/ships"
log_of "sha=$(printf 'a%.0s' {1..40}) branch=codex/topic" "pushed" "live: marketplacehub-edge:manual-aaaaaaaaaaaa" >"$FAKE/logs/9001"
run topic
assert_eq 1 "$code" "it shipped another commit: this one is not called live"
assert_contains "$out" "that run shipped aaaaaaaaaaaa, not this commit" "and says so"
assert_not_contains "$(cat "$FAKE/calls")" "live-check.yml/dispatches" "no live check"
setup
sed -i '1i 599 in_progress Ship topic' "$FAKE/ships"
echo "refs/heads/ship-train/1797809887542-599-1/want/$(printf 'b%.0s' {1..40})/topic" >"$FAKE/want"
run topic
assert_eq "0|1" "$code|$(dispatches)" "its place in the queue names an older commit: this one is shipped too"
assert_contains "$out" "ship run: 600 " "and its own run followed"

setup
sed -i '1i 599 in_progress Ship topic' "$FAKE/ships"
mkdir -p "$HOME/.cache/ravencia-cloud/ship"
echo "$(printf 'b%.0s' {1..40}) 599 590 open" >"$HOME/.cache/ravencia-cloud/ship/topic"
run topic
assert_eq "0|1" "$code|$(dispatches)" "the record names an older commit for it: this one is shipped too"

echo "red runs"
setup
echo "9001 completed failure" >"$FAKE/polls/600"
log_of "sha=$sha branch=codex/topic" "validate run: 70" "validate=0 (success)" "validate run: 77" "validate=1 (failure)" "failed job: backend (unit-2)" "failed job: gate" "not pushed: the release failed Validate" >"$FAKE/logs/9001"
printf '9101 backend (unit-2)\n9102 gate\n' >"$FAKE/failed/77"
log_of "Restored" "  Failed Tests.Orders.Totals [3 s]" "  Error Message:" "   expected 3, got 4" "##[error]Process completed with exit code 1." "Cleaning up" >"$FAKE/logs/9101"
run topic
assert_eq 1 "$code" "a red Validate ends with 1"
assert_contains "$out" "failed: backend (unit-2) (https://github.com/owner/repo/actions/runs/77/job/9101)" "the failed job is named with its page"
assert_contains "$out" "       expected 3, got 4" "with the failing part of its log"
assert_not_contains "$out" "Cleaning up" "and not what came after"
assert_not_contains "$out" "failed: gate" "the job that only repeats the failure is left out"
assert_not_contains "$(cat "$FAKE/calls")" "live-check.yml" "no live check after a red ship"
sed -i 's/^600 queued/600 completed/' "$FAKE/ships"
run topic
assert_eq 2 "$(dispatches)" "a commit whose run has ended can be shipped again"
setup
echo "9001 completed failure" >"$FAKE/polls/600"
log_of "sha=$sha branch=codex/topic" "validate run: 77" "validate=1 (failure)" "failed job: backend (unit-2)" "validate: the rest of run 77 is not waited for" \
  "not pushed: the release failed Validate" "ship lock: released" "train: validate run 77 cancelled" >"$FAKE/logs/9001"
echo '9101 backend (unit-2)' >"$FAKE/failed/77"
log_of "  Failed Tests.Orders.Totals [3 s]" "##[error]Process completed with exit code 1." >"$FAKE/logs/9101"
run topic
assert_contains "$out" "failed: backend (unit-2) (https://github.com/owner/repo/actions/runs/77/job/9101)" "a ship that stopped at the first failed job names it"
assert_contains "$out" "      Failed Tests.Orders.Totals [3 s]" "with the failing part of its log"
assert_eq "not pushed: ship run 600 ended failure" "$(tail -n 1 <<<"$out")" "and ends as every red ship"
setup
echo "9001 completed failure" >"$FAKE/polls/600"
log_of "sha=$sha branch=codex/topic" "validate run: 77" "validate=0 (success)" "pushed" "deploy failed: run 88 is not an SSH connection failure; not rerun" "not live yet: deploy run 88 failed" >"$FAKE/logs/9001"
echo "9103 deploy" >"$FAKE/failed/88"
log_of "one" "two" "##[error]Process completed with exit code 1." >"$FAKE/logs/9103"
run topic
assert_contains "$out" "actions/runs/88/job/9103" "a red Deploy: its own failed job"
assert_contains "$out" "    two" "without a known failing line, the end of the log"
assert_contains "$out" "not live yet: ship run 600 ended failure after the push to main" "the last line says main has the commit"
setup
echo "9001 completed failure" >"$FAKE/polls/600"
log_of "sha=$sha branch=codex/topic" "not pushed: merge conflict with main (a.txt)" "ship lock: released" >"$FAKE/logs/9001"
run topic
assert_eq "1|ship lock: released" "$code|$(tail -n 1 <<<"$out")" "a run that says why itself gets no more lines"
setup
rm "$FAKE/logs/9001"
run topic
assert_eq 0 "$code" "a green run whose log cannot be read counts by its Live step"
setup
rm "$FAKE/logs/9001"
FAKE_LIVE_STEP=skipped run topic
assert_eq 1 "$code" "and is not live when that step did not run"
setup
log_of "sha=$sha branch=codex/topic (dry run)" "images: a b c" >"$FAKE/logs/9001"
run topic
assert_eq 1 "$code" "green without a live line is not live"

echo "the branch moved on GitHub"
setup
git push -q origin main:refs/heads/codex/topic
git clone -q "$work/remote.git" "$work/other" 2>/dev/null
(cd "$work/other" && git switch -q codex/topic && echo x >x.txt && git add x.txt && git commit -qm x && git push -q origin codex/topic)
moved="$(remote_branch codex/topic)"
run topic
assert_eq 1 "$code" "the push is refused"
assert_contains "$out" "git pull --no-rebase origin codex/topic" "with the way out"
assert_eq "$moved|0" "$(remote_branch codex/topic)|$(dispatches)" "nothing is overwritten or dispatched"

echo "the real script"
bash -n "$script"
text="$(cat "$script")"
assert_not_contains "$text" "--force" "nothing is force-pushed"
pattern() { sed -n "s/^result_pattern=//p" "$1"; }
assert_eq "$(pattern "$repository_root/.claude/skills/ship/ship.sh")" "$(pattern "$script")" "the result lines are the ones ship.sh prints"
finish "cloud ship"
