#!/usr/bin/env bash
# The Ship workflow's train (.github/ship/train.sh) with real git (a bare origin, one runner clone per Ship run) and a fake
# GitHub (ship-actions-gh-stub.sh): Ship runs waiting in the queue together go to main as one commit, one Validate and one
# push; each ship taken along answers with the train's sha. A conflict drops only that ship, a red train falls back to
# shipping alone (or drops the ship whose own Validate turned red and goes again), and SHIP_TRAIN=0 ships alone. The branch
# Validates that still run are paused while the train validates their commits and started again only when it is red.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "ship actions train"

work="$(mktemp -d)"
trap 'jobs -p | xargs -r kill 2>/dev/null; rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"
ln -s "$tests_dir/ship-actions-gh-stub.sh" "$work/bin/gh"
# Every train is built within the same second, as on a fast runner: the branch name alone must keep the rounds apart.
real_date="$(command -v date)"
cat > "$work/bin/date" <<EOF
#!/usr/bin/env bash
if [[ "\$*" == "-u +%Y%m%d%H%M%S" ]]; then echo 20261221120000; else exec "$real_date" "\$@"; fi
EOF
chmod +x "$work/bin/date"
export PATH="$work/bin:$PATH" GH_REPO=owner/repo SHIP_API_RETRY_SECONDS=0 SHIP_QUEUE_POLL_SECONDS=0.2 SHIP_QUEUE_CONFIRM_SECONDS=0.3 \
  SHIP_TRAIN_CHECK_SECONDS=0 SHIP_TRAIN_POLL_SECONDS=0.2 SHIP_VALIDATE_POLL_SECONDS=0.2 SHIP_VALIDATE_FIND_TRIES=100
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
unset GITHUB_STEP_SUMMARY GITHUB_OUTPUT SHIP_TRAIN SHIP_TRAIN_DEADLINE SHIP_CANCEL_TOKEN DRY_RUN
queue="$repository_root/.github/ship/queue.sh"
train="$repository_root/.github/ship/train.sh"

s="" vid=800
declare -A sha_of=() vid_of=()

# setup <name>: an origin with one commit on main and a fresh fake GitHub.
setup() {
  s="$work/$1"
  mkdir -p "$s"
  export FAKE_GH_STATE="$s/gh"
  mkdir -p "$FAKE_GH_STATE/runs" "$FAKE_GH_STATE/answers"
  git init --quiet --bare --initial-branch=main "$s/origin.git"
  git clone --quiet "$s/origin.git" "$s/dev" 2>/dev/null
  (cd "$s/dev" && printf 'base\n' > shared.txt && git add shared.txt && git commit --quiet -m base && git push --quiet origin main)
}
answer() { printf '%s\n' "$4" > "$FAKE_GH_STATE/answers/$(printf '%s %s' "$1" "$2" | tr -c 'A-Za-z0-9.-' '_').$3"; }
# set_run <id> <success | failure | in_progress>: a Validate run's state.
set_run() {
  case "$2" in
    in_progress) echo "in_progress 1 Validate" > "$FAKE_GH_STATE/runs/$1" ;;
    *) echo "completed 1 Validate" > "$FAKE_GH_STATE/runs/$1"; echo "$2" > "$FAKE_GH_STATE/runs/$1.conclusion" ;;
  esac
}
# branch <topic> <file> <content> <validate state>: codex/<topic>, one commit ahead of main, and its branch Validate run.
branch() {
  (cd "$s/dev" && git checkout --quiet -B "codex/$1" main && printf '%s\n' "$3" > "$2" && git add "$2" \
    && git commit --quiet -m "change $1" && git push --quiet origin "codex/$1")
  sha_of[$1]="$(git -C "$s/dev" rev-parse "codex/$1")"
  vid=$((vid + 1))
  vid_of[$1]="$vid"
  answer GET "actions/runs?branch=codex/$1&head_sha=${sha_of[$1]}&per_page=10" 1 "{\"workflow_runs\":[{\"id\":$vid,\"name\":\"Validate\"}]}"
  set_run "$vid" "$4"
}
remote() { git --git-dir="$s/origin.git" rev-parse "$1"; }
# blocker: a Ship run that holds the oldest ticket, so the runs started after it queue behind it; unblock ends it.
blocker() {
  echo "in_progress 1 Ship blocker" > "$FAKE_GH_STATE/runs/100"
  (cd "$s/dev" && GITHUB_RUN_ID=100 GITHUB_RUN_ATTEMPT=1 SHIP_TICKET_FILE="$s/ticket-100" bash "$queue" enter >/dev/null)
}
unblock() { echo "completed 1 Ship blocker" > "$FAKE_GH_STATE/runs/100"; }
# ship_run <run id> <topic> [VAR=value...]: one Ship run's queue step (queue.sh enter, train.sh wait, queue.sh leave) in its
# own clone, in the background: output in out-<id>, step outputs in kv-<id>, exit status in rc-<id>.
ship_run() {
  local id="$1" topic="$2"
  shift 2
  git clone --quiet "$s/origin.git" "$s/runner-$id" 2>/dev/null
  echo "in_progress 1 Ship $topic" > "$FAKE_GH_STATE/runs/$id"
  : > "$s/kv-$id"
  (
    cd "$s/runner-$id"
    status=0
    # shellcheck disable=SC2016 # the inner script expands its own positional arguments
    env GITHUB_RUN_ID="$id" GITHUB_RUN_ATTEMPT=1 SHIP_TICKET_FILE="$s/ticket-$id" GITHUB_OUTPUT="$s/kv-$id" "$@" \
      timeout 300 bash -c 'bash "$1" enter && bash "$2" wait "$3" "codex/$4"' _ "$queue" "$train" "${sha_of[$topic]}" "$topic" \
      > "$s/out-$id" 2>&1 || status=$?
    env GITHUB_RUN_ID="$id" SHIP_TICKET_FILE="$s/ticket-$id" bash "$queue" leave >/dev/null 2>&1
    echo "in_progress 1 Ship $topic (deploy wait)" > "$FAKE_GH_STATE/runs/$id"
    echo "$status" > "$s/rc-$id"
  ) &
  # The next run takes its ticket after this one.
  for _ in $(seq 1 200); do [[ -s "$s/ticket-$id" || -f "$s/rc-$id" ]] && break; sleep 0.05; done
}
kv() { sed -n "s/^$2=//p" "$s/kv-$1" | tail -1; }
out() { cat "$s/out-$1"; }
rc() { cat "$s/rc-$1" 2>/dev/null || echo none; }
parents() { git --git-dir="$s/origin.git" log -1 --format=%P "$1"; }
train_rounds() { wc -l < "$FAKE_GH_STATE/train-branches" 2>/dev/null | tr -d ' ' || echo 0; }
left_refs() { (cd "$FAKE_GH_STATE" && find refs -type f 2>/dev/null | grep -v '^refs/heads/codex/' | sort | tr '\n' ' '); }

# --- a train of three taken along ----------------------------------------------------------------------------------------
setup three
branch a a.txt a success
branch b b.txt b success
branch c c.txt c in_progress   # still running: a train validates it
branch d d.txt d success
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 success
before="$(remote main)"
blocker
ship_run 201 a
ship_run 202 b
ship_run 203 c
ship_run 204 d
unblock
wait
train_sha="$(remote main)"
assert_eq "0 0 0 0" "$(rc 201) $(rc 202) $(rc 203) $(rc 204)" "every run of the train ends well"
assert_eq "train $train_sha" "$(kv 201 mode) $(kv 201 sha)" "the ship that got the lock pushed the train"
assert_eq "$before ${sha_of[a]} ${sha_of[b]} ${sha_of[c]} ${sha_of[d]}" "$(parents "$train_sha")" \
  "one commit with main and every ship's commit as parents (oldest first)"
assert_contains "$(out 201)" "train: codex/a codex/b codex/c codex/d" "it names the ships it takes along"
assert_contains "$(out 201)" "train: sha=$train_sha branch=codex/train-" "the train commit goes to its own branch"
assert_contains "$(out 201)" "validate=0 (success)" "and is validated"
assert_contains "$(out 201)" "pushed (train: codex/a codex/b codex/c codex/d)" "then pushed to main once"
assert_eq 1 "$(train_rounds)" "one Validate for the four ships"
for id in 202 203 204; do
  assert_eq "carried $train_sha" "$(kv "$id" mode) $(kv "$id" sha)" "run $id waits for the train commit's Deploy and live images"
  assert_contains "$(out "$id")" "train: codex/a took this commit along" "run $id says which train took it"
  assert_contains "$(out "$id")" "pushed (train: codex/a codex/b codex/c codex/d)" "run $id prints the push"
  assert_not_contains "$(out "$id")" "validate=" "run $id is not validated again"
done
assert_eq "" "$(git --git-dir="$s/origin.git" for-each-ref --format='%(refname)' 'refs/heads/codex/train-*')" "the train branch is removed"
assert_eq "" "$(left_refs)" "every ticket, lock ref and train mark is gone"

# --- a conflict drops only that ship ---------------------------------------------------------------------------------------
setup conflict
branch a shared.txt "a side" success
branch b shared.txt "b side" success
branch c c.txt c success
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 success
before="$(remote main)"
blocker
ship_run 301 a
ship_run 302 b
ship_run 303 c
unblock
wait
train_sha="$(remote main)"
assert_contains "$(out 301)" "train: codex/b dropped (merging ${sha_of[b]:0:12} conflicts): it ships alone" "the conflicting ship is dropped"
assert_contains "$(out 301)" "pushed (train: codex/a codex/c)" "the others go on as a train"
assert_eq "$before ${sha_of[a]} ${sha_of[c]}" "$(parents "$train_sha")" "without the conflicting commit"
assert_contains "$(out 302)" "train disbanded (merging it conflicts): shipping alone" "the dropped ship hears it ships alone"
assert_eq "alone" "$(kv 302 mode)" "and goes on alone (merge with main, Validate, push) once it holds the lock"
assert_eq "carried $train_sha" "$(kv 303 mode) $(kv 303 sha)" "the third ship rode in the train"

# --- a red train falls back to shipping alone ------------------------------------------------------------------------------
setup red
branch a a.txt a success
branch b b.txt b success
branch c c.txt c success
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 failure
before="$(remote main)"
blocker
ship_run 401 a
ship_run 402 b
ship_run 403 c
unblock
wait
assert_contains "$(out 401)" "validate=1 (failure)" "the train's Validate is red"
assert_contains "$(out 401)" "train disbanded (the train failed Validate): every ship goes on alone" "no ship's own Validate is red: the train disbands"
assert_eq "alone alone alone" "$(kv 401 mode) $(kv 402 mode) $(kv 403 mode)" "every ship goes on alone"
assert_contains "$(out 402)" "train disbanded (the train failed Validate): shipping alone" "a ship taken along hears it"
assert_eq "$before" "$(remote main)" "nothing reached main"
assert_eq 1 "$(train_rounds)" "and no second train is tried"
assert_eq "" "$(git --git-dir="$s/origin.git" for-each-ref --format='%(refname)' 'refs/heads/codex/train-*')" "the train branch is removed"

# --- a ship whose own Validate turns red is dropped and the train goes again ------------------------------------------------
setup bisect
branch a a.txt a success
branch b b.txt b in_progress
branch c c.txt c success
printf '900\n901\n' > "$FAKE_GH_STATE/train-validate"
set_run 900 failure
set_run 901 success
before="$(remote main)"
# b's branch Validate turns red once the first train is being validated.
( for _ in $(seq 1 600); do [[ -s "$FAKE_GH_STATE/train-branches" ]] && break; sleep 0.1; done; set_run "${vid_of[b]}" failure ) &
blocker
ship_run 501 a
ship_run 502 b
ship_run 503 c
unblock
wait
train_sha="$(remote main)"
assert_eq "$before ${sha_of[a]} ${sha_of[c]}" "$(parents "$train_sha")" "the second train carries the other ships, not the red one"
assert_eq 2 "$(train_rounds)" "two Validate rounds"
assert_eq 2 "$(sort -u "$FAKE_GH_STATE/train-branches" | wc -l | tr -d ' ')" "each round on a branch of its own (a rebuilt train never reuses the dropped one's)"
if grep -qE '^codex/train-[0-9]{14}-501-1$' "$FAKE_GH_STATE/train-branches" && grep -qE '^codex/train-[0-9]{14}-501-2$' "$FAKE_GH_STATE/train-branches"; then
  pass "the train branch names the run and the round"
else
  fail "the train branch names the run and the round (got: $(tr '\n' ' ' < "$FAKE_GH_STATE/train-branches"))"
fi
if grep -qE "train: codex/b (dropped \(its own Validate is red\): it ships alone|stopped; the train goes on without it)" "$s/out-501"; then
  pass "the red ship is dropped from the train"
else
  fail "the red ship is dropped from the train (got: $(out 501 | tr '\n' '|'))"
fi
assert_eq "1" "$(rc 502)" "the red ship stops"
assert_contains "$(out 502)" "validate=1 (failure)" "with its Validate's result line"
assert_eq "train carried $train_sha" "$(kv 501 mode) $(kv 503 mode) $(kv 503 sha)" "the others reach main in the second train"

# --- SHIP_TRAIN=0: never taken along, never takes anyone along ------------------------------------------------------------
setup off
branch a a.txt a success
branch b b.txt b success
branch c c.txt c success
branch d d.txt d success
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 success
before="$(remote main)"
blocker
ship_run 601 a SHIP_TRAIN=0
ship_run 602 b SHIP_TRAIN=0
ship_run 603 c
ship_run 604 d
unblock
wait
assert_eq "alone" "$(kv 601 mode)" "a ship with SHIP_TRAIN=0 that holds the lock ships alone"
assert_not_contains "$(out 601)" "train" "and takes nobody along"
assert_eq "alone" "$(kv 602 mode)" "a ship with SHIP_TRAIN=0 behind it is not taken along either"
assert_not_contains "$(out 602)" "train" "(it never hears of a train)"
train_sha="$(remote main)"
assert_eq "train carried $train_sha" "$(kv 603 mode) $(kv 604 mode) $(kv 604 sha)" "the next ship takes the one after it along"
assert_eq "$before ${sha_of[c]} ${sha_of[d]}" "$(parents "$train_sha")" "(their train has only those two)"

# --- paused Validates: a train cancels the branch Validates that still run, and nobody takes that for red -------------------
calls() { grep -cE "^POST .*/actions/runs/$1/$2 " "$FAKE_GH_STATE/calls.log" 2>/dev/null || true; }
setup pause
branch a a.txt a success
branch b b.txt b in_progress
branch c c.txt c in_progress
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 in_progress
blocker
ship_run 701 a SHIP_CANCEL_TOKEN=t
ship_run 702 b SHIP_CANCEL_TOKEN=t
ship_run 703 c SHIP_CANCEL_TOKEN=t
# The train's Validate stays open until both waiting ships have looked at their cancelled runs a few times.
( for _ in $(seq 1 1200); do grep -q "runs/${vid_of[c]}/cancel" "$FAKE_GH_STATE/calls.log" && break; sleep 0.1; done; sleep 8; set_run 900 success ) &
unblock
wait
train_sha="$(remote main)"
assert_eq "0 1 1" "$(calls "${vid_of[a]}" cancel) $(calls "${vid_of[b]}" cancel) $(calls "${vid_of[c]}" cancel)" "only the branch Validates that still run are paused"
assert_eq "train carried carried" "$(kv 701 mode) $(kv 702 mode) $(kv 703 mode)" "a paused Validate is not red: every ship reaches main"
assert_eq "$train_sha $train_sha" "$(kv 702 sha) $(kv 703 sha)" "with the train's commit"
assert_eq 0 "$(calls '[0-9]+' rerun)" "a green train starts none of them again"
assert_eq "" "$(left_refs)" "the pause marks are gone"

# --- a red train starts the paused Validates again and finds the red ship ---------------------------------------------------
setup pause-red
branch a a.txt a in_progress
branch b b.txt b in_progress
branch c c.txt c in_progress
printf '900\n901\n' > "$FAKE_GH_STATE/train-validate"
set_run 900 failure
set_run 901 success
echo failure > "$FAKE_GH_STATE/runs/${vid_of[b]}.rerun"
before="$(remote main)"
blocker
ship_run 801 a SHIP_CANCEL_TOKEN=t
ship_run 802 b SHIP_CANCEL_TOKEN=t
ship_run 803 c SHIP_CANCEL_TOKEN=t
unblock
wait
train_sha="$(remote main)"
assert_eq "1 1 1" "$(calls "${vid_of[a]}" rerun) $(calls "${vid_of[b]}" rerun) $(calls "${vid_of[c]}" rerun)" "a red train starts every paused Validate again, once"
assert_eq "$before ${sha_of[a]} ${sha_of[c]}" "$(parents "$train_sha")" "the second train carries the ships that are green by themselves"
assert_eq 2 "$(train_rounds)" "two rounds"
assert_eq "1" "$(rc 802)" "the red ship stops"
assert_eq "train carried" "$(kv 801 mode) $(kv 803 mode)" "the others reach main"

# --- a Validate cancelled before the ship began is started again when the ship goes alone -----------------------------------
setup pause-alone
branch a a.txt a success
echo cancelled > "$FAKE_GH_STATE/runs/${vid_of[a]}.conclusion"
before="$(remote main)"
ship_run 811 a SHIP_CANCEL_TOKEN=t
wait
assert_eq "0 alone 1" "$(rc 811) $(kv 811 mode) $(calls "${vid_of[a]}" rerun)" "its Validate runs again before the next steps wait for it"
assert_eq "completed 2" "$(cut -d' ' -f1,2 "$FAKE_GH_STATE/runs/${vid_of[a]}")" "as a new attempt of the same run"
assert_eq "$before" "$(remote main)" "nothing reached main without it"
setup pause-refused
branch a a.txt a success
echo cancelled > "$FAKE_GH_STATE/runs/${vid_of[a]}.conclusion"
touch "$FAKE_GH_STATE/refuse-rerun"
ship_run 812 a SHIP_CANCEL_TOKEN=t
wait
assert_eq "1 " "$(rc 812) $(kv 812 mode)" "a refused rerun stops the ship"
assert_contains "$(out 812)" "not pushed: the paused Validate of codex/a could not be started again" "and says why"

# --- who is not paused: SHIP_TRAIN_PAUSE=0, a run with a failed job ---------------------------------------------------------
setup pause-off
branch a a.txt a success
branch b b.txt b in_progress
branch c c.txt c in_progress
answer GET "actions/runs/${vid_of[c]}/jobs?per_page=100" 1 '{"jobs":[{"name":"ops","conclusion":"failure"}]}'
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 success
blocker
ship_run 821 a SHIP_CANCEL_TOKEN=t SHIP_TRAIN_PAUSE=0
ship_run 822 b SHIP_CANCEL_TOKEN=t
ship_run 823 c SHIP_CANCEL_TOKEN=t
( for _ in $(seq 1 1200); do [[ -f "$s/rc-822" ]] && break; sleep 0.1; done; set_run "${vid_of[c]}" failure ) &
unblock
wait
assert_eq "train carried" "$(kv 821 mode) $(kv 822 mode)" "SHIP_TRAIN_PAUSE=0: the train ships as before"
assert_eq 0 "$(calls '[0-9]+' cancel)" "and cancels nothing"
assert_contains "$(out 821)" "train: codex/c left behind: a job of its Validate failed" "a ship whose Validate already has a failed job is left behind"

# --- a ship of an older script (no pausable mark) is taken along but never paused -------------------------------------------
setup pause-old
branch a a.txt a success
branch b b.txt b in_progress
echo 900 > "$FAKE_GH_STATE/train-validate"
set_run 900 success
echo "in_progress 1 Ship b" > "$FAKE_GH_STATE/runs/832"
blocker
ship_run 831 a SHIP_CANCEL_TOKEN=t
old="9999999999999-832-1"
mkdir -p "$FAKE_GH_STATE/refs/heads/ship-queue" "$FAKE_GH_STATE/refs/heads/ship-train/$old/want/${sha_of[b]}"
remote main > "$FAKE_GH_STATE/refs/heads/ship-queue/$old"
remote main > "$FAKE_GH_STATE/refs/heads/ship-train/$old/want/${sha_of[b]}/b"
unblock
wait
assert_contains "$(out 831)" "pushed (train: codex/a codex/b)" "the older ship rides along"
assert_eq 0 "$(calls '[0-9]+' cancel)" "its Validate is left alone: that script would read the cancel as red"

# --- the time budget: a round that would end past the train's deadline pauses nothing --------------------------------------
# <name> <minutes to the deadline> <cancels expected> <text>
budget() {
  setup "$1"
  branch a a.txt a success
  branch b b.txt b in_progress
  echo 900 > "$FAKE_GH_STATE/train-validate"
  set_run 900 success
  blocker
  ship_run 841 a SHIP_CANCEL_TOKEN=t SHIP_TRAIN_DEADLINE="$(($(date +%s) + $2 * 60))"
  ship_run 842 b SHIP_CANCEL_TOKEN=t
  unblock
  wait
  assert_eq "train carried $3" "$(kv 841 mode) $(kv 842 mode) $(calls '[0-9]+' cancel)" "$4"
}
budget budget-late 80 0 "80 min before the deadline a 90 min round leaves no time to run a paused Validate again: none is paused"
budget budget-early 120 1 "120 min before it the branch Validate is paused"
# A run paused earlier does not wait for a red train in such a late round: it starts again beside the train's own Validate.
# <name> <minutes to the deadline> <reruns expected> <text>; the train's Validate stays open until the rerun, or for 8 s.
late_round() {
  setup "$1"
  branch a a.txt a success
  branch b b.txt b success
  echo cancelled > "$FAKE_GH_STATE/runs/${vid_of[b]}.conclusion"
  echo 900 > "$FAKE_GH_STATE/train-validate"
  set_run 900 in_progress
  blocker
  ship_run 845 a SHIP_CANCEL_TOKEN=t SHIP_TRAIN_DEADLINE="$(($(date +%s) + $2 * 60))"
  ship_run 846 b SHIP_CANCEL_TOKEN=t
  ( for _ in $(seq 1 1200); do [[ -s "$FAKE_GH_STATE/train-branches" ]] && break; sleep 0.1; done
    for _ in $(seq 1 80); do grep -q "runs/${vid_of[b]}/rerun" "$FAKE_GH_STATE/calls.log" && break; sleep 0.1; done; sleep 1; set_run 900 success ) &
  unblock
  wait
  assert_eq "train carried $3" "$(kv 845 mode) $(kv 846 mode) $(calls "${vid_of[b]}" rerun)" "$4"
}
late_round late-round 80 1 "a late round starts a run paused earlier again at once"
late_round early-round 170 0 "an earlier one leaves it paused"

# --- a paused commit whose branch moved on is never started again (it would cancel the newer commit's Validate) ------------
move_branch() {
  (cd "$s/dev" && git checkout --quiet "codex/$1" && echo newer > "newer-$1.txt" && git add . && git commit --quiet -m newer \
    && git push --quiet origin "codex/$1")
}
setup stale
branch a a.txt a success
branch b b.txt b in_progress
branch c c.txt c success
printf '900\n901\n' > "$FAKE_GH_STATE/train-validate"
set_run 900 in_progress
set_run 901 success
before="$(remote main)"
blocker
ship_run 851 a SHIP_CANCEL_TOKEN=t
ship_run 852 b SHIP_CANCEL_TOKEN=t
ship_run 853 c SHIP_CANCEL_TOKEN=t
( for _ in $(seq 1 1200); do grep -q "runs/${vid_of[b]}/cancel" "$FAKE_GH_STATE/calls.log" && break; sleep 0.1; done; move_branch b; set_run 900 failure ) &
unblock
wait
train_sha="$(remote main)"
assert_eq 0 "$(calls "${vid_of[b]}" rerun)" "the stale commit's Validate stays cancelled"
assert_contains "$(out 851)" "train: codex/b dropped (its branch moved): it ships alone" "its ship is dropped from the train"
assert_eq "$before ${sha_of[a]} ${sha_of[c]}" "$(parents "$train_sha")" "the others go again"
# Alone, with main unmoved, the stale ship stops with the line of a moved branch.
setup stale-alone
branch a a.txt a success
echo cancelled > "$FAKE_GH_STATE/runs/${vid_of[a]}.conclusion"
move_branch a
ship_run 861 a SHIP_CANCEL_TOKEN=t
wait
assert_eq "1 0" "$(rc 861) $(calls "${vid_of[a]}" rerun)" "alone it stops, without a rerun"
assert_contains "$(out 861)" "not pushed: codex/a moved while shipping; ship again" "with the moved branch's line"

# --- a ship aboard a train waits past its queue time; one the train left behind then stops ----------------------------------
# unit <body>: train.sh's functions with GitHub replaced by the body's own ones.
unit() { (cd "$s/dev" && SHIP_TICKET_FILE="$s/ticket-unit" bash -c 'source "$1"; '"$1" _ "$train" 2>&1); }
echo "1-1-1 $(remote main)" > "$s/ticket-unit"
# shellcheck disable=SC2016 # the inner script expands its own variables
extra='ship_api() { return 1; }; own_green=1; own_ticket=1-1-1; hook_last=0; queue_wait_hook; echo "$queue_extra_seconds"'
assert_eq 5700 "$(unit "marks() { echo boarded/2-2-1; }; $extra")" "aboard: 95 minutes more"
assert_eq 0 "$(unit "marks() { echo pausable/1; }; $extra")" "not aboard: its queue time as it is"
# The queue answers "somebody is ahead" twice, then the way is clear; the deadline passed long ago.
# shellcheck disable=SC2016
turn='n=0; names() { echo 1-1-1; }; label() { echo x; }; make_ref() { return 0; }; drop_ref() { return 0; }; live_others() { return 0; }
  queue_wait_hook() { n=$((n + 1)); return 0; }; blocker() { ((n > 2)) || echo "ticket 0-1-1"; }
  SHIP_QUEUE_DEADLINE=1000 wait_turn >/dev/null; echo "$?"'
assert_eq 1 "$(unit "queue_extra_seconds=0; $turn")" "the queue time ends the wait"
assert_eq 0 "$(unit "queue_extra_seconds=99999999999; $turn")" "the extra time carries it on"
# shellcheck disable=SC2016
late='marks() { return 0; }; mark() { return 0; }; wait_turn() { return 0; }; holder() { echo HOLDER; return 1; }
  SHIP_QUEUE_DEADLINE=1000 cmd_wait "$(git rev-parse codex/a)" codex/a; echo "status $?"'
assert_contains "$(unit "queue_extra_seconds=1; $late")" "not pushed: the train that held this ship ended and no time is left to ship alone; ship again
status 1" "a ship left behind by its train after its queue time stops"

finish "ship actions train"
